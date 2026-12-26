from __future__ import annotations

import enum
import struct
import zlib
from dataclasses import dataclass, field, replace
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import MAX_ARRAY_BYTES, PixelImage, PixelLayout, UnsupportedImageError

SIGNATURE = b"\x89PNG\r\n\x1a\n"
CHUNK_HEADER_BYTES = 8
CHUNK_CRC_BYTES = 4
MAX_CHUNK_LENGTH = 0x7FFF_FFFF
MAX_ICC_NAME_BYTES = 79
IDAT_CHUNK_BYTES = 1 << 18
FILTER_COUNT = 5
DEFAULT_COMPRESSION_LEVEL = 6
ANIMATION_CONTROL_BYTES = 8
FRAME_CONTROL_BYTES = 26
SEQUENCE_NUMBER_BYTES = 4
IMPLICIT_DELAY_DENOMINATOR = 100
MAX_ICC_PROFILE_BYTES = 64 << 20
MAX_DEFLATE_RATIO = 1032
INFLATE_BLOCK_BYTES = 1 << 16
ANIMATION_CHUNK_NAMES = ("acTL", "fcTL", "fdAT")

# First column, first row, column step and row step of each Adam7 pass.
ADAM7 = ((0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2))


class PngColourType(enum.IntEnum):
    GRAY = 0
    RGB = 2
    PALETTE = 3
    GRAY_ALPHA = 4
    RGBA = 6

    @property
    def display_name(self) -> str:
        return {0: "Gray", 2: "Rgb", 3: "Palette", 4: "GrayAlpha", 6: "Rgba"}[self.value]


class PngFilterChoice(enum.IntEnum):
    """Adaptive picks the smallest sum of signed-byte magnitudes per row, as libpng does."""

    ADAPTIVE = -1
    NONE = 0
    SUB = 1
    UP = 2
    AVERAGE = 3
    PAETH = 4


class ApngDispose(enum.IntEnum):
    NONE = 0
    BACKGROUND = 1
    PREVIOUS = 2


class ApngBlend(enum.IntEnum):
    SOURCE = 0
    OVER = 1


@dataclass
class PngInfo:
    """What the file said besides its samples, gamma, sRGB intent and ICC profile kept but never applied."""

    colour_type: PngColourType
    bit_depth: int
    interlaced: bool = False
    gamma: int | None = None
    srgb_intent: int | None = None
    icc_profile_name: str | None = None
    icc_profile: bytes | None = None
    transparent_colour: tuple[int, ...] | None = None
    palette_size: int = 0
    skipped_chunks: list[str] = field(default_factory=list)
    damaged_chunks: list[str] = field(default_factory=list)


@dataclass
class PngImage:
    pixels: PixelImage
    info: PngInfo

    def with_transparent_colour_as_alpha(self) -> PixelImage:
        """The colour key becomes alpha 0 and every other texel opaque, an image without a key unchanged."""
        key = self.info.transparent_colour
        if key is None:
            return self.pixels
        source = self.pixels
        layout = PixelLayout.GRAY_ALPHA if source.layout == PixelLayout.GRAY else PixelLayout.RGBA
        scale = 255 // ((1 << self.info.bit_depth) - 1) if source.bit_depth == 8 and self.info.bit_depth < 8 else 1
        values = source.sample_array()
        matches = np.ones(values.shape[0], dtype=bool)
        for channel in range(source.channels):
            matches &= values[:, channel] == key[channel] * scale
        alpha = np.where(matches, 0, source.max_sample)
        combined = np.concatenate([values, alpha[:, None]], axis=1)
        return PixelImage.from_sample_array(source.width, source.height, layout, source.bit_depth, combined)


@dataclass(frozen=True)
class ApngFrameControl:
    """One fcTL as stored, so a zero delay denominator is still 0 here."""

    x: int
    y: int
    width: int
    height: int
    delay_numerator: int
    delay_denominator: int
    dispose: ApngDispose
    blend: ApngBlend


@dataclass
class ApngImage:
    animation: AnimatedImage
    info: PngInfo
    controls: list[ApngFrameControl]
    declared_plays: int


