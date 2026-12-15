from __future__ import annotations

import enum
import struct
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError

# Images are float32 arrays of shape (height, width, 4), top row first, in the stored encoding.
CHANNELS = 4
MAGIC = b"DDS "
HEADER_SIZE = 124
PIXEL_FORMAT_SIZE = 32
FILE_HEADER_LENGTH = 4 + HEADER_SIZE
PIXEL_FORMAT_OFFSET = 4 + 72
DDSD_CAPS, DDSD_HEIGHT, DDSD_WIDTH, DDSD_PITCH, DDSD_PIXEL_FORMAT, DDSD_MIP_MAP_COUNT = 0x1, 0x2, 0x4, 0x8, 0x1000, 0x20000
DDS_CAPS_COMPLEX, DDS_CAPS_TEXTURE, DDS_CAPS_MIP_MAP = 0x8, 0x1000, 0x400000
DDPF_ALPHA_PIXELS, DDPF_FOUR_CC, DDPF_RGB = 0x1, 0x4, 0x40
BGRA8_MASKS = (0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000)
FOUR_CC_RGBA16F, FOUR_CC_RGBA32F = 113, 116
BGRA8_BIT_COUNT = 32
MAXIMUM_LEVELS = 64


# The uncompressed layouts the engine decodes without loss. All use the legacy header: the engine's Pfim refuses the DX10 header for half floats.
class DdsStorage(enum.Enum):
    BGRA8 = "bgra8"
    RGBA16F = "rgba16f"
    RGBA32F = "rgba32f"

    @property
    def engine_format(self) -> str:
        return {"bgra8": "BGRA32", "rgba16f": "RGBAHalf", "rgba32f": "RGBAFloat"}[self.value]

    @property
    def bytes_per_channel(self) -> int:
        return {"bgra8": 1, "rgba16f": 2, "rgba32f": 4}[self.value]


SMALLEST_FIRST = (DdsStorage.BGRA8, DdsStorage.RGBA16F, DdsStorage.RGBA32F)


@dataclass(frozen=True)
class DdsLevelPayload:
    width: int
    height: int
    data: bytes


@dataclass(frozen=True)
class DdsPayloads:
    storage: DdsStorage
    levels: list[DdsLevelPayload]


@dataclass
class DdsImage:
    storage: DdsStorage
    levels: list[np.ndarray]


def clamped(values: np.ndarray, low, high) -> np.ndarray:
    # Math.Clamp: below low gives low, above high gives high, anything else (NaN, a signed zero) passes unchanged.
    return np.where(values < low, low, np.where(values > high, high, values)).astype(np.float32)


def image(width: int, height: int) -> np.ndarray:
    if width < 1 or height < 1:
        raise ValueError(f"Size must be positive, got {width}x{height}.")
    return np.zeros((height, width, CHANNELS), dtype=np.float32)


# (byte)MathF.Round: a NaN converts to 0, as .NET's saturating cast does.
def _to_bytes(values: np.ndarray) -> np.ndarray:
    with np.errstate(invalid="ignore"):
        rounded = np.round(clamped(values, np.float32(0), np.float32(1)) * np.float32(255))
    return np.where(np.isnan(rounded), np.float32(0), rounded).astype(np.uint8)


# (Half)value: numpy rounds finite values as .NET does; a NaN keeps its sign and top payload bits and is made quiet.
def _half_bits(values: np.ndarray) -> np.ndarray:
    values = np.ascontiguousarray(values, dtype=np.float32)
    with np.errstate(over="ignore"):
        halves = values.astype(np.float16).view(np.uint16)
    bits = values.view(np.uint32)
    nan_bits = (((bits >> 16) & 0x8000) | 0x7E00 | ((bits & 0x7FFFFF) >> 13)).astype(np.uint16)
    return np.where(np.isnan(values), nan_bits, halves)


# (float)half: a NaN half becomes a quiet float NaN with the same sign and payload, as .NET converts it.
def _from_half_bits(halves: np.ndarray) -> np.ndarray:
    halves = np.ascontiguousarray(halves, dtype=np.uint16)
    values = halves.view(np.float16).astype(np.float32)
    wide = halves.astype(np.uint32)
    nan = ((wide & 0x7C00) == 0x7C00) & ((wide & 0x3FF) != 0)
    nan_values = (((wide & 0x8000) << 16) | 0x7FC00000 | ((wide & 0x3FF) << 13)).astype(np.uint32).view(np.float32)
    return np.where(nan, nan_values, values)


