from __future__ import annotations

import enum
import struct
import zlib
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from .pixel_image import PixelImage, PixelLayout
from .png_read import ADAM7, MAX_ICC_NAME_BYTES, PngColourType, PngInfo, SIGNATURE, _Header, _passes


IDAT_CHUNK_BYTES = 1 << 18
FILTER_COUNT = 5
DEFAULT_COMPRESSION_LEVEL = 6


class PngFilterChoice(enum.IntEnum):
    """Adaptive picks the smallest sum of signed-byte magnitudes per row, as libpng does."""

    ADAPTIVE = -1
    NONE = 0
    SUB = 1
    UP = 2
    AVERAGE = 3
    PAETH = 4


@dataclass
class PngWriteOptions:
    filter: PngFilterChoice = PngFilterChoice.ADAPTIVE
    compression: int = DEFAULT_COMPRESSION_LEVEL
    interlaced: bool = False
    metadata: PngInfo | None = None


def write_file(path: str | Path, image: PixelImage, options: PngWriteOptions | None = None) -> None:
    Path(path).write_bytes(write(image, options))


def _chunk(chunk_type: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(data, zlib.crc32(chunk_type))
    return struct.pack(">I", len(data)) + chunk_type + data + struct.pack(">I", crc)


def write(image: PixelImage, options: PngWriteOptions | None = None) -> bytes:
    """Lossless: nothing is palettised or reduced in depth."""
    options = options or PngWriteOptions()
    if not isinstance(options.filter, PngFilterChoice):
        raise ValueError(f"Unknown filter choice {options.filter}.")
    if not 0 <= options.compression <= 9:
        raise ValueError(f"A compression level is 0 to 9, got {options.compression}.")
    colour_type = {PixelLayout.GRAY: PngColourType.GRAY, PixelLayout.GRAY_ALPHA: PngColourType.GRAY_ALPHA,
                   PixelLayout.RGB: PngColourType.RGB}.get(image.layout, PngColourType.RGBA)
    output = bytearray(SIGNATURE)
    output += _chunk(b"IHDR", struct.pack(">IIBBBBB", image.width, image.height, image.bit_depth, colour_type, 0, 0, 1 if options.interlaced else 0))

    metadata = options.metadata
    if metadata is not None:
        if metadata.icc_profile is not None:
            output += _chunk(b"iCCP", _icc_chunk(metadata.icc_profile_name or "ICC profile", metadata.icc_profile, options.compression))
        if metadata.srgb_intent is not None:
            output += _chunk(b"sRGB", bytes([metadata.srgb_intent]))
        if metadata.gamma is not None:
            output += _chunk(b"gAMA", struct.pack(">I", metadata.gamma))
        key = metadata.transparent_colour
        if (key is not None and metadata.bit_depth == image.bit_depth and len(key) == image.channels
                and image.layout in (PixelLayout.GRAY, PixelLayout.RGB)):
            output += _chunk(b"tRNS", struct.pack(f">{len(key)}H", *key))

    compressed = _deflate(image, options)
    for start in range(0, len(compressed), IDAT_CHUNK_BYTES):
        output += _chunk(b"IDAT", compressed[start:start + IDAT_CHUNK_BYTES])
    output += _chunk(b"IEND", b"")
    return bytes(output)


def _icc_chunk(name: str, profile: bytes, level: int) -> bytes:
    name_bytes = name.encode("latin-1", errors="replace")
    if not 1 <= len(name_bytes) <= MAX_ICC_NAME_BYTES:
        raise ValueError(f"An ICC profile name is 1 to 79 bytes, got {len(name_bytes)}.")
    return name_bytes + b"\x00\x00" + zlib.compress(profile, level)


def _deflate(image: PixelImage, options: PngWriteOptions) -> bytes:
    step = image.channels * image.bytes_per_sample
    compressor = zlib.compressobj(options.compression)
    pieces = []
    pixels = np.frombuffer(image.samples, dtype=np.uint8).reshape(image.height, image.width, step)
    if not options.interlaced:
        pieces.append(_filter_rows(pixels.reshape(image.height, image.width * step), step, options.filter, compressor))
    else:
        for width, height, pass_index in _passes(_Header(image.width, image.height, image.bit_depth, PngColourType.GRAY, True)):
            start_x, start_y, step_x, step_y = ADAM7[pass_index]
            section = pixels[start_y::step_y, start_x::step_x].reshape(height, width * step)
            pieces.append(_filter_rows(section, step, options.filter, compressor))
    pieces.append(compressor.flush())
    return b"".join(pieces)


def _filter_rows(rows: np.ndarray, step: int, choice: PngFilterChoice, compressor) -> bytes:
    compressed = []
    prior = None
    for row in rows:
        if choice == PngFilterChoice.ADAPTIVE:
            best_filter, best_cost, best_bytes = 0, None, None
            for filter_type in range(FILTER_COUNT):
                filtered = _apply_filter(filter_type, row, prior, step)
                cost = int(np.where(filtered < 128, filtered, 256 - filtered.astype(np.int64)).sum())
                if best_cost is None or cost < best_cost:
                    best_filter, best_cost, best_bytes = filter_type, cost, filtered
        else:
            best_filter = int(choice)
            best_bytes = _apply_filter(best_filter, row, prior, step)
        compressed.append(compressor.compress(bytes([best_filter]) + best_bytes.tobytes()))
        prior = row
    return b"".join(compressed)


def _apply_filter(filter_type: int, current: np.ndarray, prior: np.ndarray | None, step: int) -> np.ndarray:
    """The forward filters, each byte minus its prediction modulo 256, a missing row above read as zeros."""
    if filter_type == 0:
        return current
    values = current.astype(np.int64)
    left = np.zeros_like(values)
    left[step:] = values[:max(len(values) - step, 0)]
    above = prior.astype(np.int64) if prior is not None else np.zeros_like(values)
    if filter_type == 1:
        prediction = left
    elif filter_type == 2:
        prediction = above
    elif filter_type == 3:
        prediction = (left + above) >> 1
    else:
        upper_left = np.zeros_like(values)
        upper_left[step:] = above[:max(len(values) - step, 0)]
        distance_left = np.abs(above - upper_left)
        distance_above = np.abs(left - upper_left)
        distance_upper_left = np.abs(left + above - 2 * upper_left)
        prediction = np.where(distance_above < distance_left, above, left)
        best = np.minimum(distance_above, distance_left)
        prediction = np.where(distance_upper_left < best, upper_left, prediction)
    return ((values - prediction) & 0xFF).astype(np.uint8)