@dataclass
class PngWriteOptions:
    filter: PngFilterChoice = PngFilterChoice.ADAPTIVE
    compression: int = DEFAULT_COMPRESSION_LEVEL
    interlaced: bool = False
    metadata: PngInfo | None = None


@dataclass(frozen=True)
class _Header:
    width: int
    height: int
    bit_depth: int
    colour_type: PngColourType
    interlaced: bool

    @property
    def channels(self) -> int:
        return _channels_of(self.colour_type)

    @property
    def bits_per_pixel(self) -> int:
        return self.channels * self.bit_depth

    @property
    def filter_step(self) -> int:
        return max(1, self.bits_per_pixel // 8)

    def row_bytes(self, width: int) -> int:
        return (width * self.bits_per_pixel + 7) // 8


@dataclass(frozen=True)
class _AnimationChunk:
    name: str
    data_start: int
    length: int
    after_image_data: bool


@dataclass
class _ParsedPng:
    header: _Header
    info: PngInfo
    palette: bytes
    palette_alpha: bytes | None
    image_data: list[tuple[int, int]]
    animation_chunks: list[_AnimationChunk]


def is_png(data: bytes) -> bool:
    return bytes(data[:len(SIGNATURE)]) == SIGNATURE


def _channels_of(colour_type: PngColourType) -> int:
    return {PngColourType.GRAY: 1, PngColourType.RGB: 3, PngColourType.PALETTE: 1, PngColourType.GRAY_ALPHA: 2}.get(colour_type, 4)


def _allows_depth(colour_type: PngColourType, bit_depth: int) -> bool:
    if colour_type == PngColourType.GRAY:
        return bit_depth in (1, 2, 4, 8, 16)
    if colour_type == PngColourType.PALETTE:
        return bit_depth in (1, 2, 4, 8)
    return bit_depth in (8, 16)


def _chunk_name(chunk_type: bytes) -> str:
    return "".join(chr(value) if 32 <= value <= 126 else "?" for value in chunk_type)


def _is_critical(chunk_type: bytes) -> bool:
    return (chunk_type[0] & 0x20) == 0


def read_file(path: str | Path) -> PngImage:
    return read(Path(path).read_bytes())


def read(file: bytes) -> PngImage:
    """Like libpng, a damaged ancillary chunk is dropped and named in damaged_chunks, other damage refuses."""
    parsed = _parse_chunks(file)
    pixels = _reconstruct(parsed.header, file, parsed.image_data, parsed.palette, parsed.palette_alpha)
    return PngImage(pixels, parsed.info)


def _inflate(data: bytes, what: str, limit: int) -> bytes:
    """A stream cut short gives the bytes it held, as .NET does."""
    decompressor = zlib.decompressobj()
    try:
        output = decompressor.decompress(data, limit)
        # The rest is inflated in blocks and dropped, so damage there still refuses.
        rest = decompressor.unconsumed_tail
        while not decompressor.eof:
            dropped = decompressor.decompress(rest, INFLATE_BLOCK_BYTES)
            rest = decompressor.unconsumed_tail
            if not dropped and not rest:
                break
    except zlib.error as error:
        raise AssetFormatError(f"The {what} does not inflate: {error}.") from None
    return output


def _parse_chunks(file: bytes) -> _ParsedPng:
    view = memoryview(file)
    if not is_png(file):
        raise AssetFormatError("Not a PNG file: the 8-byte signature does not match.")
    header = None
    palette_seen = idat_seen = idat_ended = end_seen = False
    palette = b""
    palette_alpha = None
    transparent_colour = None
    gamma = srgb_intent = icc_name = icc_profile = None
    skipped: list[str] = []
    damaged: list[str] = []
    image_ranges: list[tuple[int, int]] = []
    animation_chunks: list[_AnimationChunk] = []

    position = len(SIGNATURE)
    while not end_seen:
        if len(file) - position < CHUNK_HEADER_BYTES + CHUNK_CRC_BYTES:
            raise AssetFormatError(f"The file ends at byte {len(file)} inside a chunk header; the IEND chunk is missing.")
        length, = struct.unpack_from(">I", file, position)
        chunk_type = bytes(view[position + 4:position + 8])
        name = _chunk_name(chunk_type)
        if length > MAX_CHUNK_LENGTH:
            raise AssetFormatError(f"Chunk {name} at byte {position} claims {length} bytes, over the 2^31-1 limit.")
        data_start = position + CHUNK_HEADER_BYTES
        if len(file) - data_start < length + CHUNK_CRC_BYTES:
            raise AssetFormatError(f"Chunk {name} at byte {position} claims {length} bytes, past the end of the file.")
        data = view[data_start:data_start + length]
        stored_crc, = struct.unpack_from(">I", file, data_start + length)
        actual_crc = zlib.crc32(view[position + 4:data_start + length])
        chunk_start = position
        position = data_start + length + CHUNK_CRC_BYTES
        if stored_crc != actual_crc:
            if header is not None and not _is_critical(chunk_type):
                damaged.append(name)
                continue
            raise AssetFormatError(f"Chunk {name} at byte {chunk_start} fails its CRC: stored {stored_crc:08X}, computed {actual_crc:08X}.")

        if header is None and name != "IHDR":
            raise AssetFormatError(f"The first chunk is {name}; a PNG starts with IHDR.")
        if idat_seen and name != "IDAT":
            idat_ended = True

        if name == "IHDR":
            if header is not None:
                raise AssetFormatError("The file has a second IHDR chunk.")
            header = _parse_header(bytes(data))
        elif name == "PLTE":
            if palette_seen:
                raise AssetFormatError("The file has a second PLTE chunk.")
            if idat_seen:
                raise AssetFormatError("PLTE comes after IDAT.")
            if header.colour_type in (PngColourType.GRAY, PngColourType.GRAY_ALPHA):
                raise AssetFormatError(f"A {header.colour_type.display_name} image cannot have a PLTE chunk.")
            entries = length // 3
            if length % 3 != 0 or entries < 1 or entries > 256:
                raise AssetFormatError(f"PLTE holds {length} bytes; it needs 1 to 256 RGB entries.")
            if header.colour_type == PngColourType.PALETTE and entries > 1 << header.bit_depth:
                raise AssetFormatError(f"PLTE holds {entries} entries, more than {header.bit_depth}-bit indices reach.")
            palette = bytes(data)
            palette_seen = True
        elif name == "IDAT":
            if idat_ended:
                raise AssetFormatError("The IDAT chunks are not consecutive.")
            if header.colour_type == PngColourType.PALETTE and not palette_seen:
                raise AssetFormatError("A palette image has IDAT before its PLTE chunk.")
            idat_seen = True
            image_ranges.append((data_start, length))
        elif name == "IEND":
            end_seen = True
        elif name == "CgBI":
            raise UnsupportedImageError(
                "The file has a CgBI chunk: it is Apple's iPhone-optimised PNG variant (raw deflate, BGRA, premultiplied alpha), which is not PNG.")
        elif name in ANIMATION_CHUNK_NAMES:
            skipped.append(name)
            animation_chunks.append(_AnimationChunk(name, data_start, length, idat_seen))
        elif _is_critical(chunk_type):
            raise UnsupportedImageError(f"The file has the critical chunk {name}, which this reader does not know.")
        elif idat_seen and name in ("tRNS", "gAMA", "sRGB", "iCCP"):
            skipped.append(name)
        elif name == "tRNS":
            if palette_alpha is not None or transparent_colour is not None:
                raise AssetFormatError("The file has a second tRNS chunk.")
            if header.colour_type == PngColourType.PALETTE:
                if not palette_seen:
                    raise AssetFormatError("tRNS comes before PLTE.")
                if length > len(palette) // 3:
                    raise AssetFormatError(f"tRNS holds {length} alpha values for a {len(palette) // 3}-entry palette.")
                palette_alpha = bytes(data)
            elif header.colour_type in (PngColourType.GRAY, PngColourType.RGB):
                samples = 1 if header.colour_type == PngColourType.GRAY else 3
                if length != samples * 2:
                    raise AssetFormatError(f"tRNS on a {header.colour_type.display_name} image holds {samples * 2} bytes, not {length}.")
                key = struct.unpack(f">{samples}H", data)
                for value in key:
                    if value >= 1 << header.bit_depth:
                        raise AssetFormatError(f"tRNS colour sample {value} does not fit {header.bit_depth} bits.")
                transparent_colour = key
            else:
                raise AssetFormatError(f"A {header.colour_type.display_name} image already has alpha and cannot have tRNS.")
        elif name == "gAMA":
            if length != 4:
                raise AssetFormatError(f"gAMA holds {length} bytes, not 4.")
            gamma, = struct.unpack(">I", data)
        elif name == "sRGB":
            if length != 1:
                raise AssetFormatError(f"sRGB holds {length} bytes, not 1.")
            srgb_intent = data[0]
        elif name == "iCCP":
            icc_name, icc_profile = _parse_icc(bytes(data))
        else:
            skipped.append(name)

    if not idat_seen:
        raise AssetFormatError("The file has no IDAT chunk.")
    if header.colour_type == PngColourType.PALETTE and not palette_seen:
        raise AssetFormatError("A palette image has no PLTE chunk.")
    info = PngInfo(
        colour_type=header.colour_type, bit_depth=header.bit_depth, interlaced=header.interlaced, gamma=gamma,
        srgb_intent=srgb_intent, icc_profile_name=icc_name, icc_profile=icc_profile, transparent_colour=transparent_colour,
        palette_size=len(palette) // 3, skipped_chunks=skipped, damaged_chunks=damaged)
    return _ParsedPng(header, info, palette, palette_alpha, image_ranges, animation_chunks)


def _parse_header(data: bytes) -> _Header:
    if len(data) != 13:
        raise AssetFormatError(f"IHDR holds {len(data)} bytes, not 13.")
    width, height, bit_depth, colour_value, compression, filter_method, interlace = struct.unpack(">IIBBBBB", data)
    if width == 0 or height == 0 or width > MAX_CHUNK_LENGTH or height > MAX_CHUNK_LENGTH:
        raise AssetFormatError(f"IHDR gives the size {width}x{height}; each side is 1 to 2^31-1.")
    if colour_value not in PngColourType._value2member_map_:
        raise AssetFormatError(f"IHDR gives colour type {colour_value}, which PNG does not define.")
    colour_type = PngColourType(colour_value)
    if not _allows_depth(colour_type, bit_depth):
        raise AssetFormatError(f"IHDR gives bit depth {bit_depth}, which colour type {colour_type.display_name} does not allow.")
    if compression != 0:
        raise AssetFormatError(f"IHDR gives compression method {compression}; PNG defines only 0.")
    if filter_method != 0:
        raise AssetFormatError(f"IHDR gives filter method {filter_method}; PNG defines only 0.")
    if interlace > 1:
        raise AssetFormatError(f"IHDR gives interlace method {interlace}; PNG defines 0 and 1.")
    output_channels = 4 if colour_type == PngColourType.PALETTE else _channels_of(colour_type)
    if width * height * output_channels * (2 if bit_depth == 16 else 1) > MAX_ARRAY_BYTES:
        raise AssetFormatError(f"A {width}x{height} image does not fit in one array.")
    return _Header(width, height, bit_depth, colour_type, interlace == 1)


def _parse_icc(data: bytes) -> tuple[str, bytes]:
    terminator = data.find(b"\x00")
    if terminator < 1 or terminator > MAX_ICC_NAME_BYTES:
        raise AssetFormatError("iCCP has no profile name of 1 to 79 bytes.")
    if terminator + 2 > len(data):
        raise AssetFormatError("iCCP ends after its name.")
    if data[terminator + 1] != 0:
        raise AssetFormatError(f"iCCP gives compression method {data[terminator + 1]}; PNG defines only 0.")
    profile = _inflate(data[terminator + 2:], "iCCP profile", MAX_ICC_PROFILE_BYTES + 1)
    if len(profile) > MAX_ICC_PROFILE_BYTES:
        raise AssetFormatError(f"The iCCP profile inflates past {MAX_ICC_PROFILE_BYTES} bytes.")
    return data[:terminator].decode("latin-1"), profile


def _passes(header: _Header) -> list[tuple[int, int, int]]:
    if not header.interlaced:
        return [(header.width, header.height, -1)]
    passes = []
    for index, (x, y, step_x, step_y) in enumerate(ADAM7):
        width = (header.width - x + step_x - 1) // step_x
        height = (header.height - y + step_y - 1) // step_y
        if width > 0 and height > 0:
            passes.append((width, height, index))
    return passes


def _raw_size(header: _Header) -> int:
    return sum(height * (1 + header.row_bytes(width)) for width, height, _ in _passes(header))


def _palette_table(palette: bytes, palette_alpha: bytes | None, pixel_bytes: int) -> np.ndarray:
    table = np.zeros((256, pixel_bytes), dtype=np.uint8)
    entries = len(palette) // 3
    table[:entries, 0:3] = np.frombuffer(palette, dtype=np.uint8).reshape(entries, 3)
    if pixel_bytes == 4:
        table[:entries, 3] = 255
        if palette_alpha is not None:
            table[:len(palette_alpha), 3] = np.frombuffer(palette_alpha, dtype=np.uint8)
    return table


def _reconstruct(header: _Header, file: bytes, ranges: list[tuple[int, int]], palette: bytes, palette_alpha: bytes | None) -> PixelImage:
    """Reads to the zlib stream's end so its Adler-32 is checked, ignoring trailing data as libpng does."""
    if header.colour_type == PngColourType.GRAY:
        layout = PixelLayout.GRAY
    elif header.colour_type == PngColourType.GRAY_ALPHA:
        layout = PixelLayout.GRAY_ALPHA
    elif header.colour_type == PngColourType.RGB:
        layout = PixelLayout.RGB
    elif header.colour_type == PngColourType.RGBA:
        layout = PixelLayout.RGBA
    else:
        layout = PixelLayout.RGBA if palette_alpha is not None else PixelLayout.RGB
    bit_depth = 16 if header.bit_depth == 16 else 8
    pixel_bytes = int(layout) * (bit_depth // 8)
    palette_table = _palette_table(palette, palette_alpha, pixel_bytes) if header.colour_type == PngColourType.PALETTE else None
    palette_entries = len(palette) // 3
    filter_step = header.filter_step

    compressed_bytes = sum(length for _, length in ranges)
    if compressed_bytes * MAX_DEFLATE_RATIO < header.width * header.height * header.bits_per_pixel // 8:
        raise AssetFormatError(f"The IDAT data is {compressed_bytes} bytes, too few to fill a {header.width}x{header.height} image.")
    raw = _inflate(b"".join(file[offset:offset + length] for offset, length in ranges), "IDAT data", _raw_size(header))
    pixels = np.zeros((header.height, header.width, pixel_bytes), dtype=np.uint8)
    position = 0
    for width, height, pass_index in _passes(header):
        row_bytes = header.row_bytes(width)
        prior = None
        for row in range(height):
            if position + 1 + row_bytes > len(raw):
                raise AssetFormatError(f"The IDAT data inflates to fewer than the {_raw_size(header)} bytes the image needs.")
            current = bytearray(raw[position + 1:position + 1 + row_bytes])
            _unfilter(raw[position], current, prior, filter_step, position)
            position += 1 + row_bytes
            expanded = _expand_row(header, current, width, palette_table, palette_entries, pixel_bytes)
            if pass_index < 0:
                pixels[row] = expanded
            else:
                start_x, start_y, step_x, step_y = ADAM7[pass_index]
                pixels[start_y + row * step_y, start_x::step_x] = expanded
            prior = current
    return PixelImage(header.width, header.height, layout, bit_depth, pixels.tobytes())


def _expand_row(header: _Header, row: bytearray, width: int, palette_table: np.ndarray | None, palette_entries: int, pixel_bytes: int) -> np.ndarray:
    depth = header.bit_depth
    values = np.frombuffer(row, dtype=np.uint8)
    if header.colour_type != PngColourType.PALETTE and depth >= 8:
        return values[:width * pixel_bytes].reshape(width, pixel_bytes)
    if depth == 8:
        indices = values[:width]
    else:
        shifts = np.arange(8 // depth)[::-1] * depth
        indices = ((values[:, None] >> shifts[None, :]) & ((1 << depth) - 1)).reshape(-1)[:width]
    if header.colour_type == PngColourType.PALETTE:
        past = indices >= palette_entries
        if past.any():
            raise AssetFormatError(f"A pixel uses palette index {int(indices[past][0])}; the palette has {palette_entries} entries.")
        return palette_table[indices]
    return (indices * (255 // ((1 << depth) - 1))).astype(np.uint8).reshape(width, 1)


def _paeth(left: int, above: int, upper_left: int) -> int:
    distance_left = abs(above - upper_left)
    distance_above = abs(left - upper_left)
    distance_upper_left = abs(left + above - 2 * upper_left)
    prediction, best = left, distance_left
    if distance_above < best:
        prediction = above
    best = min(distance_above, best)
    if distance_upper_left < best:
        prediction = upper_left
    return prediction


def _unfilter(filter_type: int, current: bytearray, prior: bytearray | None, step: int, offset: int) -> None:
    length = len(current)
    if filter_type == 0:
        return
    if filter_type == 1:
        view = np.frombuffer(current, dtype=np.uint8)
        for start in range(min(step, length)):
            view[start::step] = np.cumsum(view[start::step], dtype=np.uint8)
    elif filter_type == 2:
        if prior is not None:
            view = np.frombuffer(current, dtype=np.uint8)
            view += np.frombuffer(prior, dtype=np.uint8)
    elif filter_type == 3:
        if prior is None:
            for index in range(step, length):
                current[index] = (current[index] + (current[index - step] >> 1)) & 0xFF
            return
        for index in range(min(step, length)):
            current[index] = (current[index] + (prior[index] >> 1)) & 0xFF
        for index in range(step, length):
            current[index] = (current[index] + ((current[index - step] + prior[index]) >> 1)) & 0xFF
    elif filter_type == 4:
        if prior is None:
            for index in range(step, length):
                current[index] = (current[index] + current[index - step]) & 0xFF
            return
        for index in range(min(step, length)):
            current[index] = (current[index] + prior[index]) & 0xFF
        for index in range(step, length):
            predicted = _paeth(current[index - step], prior[index], prior[index - step])
            current[index] = (current[index] + predicted) & 0xFF
    else:
        raise AssetFormatError(f"The row at byte {offset} of the inflated data has filter type {filter_type}; PNG defines 0 to 4.")


def is_animated(file: bytes) -> bool:
    if not is_png(file):
        return False
    return any(chunk.name == "acTL" and not chunk.after_image_data for chunk in _parse_chunks(file).animation_chunks)


def read_animated_file(path: str | Path) -> ApngImage:
    return read_animated(Path(path).read_bytes())


def read_animated(file: bytes) -> ApngImage:
    """Every frame is the full canvas at the file's bit depth, as RGBA."""
    parsed = _parse_chunks(file)
    damaged = next((name for name in parsed.info.damaged_chunks if name in ANIMATION_CHUNK_NAMES), None)
    if damaged is not None:
        raise AssetFormatError(f"The animation chunk {damaged} fails its CRC, so the frames cannot be trusted.")
    chunks = parsed.animation_chunks
    controls = [chunk for chunk in chunks if chunk.name == "acTL"]
    if not controls or controls[0].after_image_data:
        raise AssetFormatError("The file has no acTL chunk before its image data, so it is a still PNG; read it with png.read.")
    if len(controls) > 1:
        raise AssetFormatError("The file has a second acTL chunk.")
    control = _chunk_data(file, controls[0])
    if len(control) != ANIMATION_CONTROL_BYTES:
        raise AssetFormatError(f"acTL holds {len(control)} bytes, not {ANIMATION_CONTROL_BYTES}.")
    declared_frames, declared_plays = struct.unpack(">II", control)
    if declared_frames == 0:
        raise AssetFormatError("acTL declares 0 frames.")
    if declared_plays > MAX_CHUNK_LENGTH:
        raise AssetFormatError(f"acTL declares {declared_plays} plays.")

    header = parsed.header
    frames: list[tuple[ApngFrameControl, list[tuple[int, int]]]] = []
    default_image_is_frame = False
    expected_sequence = 0
    for chunk in chunks:
        if chunk.name == "acTL":
            continue
        data = _chunk_data(file, chunk)
        if len(data) < SEQUENCE_NUMBER_BYTES:
            raise AssetFormatError(f"{chunk.name} holds {len(data)} bytes, too few for its sequence number.")
        sequence, = struct.unpack_from(">I", data)
        if sequence != expected_sequence:
            raise AssetFormatError(f"{chunk.name} has sequence number {sequence} where {expected_sequence} comes next.")
        expected_sequence += 1
        if chunk.name == "fcTL":
            frame_control = _parse_frame_control(data, header, len(frames))
            if not chunk.after_image_data:
                if frames:
                    raise AssetFormatError("Two fcTL chunks come before the image data.")
                if (frame_control.x, frame_control.y, frame_control.width, frame_control.height) != (0, 0, header.width, header.height):
                    raise AssetFormatError(
                        f"The fcTL of the default image gives {frame_control.width}x{frame_control.height} at "
                        f"({frame_control.x}, {frame_control.y}); it must cover the whole {header.width}x{header.height} image.")
                default_image_is_frame = True
                frames.append((frame_control, list(parsed.image_data)))
            else:
                frames.append((frame_control, []))
        else:
            if not chunk.after_image_data:
                raise AssetFormatError("An fdAT chunk comes before the image data.")
            if not frames:
                raise AssetFormatError("An fdAT chunk comes before any fcTL.")
            if default_image_is_frame and len(frames) == 1:
                raise AssetFormatError("An fdAT chunk adds to the default image, which IDAT already holds.")
            frames[-1][1].append((chunk.data_start + SEQUENCE_NUMBER_BYTES, chunk.length - SEQUENCE_NUMBER_BYTES))
    if len(frames) != declared_frames:
        raise AssetFormatError(f"acTL declares {declared_frames} frames; the file has {len(frames)}.")
    for index, (_, ranges) in enumerate(frames):
        if not ranges:
            raise AssetFormatError(f"Frame {index} has no image data.")

    canvas = _Canvas(header.width, header.height, 16 if header.bit_depth == 16 else 8)
    animation_frames = []
    for frame_control, ranges in frames:
        frame_header = replace(header, width=frame_control.width, height=frame_control.height)
        decoded = _reconstruct(frame_header, file, ranges, parsed.palette, parsed.palette_alpha)
        frame = PngImage(decoded, parsed.info).with_transparent_colour_as_alpha().to_rgba()
        before = canvas.copy_region(frame_control) if frame_control.dispose == ApngDispose.PREVIOUS else None
        canvas.draw(frame, frame_control)
        animation_frames.append(AnimationFrame(canvas.snapshot(), _delay(frame_control)))
        if frame_control.dispose == ApngDispose.BACKGROUND:
            canvas.clear(frame_control)
        elif before is not None:
            canvas.restore(frame_control, before)

    fallback = None if default_image_is_frame else _reconstruct(header, file, parsed.image_data, parsed.palette, parsed.palette_alpha)
    animation = AnimatedImage(animation_frames, declared_plays, ImageFileFormat.PNG, fallback)
    return ApngImage(animation, parsed.info, [frame_control for frame_control, _ in frames], declared_plays)


def _chunk_data(file: bytes, chunk: _AnimationChunk) -> bytes:
    return file[chunk.data_start:chunk.data_start + chunk.length]


def _delay(control: ApngFrameControl) -> FrameDelay:
    denominator = control.delay_denominator or IMPLICIT_DELAY_DENOMINATOR
    return FrameDelay(control.delay_numerator, denominator)


def _parse_frame_control(data: bytes, header: _Header, index: int) -> ApngFrameControl:
    if len(data) != FRAME_CONTROL_BYTES:
        raise AssetFormatError(f"The fcTL of frame {index} holds {len(data)} bytes, not {FRAME_CONTROL_BYTES}.")
    _, width, height, x, y, delay_numerator, delay_denominator, dispose, blend = struct.unpack(">IIIIIHHBB", data)
    if width == 0 or height == 0 or x + width > header.width or y + height > header.height:
        raise AssetFormatError(f"Frame {index} is {width}x{height} at ({x}, {y}), outside the {header.width}x{header.height} image.")
    if dispose > ApngDispose.PREVIOUS:
        raise AssetFormatError(f"Frame {index} has dispose operation {dispose}; APNG defines 0 to 2.")
    if blend > ApngBlend.OVER:
        raise AssetFormatError(f"Frame {index} has blend operation {blend}; APNG defines 0 and 1.")
    return ApngFrameControl(x, y, width, height, delay_numerator, delay_denominator, ApngDispose(dispose), ApngBlend(blend))


class _Canvas:
    """The output buffer, transparent black until the first frame is drawn."""

    def __init__(self, width: int, height: int, bit_depth: int) -> None:
        self._image = PixelImage(width, height, PixelLayout.RGBA, bit_depth)
        self._bit_depth = bit_depth
        self._pixel_bytes = 4 * (bit_depth // 8)
        self._bytes = np.frombuffer(self._image.samples, dtype=np.uint8).reshape(height, width, self._pixel_bytes)

    def snapshot(self) -> PixelImage:
        return PixelImage(self._image.width, self._image.height, PixelLayout.RGBA, self._bit_depth, bytes(self._image.samples))

    def _region(self, region: ApngFrameControl) -> np.ndarray:
        return self._bytes[region.y:region.y + region.height, region.x:region.x + region.width]

    def copy_region(self, region: ApngFrameControl) -> np.ndarray:
        return self._region(region).copy()

    def restore(self, region: ApngFrameControl, copy: np.ndarray) -> None:
        self._region(region)[...] = copy

    def clear(self, region: ApngFrameControl) -> None:
        self._region(region)[...] = 0

    def _as_integers(self, values: np.ndarray) -> np.ndarray:
        if self._bit_depth == 8:
            return values.astype(np.int64)
        pairs = values.reshape(values.shape[0], values.shape[1], 4, 2).astype(np.int64)
        return pairs[..., 0] << 8 | pairs[..., 1]

    def _as_bytes(self, values: np.ndarray) -> np.ndarray:
        if self._bit_depth == 8:
            return values.astype(np.uint8)
        pairs = np.stack([values >> 8, values & 0xFF], axis=-1).astype(np.uint8)
        return pairs.reshape(values.shape[0], values.shape[1], 8)

    def draw(self, frame: PixelImage, region: ApngFrameControl) -> None:
        source_bytes = np.frombuffer(frame.samples, dtype=np.uint8).reshape(region.height, region.width, self._pixel_bytes)
        target = self._region(region)
        if region.blend == ApngBlend.SOURCE:
            target[...] = source_bytes
            return
        maximum = self._image.max_sample
        source = self._as_integers(source_bytes)
        current = self._as_integers(target)
        source_alpha = source[..., 3]
        target_weight = current[..., 3] * (maximum - source_alpha)
        alpha_scaled = source_alpha * maximum + target_weight
        safe_alpha = np.where(alpha_scaled == 0, 1, alpha_scaled)
        blended = np.empty_like(current)
        for channel in range(3):
            numerator = source[..., channel] * source_alpha * maximum + current[..., channel] * target_weight
            blended[..., channel] = (2 * numerator + safe_alpha) // (2 * safe_alpha)
        blended[..., 3] = (2 * alpha_scaled + maximum) // (2 * maximum)
        result = np.where((source_alpha == maximum)[..., None], source, np.where((source_alpha == 0)[..., None], current, blended))
        target[...] = self._as_bytes(result)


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