def quantize(pixels: np.ndarray, storage: DdsStorage) -> np.ndarray:
    pixels = np.asarray(pixels, dtype=np.float32)
    if storage is DdsStorage.BGRA8:
        return (_to_bytes(pixels).astype(np.float32) / np.float32(255)).astype(np.float32)
    if storage is DdsStorage.RGBA16F:
        return _from_half_bits(_half_bits(pixels))
    return pixels.copy()


def holds_exactly(pixels: np.ndarray, storage: DdsStorage) -> bool:
    if storage is DdsStorage.RGBA32F:
        return True
    pixels = np.asarray(pixels, dtype=np.float32)
    held = np.ascontiguousarray(quantize(pixels, storage))
    # Bit for bit, so a NaN that bgra8 writes as 0, a -0 it writes as +0, or a NaN payload half changes is not held.
    return bool(np.array_equal(held.view(np.uint32), np.ascontiguousarray(pixels).view(np.uint32)))


# The smallest storage that holds every image exactly. A requested storage may be larger, never smaller.
def choose_storage(images, requested: DdsStorage | None = None) -> DdsStorage:
    images = list(images)
    exact = next(storage for storage in SMALLEST_FIRST if all(holds_exactly(each, storage) for each in images))
    if requested is None:
        return exact
    if SMALLEST_FIRST.index(requested) < SMALLEST_FIRST.index(exact):
        raise ValueError(f"Storage {requested.value} cannot hold these images exactly; the smallest that can is {exact.value}.")
    return requested


