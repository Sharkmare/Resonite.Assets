from __future__ import annotations

import enum
import struct
import zlib
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from .pixel_image import MAX_ARRAY_BYTES, PixelImage, PixelLayout, UnsupportedImageError


SIGNATURE = b"\x89PNG\r\n\x1a\n"
CHUNK_HEADER_BYTES = 8
CHUNK_CRC_BYTES = 4
MAX_CHUNK_LENGTH = 0x7FFF_FFFF
MAX_ICC_NAME_BYTES = 79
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