# The engine's chain (Bitmap2DBase.MipmapLevels): halve with floor, clamp each axis at 1, stop at 1x1.
def mip_sizes(width: int, height: int) -> list[tuple[int, int]]:
    if width < 1 or height < 1:
        raise ValueError(f"Size must be positive, got {width}x{height}.")
    sizes = [(width, height)]
    while width > 1 or height > 1:
        width, height = max(1, width // 2), max(1, height // 2)
        sizes.append((width, height))
    return sizes


# The whole chain down to 1x1. A partial chain makes the engine fall back to FreeImage, which keeps only the first level.
def validate_chain(levels) -> None:
    if not levels:
        raise ValueError("A DDS needs at least one level.")
    height, width = levels[0].shape[:2]
    expected = mip_sizes(width, height)
    if len(levels) != len(expected):
        raise ValueError(f"{width}x{height} needs {len(expected)} levels down to 1x1, got {len(levels)}.")
    for index, level in enumerate(levels):
        if level.shape != (expected[index][1], expected[index][0], CHANNELS):
            raise ValueError(f"Level {index} has shape {level.shape}, expected {expected[index][0]}x{expected[index][1]} RGBA.")


def encode(storage: DdsStorage, levels) -> bytes:
    levels = [np.asarray(level, dtype=np.float32) for level in levels]
    validate_chain(levels)
    height, width = levels[0].shape[:2]
    bytes_per_texel = CHANNELS * storage.bytes_per_channel
    header = bytearray(FILE_HEADER_LENGTH)
    header[0:4] = MAGIC
    flags = DDSD_CAPS | DDSD_HEIGHT | DDSD_WIDTH | DDSD_PIXEL_FORMAT | DDSD_PITCH
    caps = DDS_CAPS_TEXTURE
    if len(levels) > 1:
        flags |= DDSD_MIP_MAP_COUNT
        caps |= DDS_CAPS_COMPLEX | DDS_CAPS_MIP_MAP
    for offset, value in ((4, HEADER_SIZE), (8, flags), (12, height), (16, width), (20, width * bytes_per_texel),
                          (28, len(levels)), (PIXEL_FORMAT_OFFSET, PIXEL_FORMAT_SIZE)):
        struct.pack_into("<I", header, offset, value)
    if storage is DdsStorage.BGRA8:
        struct.pack_into("<I", header, PIXEL_FORMAT_OFFSET + 4, DDPF_RGB | DDPF_ALPHA_PIXELS)
        struct.pack_into("<I", header, PIXEL_FORMAT_OFFSET + 12, BGRA8_BIT_COUNT)
        struct.pack_into("<4I", header, PIXEL_FORMAT_OFFSET + 16, *BGRA8_MASKS)
    else:
        struct.pack_into("<I", header, PIXEL_FORMAT_OFFSET + 4, DDPF_FOUR_CC)
        struct.pack_into("<I", header, PIXEL_FORMAT_OFFSET + 8, FOUR_CC_RGBA16F if storage is DdsStorage.RGBA16F else FOUR_CC_RGBA32F)
    struct.pack_into("<I", header, PIXEL_FORMAT_OFFSET + PIXEL_FORMAT_SIZE, caps)
    parts = [bytes(header)]
    for level in levels:
        if storage is DdsStorage.BGRA8:
            parts.append(_to_bytes(level[..., [2, 1, 0, 3]]).tobytes())
        elif storage is DdsStorage.RGBA16F:
            parts.append(_half_bits(level).astype("<u2").tobytes())
        else:
            parts.append(level.astype("<f4").tobytes())
    return b"".join(parts)


def _read_storage(data: bytes) -> DdsStorage:
    pixel_flags, four_cc, bit_count = struct.unpack_from("<III", data, PIXEL_FORMAT_OFFSET + 4)
    if pixel_flags & DDPF_FOUR_CC:
        if four_cc == FOUR_CC_RGBA16F:
            return DdsStorage.RGBA16F
        if four_cc == FOUR_CC_RGBA32F:
            return DdsStorage.RGBA32F
        raise NotImplementedError(f"DDS fourCC 0x{four_cc:08x} is not one of the uncompressed layouts this library reads.")
    masks = struct.unpack_from("<4I", data, PIXEL_FORMAT_OFFSET + 16)
    if pixel_flags & DDPF_RGB and bit_count == BGRA8_BIT_COUNT and masks == BGRA8_MASKS:
        return DdsStorage.BGRA8
    raise NotImplementedError(f"DDS pixel format flags 0x{pixel_flags:x} with {bit_count} bits is not one of the uncompressed layouts this library reads.")


def level_payloads(data: bytes) -> DdsPayloads:
    if len(data) < FILE_HEADER_LENGTH or data[:4] != MAGIC:
        raise AssetFormatError("Not a DDS file.")
    (size,) = struct.unpack_from("<I", data, 4)
    if size != HEADER_SIZE:
        raise AssetFormatError(f"DDS header size {size}, expected {HEADER_SIZE}.")
    height, width = struct.unpack_from("<II", data, 12)
    (mip_count,) = struct.unpack_from("<I", data, 28)
    if not 0 < width <= 0x7FFFFFFF or not 0 < height <= 0x7FFFFFFF:
        raise AssetFormatError(f"DDS size {width}x{height}.")
    storage = _read_storage(data)
    bytes_per_texel = CHANNELS * storage.bytes_per_channel
    offset = FILE_HEADER_LENGTH
    payloads = []
    for level_width, level_height in mip_sizes(width, height)[: min(max(mip_count, 1), MAXIMUM_LEVELS)]:
        length = level_width * level_height * bytes_per_texel
        if offset + length > len(data):
            raise AssetFormatError("The DDS file ends inside its mip chain.")
        payloads.append(DdsLevelPayload(level_width, level_height, bytes(data[offset:offset + length])))
        offset += length
    return DdsPayloads(storage, payloads)


def decode(data: bytes) -> DdsImage:
    payloads = level_payloads(data)
    levels = []
    for payload in payloads.levels:
        shape = (payload.height, payload.width, CHANNELS)
        if payloads.storage is DdsStorage.BGRA8:
            stored = np.frombuffer(payload.data, dtype=np.uint8).reshape(shape)[..., [2, 1, 0, 3]]
            levels.append((stored.astype(np.float32) / np.float32(255)).astype(np.float32))
        elif payloads.storage is DdsStorage.RGBA16F:
            levels.append(_from_half_bits(np.frombuffer(payload.data, dtype="<u2").reshape(shape)))
        else:
            levels.append(np.frombuffer(payload.data, dtype="<f4").reshape(shape).astype(np.float32))
    return DdsImage(payloads.storage, levels)


def read_file(path: str | Path) -> DdsImage:
    return decode(Path(path).read_bytes())


def write_file(path: str | Path, storage: DdsStorage, levels) -> None:
    Path(path).write_bytes(encode(storage, levels))
