from __future__ import annotations

import enum
import struct
from dataclasses import dataclass, replace
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from . import webp_tables as tables
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import PixelImage, PixelLayout

RIFF_HEADER_BYTES = 12
CHUNK_HEADER_BYTES = 8
EXTENDED_HEADER_BYTES = 10
ANIMATION_HEADER_BYTES = 6
FRAME_HEADER_BYTES = 16
RGBA_BYTES = 4
ALPHA_FLAG = 0x10
ANIMATION_FLAG = 0x02
MAX_CANVAS_PIXELS = 1 << 30
MASK_32 = 0xFFFF_FFFF

LOSSLESS_SIGNATURE = 0x2F
LOSSLESS_HEADER_BYTES = 5
MAX_PREFIX_BITS = 15
FAST_TABLE_BITS = 8
LITERAL_CODES = 256
LENGTH_CODES = 24
DISTANCE_CODES = 40
MAX_CACHE_BITS = 11
CODE_LENGTH_CODES = 19
MAX_DISTANCE_CODE = 120
CACHE_MULTIPLIER = 0x1E35A7BD
OPAQUE_BLACK = 0xFF000000
CODE_LENGTH_ORDER = (17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15)
TRANSFORM_PREDICTOR, TRANSFORM_CROSS_COLOUR, TRANSFORM_SUBTRACT_GREEN, TRANSFORM_COLOUR_INDEXING = 0, 1, 2, 3
TRANSFORM_NAMES = ("Predictor", "CrossColor", "SubtractGreen", "ColourIndexing")

DISTANCE_MAP = (
    0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3, 3, 1, -3, 1, 2, 3, -2, 3,
    3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0,
    1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1,
    2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
    4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4,
    -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
)

KEY_FRAME_HEADER_BYTES = 10
MACROBLOCK_SIZE = 16
SEGMENT_COUNT = 4
COEFFICIENT_BAND_COUNT = 8
CONTEXT_COUNT = 3
TOKEN_PROBABILITY_COUNT = 11
SUBBLOCK_MODE_COUNT = 10
SUBBLOCK_PROBABILITY_COUNT = 9
EXTRA_BIT_ROW_STRIDE = 12
OVERREAD_LIMIT = 4
PROBABILITY_HALF = 128
MAX_QUANTIZER_INDEX = 127
MAX_CHROMA_DC_QUANTIZER_INDEX = 117
Y2_AC_SCALE = 101581
Y2_AC_MINIMUM = 8
BLOCK_TYPE_LUMA_AFTER_Y2, BLOCK_TYPE_Y2, BLOCK_TYPE_CHROMA, BLOCK_TYPE_LUMA_WITH_DC = 0, 1, 2, 3
LUMA_DC_PREDICTION, LUMA_VERTICAL_PREDICTION, LUMA_HORIZONTAL_PREDICTION, LUMA_TRUE_MOTION_PREDICTION, LUMA_SUBBLOCK_PREDICTION = 0, 1, 2, 3, 4
WORK_BYTES_PER_ROW = 32
CHROMA_WORK_BYTES_PER_ROW = 16
BLUE_COEFFICIENT_OFFSET, RED_COEFFICIENT_OFFSET = 256, 320
ABOVE_EDGE_VALUE, LEFT_EDGE_VALUE = 127, 129
DC_TRANSFORM_ROUND = 4
TRANSFORM_SCALE_ONE, TRANSFORM_SCALE_TWO = 20091, 35468
COLOUR_FIX_BITS = 6
COLOUR_RANGE = 256 << COLOUR_FIX_BITS
INT32_MIN, INT32_MAX = -(1 << 31), (1 << 31) - 1


class WebPCompression(enum.Enum):
    LOSSY = "lossy"
    LOSSLESS = "lossless"


@dataclass(frozen=True)
class WebPFrameControl:
    """One ANMF as stored: the frame rectangle on the canvas and how it is blended and disposed."""

    x: int
    y: int
    width: int
    height: int
    duration_milliseconds: int
    blend: bool
    dispose_to_background: bool
    compression: WebPCompression
    has_alpha_chunk: bool


@dataclass(frozen=True)
class WebPInfo:
    """Metadata chunks as stored, and the background colour in the BGRA order ANIM writes."""

    canvas_width: int
    canvas_height: int
    alpha_flag: bool
    is_animated: bool
    background_bgra: int | None
    icc_profile: bytes | None
    exif: bytes | None
    xmp: bytes | None


@dataclass
class WebPImage:
    """Exactly one of the still pixels and the animation is set."""

    still: PixelImage | None
    animation: AnimatedImage | None
    info: WebPInfo
    controls: list[WebPFrameControl]
    still_compression: WebPCompression | None


@dataclass(frozen=True)
class _Chunk:
    tag: str
    start: int
    length: int


def is_webp(data: bytes) -> bool:
    return len(data) >= RIFF_HEADER_BYTES and bytes(data[:4]) == b"RIFF" and bytes(data[8:12]) == b"WEBP"


def read_file(path: str | Path) -> WebPImage:
    return read(Path(path).read_bytes())


def read(file: bytes) -> WebPImage:
    file = bytes(file)
    if not is_webp(file):
        raise AssetFormatError("The file does not start with RIFF and WEBP.")
    riff_size, = struct.unpack_from("<I", file, 4)
    end = min(len(file), riff_size + 8)
    chunks = _read_chunks(file, RIFF_HEADER_BYTES, end)
    if not chunks:
        raise AssetFormatError("The WebP file holds no chunk.")

    extended = next((chunk for chunk in chunks if chunk.tag == "VP8X"), None)
    if extended is None:
        return _read_simple(file, chunks)
    if extended.length < EXTENDED_HEADER_BYTES:
        raise AssetFormatError(f"The VP8X chunk holds {extended.length} bytes, not {EXTENDED_HEADER_BYTES}.")
    header = file[extended.start:extended.start + EXTENDED_HEADER_BYTES]
    flags = header[0]
    canvas_width, canvas_height = _read_uint24(header[4:]) + 1, _read_uint24(header[7:]) + 1
    if canvas_width * canvas_height >= MAX_CANVAS_PIXELS:
        raise AssetFormatError(f"The canvas is {canvas_width}x{canvas_height}, which is too large.")

    def payload(tag: str) -> bytes | None:
        found = next((chunk for chunk in chunks if chunk.tag == tag), None)
        return None if found is None else file[found.start:found.start + found.length]

    animated = (flags & ANIMATION_FLAG) != 0
    info = WebPInfo(canvas_width, canvas_height, (flags & ALPHA_FLAG) != 0, animated, None, payload("ICCP"), payload("EXIF"), payload("XMP "))
    return _read_animation(file, chunks, info) if animated else _read_still_extended(file, chunks, info)


def _ascii(raw: bytes) -> str:
    return "".join(chr(value) if value < 128 else "?" for value in raw)


def _read_chunks(file: bytes, start: int, end: int) -> list[_Chunk]:
    chunks = []
    position = start
    while position + CHUNK_HEADER_BYTES <= end:
        tag = _ascii(file[position:position + 4])
        length, = struct.unpack_from("<I", file, position + 4)
        body_start = position + CHUNK_HEADER_BYTES
        if body_start + length > end:
            raise AssetFormatError(f"The {tag} chunk at byte {position} holds {length} bytes but the file ends at {end}.")
        chunks.append(_Chunk(tag, body_start, length))
        position = body_start + length + (length & 1)
    return chunks


def _read_uint24(raw: bytes) -> int:
    return raw[0] | raw[1] << 8 | raw[2] << 16


def _find_image_chunk(chunks: list[_Chunk]) -> _Chunk | None:
    return next((chunk for chunk in chunks if chunk.tag in ("VP8 ", "VP8L")), None)


def _read_simple(file: bytes, chunks: list[_Chunk]) -> WebPImage:
    image = _find_image_chunk(chunks)
    if image is None:
        raise AssetFormatError("The WebP file holds no VP8 or VP8L chunk.")
    pixels, compression = _decode_bitstream(file, image, None)
    info = WebPInfo(pixels.width, pixels.height, pixels.has_alpha, False, None, None, None, None)
    return WebPImage(pixels, None, info, [], compression)


def _read_still_extended(file: bytes, chunks: list[_Chunk], info: WebPInfo) -> WebPImage:
    image = _find_image_chunk(chunks)
    if image is None:
        raise AssetFormatError("The WebP file holds no VP8 or VP8L chunk.")
    alpha = next((chunk for chunk in chunks if chunk.tag == "ALPH"), None)
    pixels, compression = _decode_bitstream(file, image, alpha)
    if pixels.width != info.canvas_width or pixels.height != info.canvas_height:
        raise AssetFormatError(f"The image is {pixels.width}x{pixels.height} but the VP8X canvas is {info.canvas_width}x{info.canvas_height}.")
    return WebPImage(pixels, None, info, [], compression)


def _read_animation(file: bytes, chunks: list[_Chunk], info: WebPInfo) -> WebPImage:
    animation = next((chunk for chunk in chunks if chunk.tag == "ANIM"), None)
    if animation is None:
        raise AssetFormatError("An animated WebP has no ANIM chunk.")
    if animation.length < ANIMATION_HEADER_BYTES:
        raise AssetFormatError(f"The ANIM chunk holds {animation.length} bytes, not {ANIMATION_HEADER_BYTES}.")
    background, loop_count = struct.unpack_from("<IH", file, animation.start)
    info = replace(info, background_bgra=background)

    width, height = info.canvas_width, info.canvas_height
    canvas = np.zeros((height, width, RGBA_BYTES), dtype=np.uint8)
    frames: list[AnimationFrame] = []
    controls: list[WebPFrameControl] = []
    previous = None
    previous_was_key_frame = False
    for frame_chunk in (chunk for chunk in chunks if chunk.tag == "ANMF"):
        index = len(frames)
        if frame_chunk.length < FRAME_HEADER_BYTES:
            raise AssetFormatError(f"Frame {index} holds {frame_chunk.length} bytes, not even its {FRAME_HEADER_BYTES} byte header.")
        header = file[frame_chunk.start:frame_chunk.start + FRAME_HEADER_BYTES]
        x, y = _read_uint24(header) * 2, _read_uint24(header[3:]) * 2
        frame_width, frame_height = _read_uint24(header[6:]) + 1, _read_uint24(header[9:]) + 1
        duration = _read_uint24(header[12:])
        flags = header[15]
        if x + frame_width > width or y + frame_height > height:
            raise AssetFormatError(f"Frame {index} is {frame_width}x{frame_height} at ({x}, {y}), outside the {width}x{height} canvas.")
        frame_data = _read_chunks(file, frame_chunk.start + FRAME_HEADER_BYTES, frame_chunk.start + frame_chunk.length)
        image = _find_image_chunk(frame_data)
        if image is None:
            raise AssetFormatError(f"Frame {index} holds no VP8 or VP8L chunk.")
        alpha = next((chunk for chunk in frame_data if chunk.tag == "ALPH"), None)
        pixels, compression = _decode_bitstream(file, image, alpha)
        if pixels.width != frame_width or pixels.height != frame_height:
            raise AssetFormatError(f"Frame {index} says {frame_width}x{frame_height} but its image is {pixels.width}x{pixels.height}.")
        control = WebPFrameControl(x, y, frame_width, frame_height, duration, (flags & 2) == 0, (flags & 1) != 0, compression, alpha is not None)

        key_frame = _is_key_frame(control, pixels.has_alpha, previous, previous_was_key_frame, width, height)
        cleared = previous if previous is not None and previous.dispose_to_background else None
        if cleared is not None:
            canvas[cleared.y:cleared.y + cleared.height, cleared.x:cleared.x + cleared.width] = 0
        _composite(canvas, pixels, control, control.blend and not key_frame, cleared)
        frames.append(AnimationFrame(PixelImage(width, height, PixelLayout.RGBA, 8, canvas.tobytes()), FrameDelay.from_milliseconds(duration)))
        controls.append(control)
        previous = control
        previous_was_key_frame = key_frame
    if not frames:
        raise AssetFormatError("An animated WebP holds no frame.")
    return WebPImage(None, AnimatedImage(frames, loop_count, ImageFileFormat.WEBP), info, controls, None)


def _is_key_frame(control: WebPFrameControl, has_alpha: bool, previous: WebPFrameControl | None, previous_was_key_frame: bool,
                  canvas_width: int, canvas_height: int) -> bool:
    """libwebp's rule for a frame it decodes onto an already cleared canvas without blending."""
    if previous is None:
        return True
    if (not has_alpha or not control.blend) and _is_full_frame(control, canvas_width, canvas_height):
        return True
    return previous.dispose_to_background and (_is_full_frame(previous, canvas_width, canvas_height) or previous_was_key_frame)


def _is_full_frame(control: WebPFrameControl, canvas_width: int, canvas_height: int) -> bool:
    return control.width == canvas_width and control.height == canvas_height


def _composite(canvas: np.ndarray, frame: PixelImage, control: WebPFrameControl, blend: bool, cleared: WebPFrameControl | None) -> None:
    """The blend is libwebp's integer one on straight alpha, copying instead where libwebp does."""
    source = np.frombuffer(frame.to_rgba().samples, dtype=np.uint8).reshape(control.height, control.width, RGBA_BYTES)
    target = canvas[control.y:control.y + control.height, control.x:control.x + control.width]
    if not blend:
        target[...] = source
        return
    wide_source = source.astype(np.int64)
    wide_target = target.astype(np.int64)
    source_alpha = wide_source[..., 3]
    destination_factor = wide_target[..., 3] * (256 - source_alpha) >> 8
    blended_alpha = source_alpha + destination_factor
    scale = (1 << 24) // np.maximum(blended_alpha, 1)
    blended = np.empty_like(wide_source)
    for channel in range(3):
        mixed = wide_source[..., channel] * source_alpha + wide_target[..., channel] * destination_factor
        blended[..., channel] = (mixed * scale) >> 24
    blended[..., 3] = blended_alpha
    opaque = (source_alpha == 255)[..., None]
    transparent = (source_alpha == 0)[..., None]
    result = np.where(opaque, wide_source, np.where(transparent, wide_target, blended))
    if cleared is not None:
        inside = np.zeros((control.height, control.width), dtype=bool)
        top, left = max(cleared.y - control.y, 0), max(cleared.x - control.x, 0)
        inside[top:max(cleared.y + cleared.height - control.y, 0), left:max(cleared.x + cleared.width - control.x, 0)] = True
        result = np.where(inside[..., None], wide_source, result)
    target[...] = result.astype(np.uint8)


def _decode_bitstream(file: bytes, image: _Chunk, alpha: _Chunk | None) -> tuple[PixelImage, WebPCompression]:
    """Decodes one VP8 or VP8L chunk, with the ALPH chunk that goes with a lossy one."""
    if image.tag == "VP8L":
        argb, width, height, alpha_hint = _decode_lossless(file, image.start, image.length)
        return _argb_to_pixels(argb, width, height, alpha_hint), WebPCompression.LOSSLESS
    return _decode_lossy(file, image.start, image.length, alpha), WebPCompression.LOSSY


def _argb_to_pixels(argb: list[int], width: int, height: int, alpha_hint: bool) -> PixelImage:
    values = np.array(argb, dtype=np.uint32)
    keep_alpha = alpha_hint or bool(((values >> 24) != 0xFF).any())
    channels = [(values >> 16) & 0xFF, (values >> 8) & 0xFF, values & 0xFF]
    if keep_alpha:
        channels.append(values >> 24)
    samples = np.stack(channels, axis=-1).astype(np.uint8)
    return PixelImage(width, height, PixelLayout.RGBA if keep_alpha else PixelLayout.RGB, 8, samples.tobytes())


def _unfilter_alpha(plane: bytearray, width: int, height: int, method: int) -> None:
    """Applies the ALPH filter, a prediction from the pixels already restored."""
    if method == 0:
        return
    for y in range(height):
        for x in range(width):
            index = y * width + x
            if y == 0:
                predicted = 0 if x == 0 else plane[index - 1]
            elif x == 0:
                predicted = plane[index - width]
            else:
                left, top = plane[index - 1], plane[index - width]
                if method == 1:
                    predicted = left
                elif method == 2:
                    predicted = top
                else:
                    predicted = min(max(left + top - plane[index - width - 1], 0), 255)
            plane[index] = (plane[index] + predicted) & 0xFF


def _decode_alpha_plane(file: bytes, alpha: _Chunk, width: int, height: int) -> bytearray:
    """Reads an ALPH chunk into one alpha byte per pixel."""
    if alpha.length < 1:
        raise AssetFormatError("The ALPH chunk is empty.")
    header = file[alpha.start]
    compression, method = header & 3, header >> 2 & 3
    size = width * height
    if compression == 0:
        if alpha.length - 1 < size:
            raise AssetFormatError(f"The ALPH chunk holds {alpha.length - 1} alpha bytes for {size} pixels.")
        plane = bytearray(file[alpha.start + 1:alpha.start + 1 + size])
    elif compression == 1:
        argb = _decode_lossless_image(_LosslessBits(file, alpha.start + 1, alpha.start + alpha.length), width, height)
        plane = bytearray((value >> 8) & 0xFF for value in argb[:size])
    else:
        raise AssetFormatError(f"The ALPH chunk uses compression method {compression}.")
    _unfilter_alpha(plane, width, height, method)
    return plane


def _divide_up(value: int, divisor: int) -> int:
    return (value + divisor - 1) // divisor


class _LosslessBits:
    def __init__(self, data: bytes, start: int, end: int) -> None:
        self._data = data
        self._end = end
        self._total_bits = (end - start) * 8
        self._buffer = 0
        self._buffered_bits = 0
        self._position = start
        self._consumed_bits = 0

    @property
    def overran(self) -> bool:
        return self._consumed_bits > self._total_bits

    def peek(self, count: int) -> int:
        while self._buffered_bits < count:
            if self._position < self._end:
                self._buffer |= self._data[self._position] << self._buffered_bits
            self._position += 1
            self._buffered_bits += 8
        return self._buffer & ((1 << count) - 1)

    def skip(self, count: int) -> None:
        self._buffer >>= count
        self._buffered_bits -= count
        self._consumed_bits += count

    def read(self, count: int) -> int:
        if count == 0:
            return 0
        value = self.peek(count)
        self.skip(count)
        if self.overran:
            raise AssetFormatError("The lossless WebP data ends early.")
        return value


def _reverse_bits(value: int, count: int) -> int:
    reversed_value = 0
    for bit in range(count):
        reversed_value |= (value >> bit & 1) << (count - 1 - bit)
    return reversed_value


class _PrefixCode:
    def __init__(self) -> None:
        self.single_symbol = -1
        self.counts = [0] * (MAX_PREFIX_BITS + 1)
        self.symbols: list[int] = []
        self.fast = [0] * (1 << FAST_TABLE_BITS)

    @staticmethod
    def from_lengths(lengths: list[int]) -> _PrefixCode:
        code = _PrefixCode()
        used = last = 0
        for symbol, length in enumerate(lengths):
            if length == 0:
                continue
            code.counts[length] += 1
            used += 1
            last = symbol
        if used == 0:
            raise AssetFormatError("A lossless WebP prefix code has no symbols.")
        if used == 1:
            code.single_symbol = last
            return code
        kraft = sum(code.counts[length] << (MAX_PREFIX_BITS - length) for length in range(1, MAX_PREFIX_BITS + 1))
        if kraft != 1 << MAX_PREFIX_BITS:
            raise AssetFormatError("A lossless WebP prefix code is not complete.")
        offsets = [0] * (MAX_PREFIX_BITS + 2)
        for length in range(1, MAX_PREFIX_BITS + 1):
            offsets[length + 1] = offsets[length] + code.counts[length]
        code.symbols = [0] * used
        following = list(offsets)
        for symbol, length in enumerate(lengths):
            if length != 0:
                code.symbols[following[length]] = symbol
                following[length] += 1
        canonical = index = 0
        for length in range(1, FAST_TABLE_BITS + 1):
            for slot in range(code.counts[length]):
                reversed_code = _reverse_bits(canonical + slot, length)
                for fill in range(reversed_code, 1 << FAST_TABLE_BITS, 1 << length):
                    code.fast[fill] = code.symbols[index + slot] << 4 | length
            index += code.counts[length]
            canonical = (canonical + code.counts[length]) << 1
        return code

    def decode(self, bits: _LosslessBits) -> int:
        if self.single_symbol >= 0:
            return self.single_symbol
        peeked = bits.peek(MAX_PREFIX_BITS)
        entry = self.fast[peeked & ((1 << FAST_TABLE_BITS) - 1)]
        if entry != 0:
            bits.skip(entry & 15)
            return entry >> 4
        code = first = index = 0
        for length in range(1, MAX_PREFIX_BITS + 1):
            code |= (peeked >> (length - 1)) & 1
            count = self.counts[length]
            if code - count < first:
                bits.skip(length)
                return self.symbols[index + code - first]
            index += count
            first = (first + count) << 1
            code <<= 1
        raise AssetFormatError("A lossless WebP prefix code matched no symbol.")


@dataclass
class _PrefixGroup:
    green: _PrefixCode
    red: _PrefixCode
    blue: _PrefixCode
    alpha: _PrefixCode
    distance: _PrefixCode


@dataclass
class _Transform:
    kind: int
    bits: int
    width: int
    height: int
    data: list[int]


def _decode_lossless(file: bytes, start: int, length: int) -> tuple[list[int], int, int, bool]:
    """Decodes a VP8L bitstream to ARGB, from its 5 byte header on."""
    if length < LOSSLESS_HEADER_BYTES or file[start] != LOSSLESS_SIGNATURE:
        raise AssetFormatError("The VP8L chunk does not start with its 0x2F signature.")
    bits = _LosslessBits(file, start + 1, start + length)
    width, height = bits.read(14) + 1, bits.read(14) + 1
    alpha_hint = bits.read(1) != 0
    version = bits.read(3)
    if version != 0:
        raise AssetFormatError(f"The VP8L version is {version}, not 0.")
    return _decode_lossless_image(bits, width, height), width, height, alpha_hint


def _decode_lossless_image(bits: _LosslessBits, width: int, height: int) -> list[int]:
    """Decodes a headerless image stream, as an ALPH chunk holds, with transforms and prefix groups."""
    transforms: list[_Transform] = []
    seen: set[int] = set()
    coded_width = width
    while bits.read(1) != 0:
        kind = bits.read(2)
        if kind in seen:
            raise AssetFormatError(f"The lossless WebP uses the {TRANSFORM_NAMES[kind]} transform twice.")
        seen.add(kind)
        if kind in (TRANSFORM_PREDICTOR, TRANSFORM_CROSS_COLOUR):
            tile_bits = bits.read(3) + 2
            tiles_wide, tiles_high = _divide_up(coded_width, 1 << tile_bits), _divide_up(height, 1 << tile_bits)
            transforms.append(_Transform(kind, tile_bits, coded_width, height, _decode_entropy_coded(bits, tiles_wide, tiles_high, False)))
        elif kind == TRANSFORM_SUBTRACT_GREEN:
            transforms.append(_Transform(kind, 0, coded_width, height, []))
        else:
            table_size = bits.read(8) + 1
            table = _decode_entropy_coded(bits, table_size, 1, False)
            for index in range(1, len(table)):
                table[index] = _add_pixels(table[index], table[index - 1])
            pack_bits = 3 if table_size <= 2 else 2 if table_size <= 4 else 1 if table_size <= 16 else 0
            transforms.append(_Transform(kind, pack_bits, coded_width, height, table))
            coded_width = _divide_up(coded_width, 1 << pack_bits)
    pixels = _decode_entropy_coded(bits, coded_width, height, True)
    for transform in reversed(transforms):
        pixels = _apply_inverse(transform, pixels)
    return pixels


def _decode_entropy_coded(bits: _LosslessBits, width: int, height: int, top_level: bool) -> list[int]:
    cache_bits = 0
    if bits.read(1) != 0:
        cache_bits = bits.read(4)
        if cache_bits < 1 or cache_bits > MAX_CACHE_BITS:
            raise AssetFormatError(f"The lossless WebP colour cache has {cache_bits} bits, not 1 to {MAX_CACHE_BITS}.")
    prefix_bits = 0
    group_count = 1
    entropy_image = None
    if top_level and bits.read(1) != 0:
        prefix_bits = bits.read(3) + 2
        entropy_image = _decode_entropy_coded(bits, _divide_up(width, 1 << prefix_bits), _divide_up(height, 1 << prefix_bits), False)
        for entry in entropy_image:
            group_count = max(group_count, ((entry >> 8) & 0xFFFF) + 1)
    cache_size = 0 if cache_bits == 0 else 1 << cache_bits
    groups = []
    for _ in range(group_count):
        green = _read_prefix_code(bits, LITERAL_CODES + LENGTH_CODES + cache_size)
        red = _read_prefix_code(bits, LITERAL_CODES)
        blue = _read_prefix_code(bits, LITERAL_CODES)
        alpha = _read_prefix_code(bits, LITERAL_CODES)
        distance = _read_prefix_code(bits, DISTANCE_CODES)
        groups.append(_PrefixGroup(green, red, blue, alpha, distance))
    return _decode_pixels(bits, width, height, groups, entropy_image, prefix_bits, cache_bits)


def _read_prefix_code(bits: _LosslessBits, alphabet_size: int) -> _PrefixCode:
    lengths = [0] * alphabet_size
    if bits.read(1) != 0:
        symbol_count = bits.read(1) + 1
        first_is_eight_bits = bits.read(1) != 0
        first = bits.read(8 if first_is_eight_bits else 1)
        if first >= alphabet_size:
            raise AssetFormatError("A simple lossless WebP prefix code names a symbol past its alphabet.")
        lengths[first] = 1
        if symbol_count == 2:
            second = bits.read(8)
            if second >= alphabet_size:
                raise AssetFormatError("A simple lossless WebP prefix code names a symbol past its alphabet.")
            lengths[second] = 1
        return _PrefixCode.from_lengths(lengths)
    length_code_lengths = [0] * CODE_LENGTH_CODES
    length_code_count = bits.read(4) + 4
    if length_code_count > CODE_LENGTH_CODES:
        raise AssetFormatError("A lossless WebP prefix code gives too many code length codes.")
    for index in range(length_code_count):
        length_code_lengths[CODE_LENGTH_ORDER[index]] = bits.read(3)
    length_code = _PrefixCode.from_lengths(length_code_lengths)
    max_tokens = alphabet_size
    if bits.read(1) != 0:
        length_bits = 2 + 2 * bits.read(3)
        max_tokens = 2 + bits.read(length_bits)
        if max_tokens > alphabet_size:
            raise AssetFormatError("A lossless WebP prefix code reads more symbols than its alphabet holds.")
    symbol = 0
    previous = 8
    while symbol < alphabet_size and max_tokens > 0:
        max_tokens -= 1
        token = length_code.decode(bits)
        if token < 16:
            lengths[symbol] = token
            symbol += 1
            if token != 0:
                previous = token
            continue
        value = 0
        if token == 16:
            repeat = 3 + bits.read(2)
            value = previous
        elif token == 17:
            repeat = 3 + bits.read(3)
        else:
            repeat = 11 + bits.read(7)
        if symbol + repeat > alphabet_size:
            raise AssetFormatError("A lossless WebP prefix code repeats past its alphabet.")
        for _ in range(repeat):
            lengths[symbol] = value
            symbol += 1
    return _PrefixCode.from_lengths(lengths)


def _decode_pixels(
        bits: _LosslessBits, width: int, height: int, groups: list[_PrefixGroup], entropy_image: list[int] | None,
        prefix_bits: int, cache_bits: int) -> list[int]:
    total = width * height
    pixels = [0] * total
    cache = None if cache_bits == 0 else [0] * (1 << cache_bits)
    cache_shift = 32 - cache_bits
    tiles_wide = 0 if entropy_image is None else _divide_up(width, 1 << prefix_bits)
    tile_mask = (1 << prefix_bits) - 1
    position = x = y = 0
    group = groups[0]
    while position < total:
        if entropy_image is not None and (x & tile_mask) == 0:
            group = groups[(entropy_image[(y >> prefix_bits) * tiles_wide + (x >> prefix_bits)] >> 8) & 0xFFFF]
        symbol = group.green.decode(bits)
        if symbol < LITERAL_CODES:
            red = group.red.decode(bits)
            blue = group.blue.decode(bits)
            alpha = group.alpha.decode(bits)
            argb = alpha << 24 | red << 16 | symbol << 8 | blue
            pixels[position] = argb
            position += 1
            if cache is not None:
                cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += 1
            if x == width:
                x = 0
                y += 1
        elif symbol < LITERAL_CODES + LENGTH_CODES:
            length = _read_prefix_value(bits, symbol - LITERAL_CODES)
            distance_symbol = group.distance.decode(bits)
            distance_code = _read_prefix_value(bits, distance_symbol)
            distance = _distance_from_code(distance_code, width)
            if distance > position or position + length > total:
                raise AssetFormatError(
                    f"A lossless WebP back reference of {length} pixels at distance {distance} leaves the image at pixel {position}.")
            for _ in range(length):
                argb = pixels[position - distance]
                pixels[position] = argb
                position += 1
                if cache is not None:
                    cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += length
            while x >= width:
                x -= width
                y += 1
            if position < total and entropy_image is not None:
                group = groups[(entropy_image[(y >> prefix_bits) * tiles_wide + (x >> prefix_bits)] >> 8) & 0xFFFF]
        else:
            cache_index = symbol - LITERAL_CODES - LENGTH_CODES
            if cache is None or cache_index >= len(cache):
                raise AssetFormatError(f"A lossless WebP colour cache index {cache_index} has no cache behind it.")
            argb = cache[cache_index]
            pixels[position] = argb
            position += 1
            cache[(argb * CACHE_MULTIPLIER & MASK_32) >> cache_shift] = argb
            x += 1
            if x == width:
                x = 0
                y += 1
    if bits.overran:
        raise AssetFormatError("The lossless WebP data ends early.")
    return pixels


def _read_prefix_value(bits: _LosslessBits, prefix: int) -> int:
    if prefix < 4:
        return prefix + 1
    extra_bits = (prefix - 2) >> 1
    offset = (2 + (prefix & 1)) << extra_bits
    return offset + bits.read(extra_bits) + 1


def _distance_from_code(code: int, width: int) -> int:
    if code > MAX_DISTANCE_CODE:
        return code - MAX_DISTANCE_CODE
    distance = DISTANCE_MAP[(code - 1) * 2] + DISTANCE_MAP[(code - 1) * 2 + 1] * width
    return max(distance, 1)


def _add_pixels(left: int, right: int) -> int:
    alpha_green = (left & 0xFF00FF00) + (right & 0xFF00FF00)
    red_blue = (left & 0x00FF00FF) + (right & 0x00FF00FF)
    return alpha_green & 0xFF00FF00 | red_blue & 0x00FF00FF


def _apply_inverse(transform: _Transform, pixels: list[int]) -> list[int]:
    if transform.kind == TRANSFORM_SUBTRACT_GREEN:
        for index, pixel in enumerate(pixels):
            green = (pixel >> 8) & 0xFF
            pixels[index] = (pixel & 0xFF00FF00 | (((pixel >> 16 & 0xFF) + green) << 16) & 0xFF0000 | ((pixel & 0xFF) + green) & 0xFF)
        return pixels
    if transform.kind == TRANSFORM_CROSS_COLOUR:
        _inverse_cross_colour(transform, pixels)
        return pixels
    if transform.kind == TRANSFORM_PREDICTOR:
        _inverse_predictor(transform, pixels)
        return pixels
    return _inverse_colour_indexing(transform, pixels)


def _signed_byte(value: int) -> int:
    return value - 256 if value >= 128 else value


def _inverse_cross_colour(transform: _Transform, pixels: list[int]) -> None:
    tiles_wide = _divide_up(transform.width, 1 << transform.bits)
    for y in range(transform.height):
        for x in range(transform.width):
            element = transform.data[(y >> transform.bits) * tiles_wide + (x >> transform.bits)]
            green_to_red = _signed_byte(element & 0xFF)
            green_to_blue = _signed_byte((element >> 8) & 0xFF)
            red_to_blue = _signed_byte((element >> 16) & 0xFF)
            pixel = pixels[y * transform.width + x]
            green = _signed_byte((pixel >> 8) & 0xFF)
            red = ((pixel >> 16 & 0xFF) + (green_to_red * green >> 5)) & 0xFF
            blue = ((pixel & 0xFF) + (green_to_blue * green >> 5) + (red_to_blue * _signed_byte(red) >> 5)) & 0xFF
            pixels[y * transform.width + x] = pixel & 0xFF00FF00 | red << 16 | blue


def _inverse_colour_indexing(transform: _Transform, packed: list[int]) -> list[int]:
    width, height, pack_bits = transform.width, transform.height, transform.bits
    output = [0] * (width * height)
    packed_width = _divide_up(width, 1 << pack_bits)
    bits_per_pixel = 8 >> pack_bits
    mask = (1 << bits_per_pixel) - 1
    table_size = len(transform.data)
    for y in range(height):
        for x in range(width):
            green = (packed[y * packed_width + (x >> pack_bits)] >> 8) & 0xFF
            index = (green >> (bits_per_pixel * (x & ((1 << pack_bits) - 1)))) & mask
            output[y * width + x] = transform.data[index] if index < table_size else 0
    return output


def _inverse_predictor(transform: _Transform, pixels: list[int]) -> None:
    width, height, bits = transform.width, transform.height, transform.bits
    tiles_wide = _divide_up(width, 1 << bits)
    pixels[0] = _add_pixels(pixels[0], OPAQUE_BLACK)
    for x in range(1, width):
        pixels[x] = _add_pixels(pixels[x], pixels[x - 1])
    for y in range(1, height):
        row = y * width
        pixels[row] = _add_pixels(pixels[row], pixels[row - width])
        for x in range(1, width):
            mode = (transform.data[(y >> bits) * tiles_wide + (x >> bits)] >> 8) & 0xF
            left, top = pixels[row + x - 1], pixels[row + x - width]
            top_right, top_left = pixels[row + x - width + 1], pixels[row + x - width - 1]
            pixels[row + x] = _add_pixels(pixels[row + x], _predict(mode, left, top, top_right, top_left))


def _predict(mode: int, left: int, top: int, top_right: int, top_left: int) -> int:
    if mode == 1:
        return left
    if mode == 2:
        return top
    if mode == 3:
        return top_right
    if mode == 4:
        return top_left
    if mode == 5:
        return _average(_average(left, top_right), top)
    if mode == 6:
        return _average(left, top_left)
    if mode == 7:
        return _average(left, top)
    if mode == 8:
        return _average(top_left, top)
    if mode == 9:
        return _average(top, top_right)
    if mode == 10:
        return _average(_average(left, top_left), _average(top, top_right))
    if mode == 11:
        return _select(left, top, top_left)
    if mode == 12:
        return _clamp_add_subtract_full(left, top, top_left)
    if mode == 13:
        return _clamp_add_subtract_half(_average(left, top), top_left)
    return OPAQUE_BLACK


def _average(first: int, second: int) -> int:
    return ((first & 0xFEFEFEFE) >> 1) + ((second & 0xFEFEFEFE) >> 1) + (first & second & 0x01010101)


def _select(left: int, top: int, top_left: int) -> int:
    left_distance = top_distance = 0
    for shift in (0, 8, 16, 24):
        left_value, top_value, top_left_value = (left >> shift) & 0xFF, (top >> shift) & 0xFF, (top_left >> shift) & 0xFF
        left_distance += abs(top_value - top_left_value)
        top_distance += abs(left_value - top_left_value)
    return left if left_distance < top_distance else top


def _clamp_add_subtract_full(first: int, second: int, third: int) -> int:
    result = 0
    for shift in (0, 8, 16, 24):
        value = ((first >> shift) & 0xFF) + ((second >> shift) & 0xFF) - ((third >> shift) & 0xFF)
        result |= min(max(value, 0), 255) << shift
    return result


def _clamp_add_subtract_half(first_pixel: int, second_pixel: int) -> int:
    result = 0
    for shift in (0, 8, 16, 24):
        first, second = (first_pixel >> shift) & 0xFF, (second_pixel >> shift) & 0xFF
        difference = first - second
        half = -((-difference) // 2) if difference < 0 else difference // 2
        result |= min(max(first + half, 0), 255) << shift
    return result


class _BoolDecoder:
    def __init__(self, data: bytes, start: int, end: int) -> None:
        self._data = data
        self._end = end
        self._position = start
        self._range = 255
        self._bit_count = 0
        self._value = self._next_byte() << 8
        self._value |= self._next_byte()

    def _next_byte(self) -> int:
        if self._position < self._end:
            value = self._data[self._position]
            self._position += 1
            return value
        self._position += 1
        if self._position > self._end + OVERREAD_LIMIT:
            raise AssetFormatError("A lossy WebP partition ends early.")
        return 0

    def read_bool(self, probability: int) -> int:
        split = 1 + (((self._range - 1) * probability) >> 8)
        split_value = split << 8
        if self._value >= split_value:
            bit = 1
            self._range -= split
            self._value -= split_value
        else:
            bit = 0
            self._range = split
        while self._range < 128:
            self._value <<= 1
            self._range <<= 1
            self._bit_count += 1
            if self._bit_count == 8:
                self._bit_count = 0
                self._value |= self._next_byte()
        return bit

    def read_flag(self) -> bool:
        return self.read_bool(PROBABILITY_HALF) == 1

    def read_literal(self, bits: int) -> int:
        result = 0
        for _ in range(bits):
            result = result << 1 | self.read_bool(PROBABILITY_HALF)
        return result

    def read_signed(self, bits: int) -> int:
        magnitude = self.read_literal(bits)
        return -magnitude if self.read_flag() else magnitude

    def read_optional_signed(self, bits: int) -> int:
        return self.read_signed(bits) if self.read_flag() else 0

    def read_tree(self, tree: tuple[int, ...], probabilities, probability_start: int, node: int = 0) -> int:
        while True:
            node = tree[node + self.read_bool(probabilities[probability_start + (node >> 1)])]
            if node <= 0:
                return -node


@dataclass
class _SegmentQuantizers:
    luma_dc: list[int]
    luma_ac: list[int]
    y2_dc: list[int]
    y2_ac: list[int]
    chroma_dc: list[int]
    chroma_ac: list[int]


class _LossyHeader:
    def __init__(self) -> None:
        self.segmentation_enabled = self.update_segment_map = self.absolute_segment_values = False
        self.simple_filter = self.filter_adjustments = self.use_skip_probability = False
        self.segment_quantizer = [0] * SEGMENT_COUNT
        self.segment_filter_level = [0] * SEGMENT_COUNT
        self.segment_probabilities = [255, 255, 255]
        self.reference_filter_delta = [0] * 4
        self.mode_filter_delta = [0] * 4
        self.filter_level = self.sharpness = self.partition_count = self.skip_probability = 0
        self.base_quantizer = self.luma_dc_delta = self.y2_dc_delta = self.y2_ac_delta = 0
        self.chroma_dc_delta = self.chroma_ac_delta = 0
        self.coefficient_probabilities: list[int] = []


class _LossyFrame:
    def __init__(self, width: int, height: int, macroblocks_wide: int, macroblocks_high: int) -> None:
        self.width = width
        self.height = height
        self.macroblocks_wide = macroblocks_wide
        self.macroblocks_high = macroblocks_high
        self.luma_stride = macroblocks_wide * MACROBLOCK_SIZE
        self.chroma_stride = macroblocks_wide * 8
        self.luma = bytearray(macroblocks_wide * MACROBLOCK_SIZE * macroblocks_high * MACROBLOCK_SIZE)
        self.chroma_blue = bytearray(macroblocks_wide * 8 * macroblocks_high * 8)
        self.chroma_red = bytearray(macroblocks_wide * 8 * macroblocks_high * 8)
        self.filters: list[tuple[int, int, int, bool]] = [(0, 0, 0, False)] * (macroblocks_wide * macroblocks_high)


def _decode_lossy(file: bytes, start: int, length: int, alpha: _Chunk | None) -> PixelImage:
    if length < KEY_FRAME_HEADER_BYTES:
        raise AssetFormatError(f"The VP8 chunk holds {length} bytes, not even its {KEY_FRAME_HEADER_BYTES} byte header.")
    tag = file[start] | file[start + 1] << 8 | file[start + 2] << 16
    if (tag & 1) != 0:
        raise AssetFormatError("The VP8 frame is not a key frame.")
    version = tag >> 1 & 7
    if version > 3:
        raise AssetFormatError(f"The VP8 profile is {version}, not 0 to 3.")
    first_partition_size = tag >> 5
    if file[start + 3] != 0x9D or file[start + 4] != 0x01 or file[start + 5] != 0x2A:
        raise AssetFormatError("The VP8 frame lacks its 9D 01 2A start code.")
    width = struct.unpack_from("<H", file, start + 6)[0] & 0x3FFF
    height = struct.unpack_from("<H", file, start + 8)[0] & 0x3FFF
    if width == 0 or height == 0:
        raise AssetFormatError(f"The VP8 frame is {width}x{height}.")
    first_partition_start, end = start + KEY_FRAME_HEADER_BYTES, start + length
    if first_partition_start + first_partition_size > end:
        raise AssetFormatError(f"The VP8 first partition of {first_partition_size} bytes runs past the chunk.")

    bits = _BoolDecoder(file, first_partition_start, first_partition_start + first_partition_size)
    header = _read_lossy_header(bits)
    token_partitions = _open_token_partitions(file, first_partition_start + first_partition_size, end, header.partition_count)

    frame = _LossyFrame(width, height, _divide_up(width, MACROBLOCK_SIZE), _divide_up(height, MACROBLOCK_SIZE))
    _decode_macroblocks(bits, token_partitions, header, frame)
    if header.filter_level != 0:
        _apply_loop_filter(frame, header)

    alpha_plane = None if alpha is None else _decode_alpha_plane(file, alpha, width, height)
    return _yuv_to_image(frame, alpha_plane)


def _read_lossy_header(bits: _BoolDecoder) -> _LossyHeader:
    header = _LossyHeader()
    bits.read_flag()
    bits.read_flag()
    header.segmentation_enabled = bits.read_flag()
    if header.segmentation_enabled:
        header.update_segment_map = bits.read_flag()
        update_data = bits.read_flag()
        if update_data:
            header.absolute_segment_values = bits.read_flag()
            for segment in range(SEGMENT_COUNT):
                header.segment_quantizer[segment] = bits.read_optional_signed(7)
            for segment in range(SEGMENT_COUNT):
                header.segment_filter_level[segment] = bits.read_optional_signed(6)
        if header.update_segment_map:
            for node in range(3):
                header.segment_probabilities[node] = bits.read_literal(8) if bits.read_flag() else 255
    header.simple_filter = bits.read_flag()
    header.filter_level = bits.read_literal(6)
    header.sharpness = bits.read_literal(3)
    header.filter_adjustments = bits.read_flag()
    if header.filter_adjustments and bits.read_flag():
        for index in range(4):
            if bits.read_flag():
                header.reference_filter_delta[index] = bits.read_signed(6)
        for index in range(4):
            if bits.read_flag():
                header.mode_filter_delta[index] = bits.read_signed(6)
    header.partition_count = 1 << bits.read_literal(2)
    header.base_quantizer = bits.read_literal(7)
    header.luma_dc_delta = bits.read_optional_signed(4)
    header.y2_dc_delta = bits.read_optional_signed(4)
    header.y2_ac_delta = bits.read_optional_signed(4)
    header.chroma_dc_delta = bits.read_optional_signed(4)
    header.chroma_ac_delta = bits.read_optional_signed(4)
    bits.read_flag()
    header.coefficient_probabilities = list(tables.DEFAULT_COEFFICIENT_PROBABILITIES)
    for index, update_probability in enumerate(tables.COEFFICIENT_UPDATE_PROBABILITIES):
        if bits.read_bool(update_probability) == 1:
            header.coefficient_probabilities[index] = bits.read_literal(8)
    header.use_skip_probability = bits.read_flag()
    if header.use_skip_probability:
        header.skip_probability = bits.read_literal(8)
    return header


def _open_token_partitions(file: bytes, start: int, end: int, count: int) -> list[_BoolDecoder]:
    size_table_bytes = 3 * (count - 1)
    if start + size_table_bytes > end:
        raise AssetFormatError("The VP8 chunk ends inside its partition size table.")
    partitions = []
    position = start + size_table_bytes
    for index in range(count):
        size = _read_uint24(file[start + 3 * index:]) if index < count - 1 else end - position
        if position + size > end:
            raise AssetFormatError(f"VP8 partition {index} of {size} bytes runs past the chunk.")
        partitions.append(_BoolDecoder(file, position, position + size))
        position += size
    return partitions


def _clamp(value: int, low: int, high: int) -> int:
    return low if value < low else high if value > high else value


def _build_quantizers(header: _LossyHeader) -> _SegmentQuantizers:
    quantizers = _SegmentQuantizers([], [], [], [], [], [])
    for segment in range(SEGMENT_COUNT):
        index = header.base_quantizer
        if header.segmentation_enabled:
            index = header.segment_quantizer[segment] if header.absolute_segment_values else index + header.segment_quantizer[segment]
        quantizers.luma_dc.append(tables.DC_QUANTIZER_STEPS[_clamp(index + header.luma_dc_delta, 0, MAX_QUANTIZER_INDEX)])
        quantizers.luma_ac.append(tables.AC_QUANTIZER_STEPS[_clamp(index, 0, MAX_QUANTIZER_INDEX)])
        quantizers.y2_dc.append(tables.DC_QUANTIZER_STEPS[_clamp(index + header.y2_dc_delta, 0, MAX_QUANTIZER_INDEX)] * 2)
        y2_ac = tables.AC_QUANTIZER_STEPS[_clamp(index + header.y2_ac_delta, 0, MAX_QUANTIZER_INDEX)] * Y2_AC_SCALE >> 16
        quantizers.y2_ac.append(max(y2_ac, Y2_AC_MINIMUM))
        quantizers.chroma_dc.append(tables.DC_QUANTIZER_STEPS[_clamp(index + header.chroma_dc_delta, 0, MAX_CHROMA_DC_QUANTIZER_INDEX)])
        quantizers.chroma_ac.append(tables.AC_QUANTIZER_STEPS[_clamp(index + header.chroma_ac_delta, 0, MAX_QUANTIZER_INDEX)])
    return quantizers


def _filter_level_for(header: _LossyHeader, segment: int, subblock_prediction: bool) -> int:
    level = header.filter_level
    if header.segmentation_enabled:
        level = header.segment_filter_level[segment]
        if not header.absolute_segment_values:
            level += header.filter_level
    if header.filter_adjustments:
        level += header.reference_filter_delta[0]
        if subblock_prediction:
            level += header.mode_filter_delta[0]
    return _clamp(level, 0, 63)


def _filter_strength(header: _LossyHeader, segment: int, subblock_prediction: bool) -> tuple[int, int, int, bool]:
    """The limit, interior limit, high variance threshold and inner-edge flag of one macroblock kind."""
    level = _filter_level_for(header, segment, subblock_prediction)
    if level == 0:
        return 0, 0, 0, subblock_prediction
    interior = level
    if header.sharpness > 0:
        interior >>= 2 if header.sharpness > 4 else 1
        if interior > 9 - header.sharpness:
            interior = 9 - header.sharpness
    if interior < 1:
        interior = 1
    threshold = 2 if level >= 40 else 1 if level >= 15 else 0
    return 2 * level + interior, interior, threshold, subblock_prediction


class _MacroblockState:
    def __init__(self) -> None:
        self.coefficients = [0] * (16 * 24)
        self.block_codes = [0] * 24
        self.subblock_modes = [0] * 16
        self.segment_id = self.luma_mode = self.chroma_mode = 0
        self.skip = False


def _decode_macroblocks(bits: _BoolDecoder, token_partitions: list[_BoolDecoder], header: _LossyHeader, frame: _LossyFrame) -> None:
    quantizers = _build_quantizers(header)
    above_non_zero = [0] * (frame.macroblocks_wide * 9)
    left_non_zero = [0] * 9
    above_modes = [0] * (frame.macroblocks_wide * 4)
    left_modes = [0] * 4
    macroblock = _MacroblockState()
    luma_work = bytearray(WORK_BYTES_PER_ROW * 17)
    blue_work = bytearray(CHROMA_WORK_BYTES_PER_ROW * 9)
    red_work = bytearray(CHROMA_WORK_BYTES_PER_ROW * 9)
    strengths = [[_filter_strength(header, segment, False), _filter_strength(header, segment, True)] for segment in range(SEGMENT_COUNT)]
    contexts = (above_non_zero, left_non_zero, above_modes, left_modes)
    for row in range(frame.macroblocks_high):
        tokens = token_partitions[row % len(token_partitions)]
        left_non_zero[:] = [0] * 9
        left_modes[:] = [0] * 4
        for column in range(frame.macroblocks_wide):
            _read_macroblock_modes(bits, header, contexts, macroblock, column)
            has_coefficients = False
            if not macroblock.skip:
                has_coefficients = _read_residuals(tokens, header, quantizers, contexts, macroblock, column)
            else:
                _clear_residual_contexts(contexts, macroblock, column)
            _reconstruct(frame, macroblock, luma_work, blue_work, red_work, column, row)
            subblocks = macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION
            limit, interior, threshold, inner = strengths[macroblock.segment_id][1 if subblocks else 0]
            frame.filters[row * frame.macroblocks_wide + column] = (limit, interior, threshold, inner or has_coefficients)


def _implied_subblock_mode(luma_mode: int) -> int:
    return {LUMA_VERTICAL_PREDICTION: 2, LUMA_HORIZONTAL_PREDICTION: 3, LUMA_TRUE_MOTION_PREDICTION: 1}.get(luma_mode, 0)


def _read_macroblock_modes(bits: _BoolDecoder, header: _LossyHeader, contexts, macroblock: _MacroblockState, column: int) -> None:
    _, _, above_modes, left_modes = contexts
    macroblock.segment_id = bits.read_tree(tables.SEGMENT_TREE, header.segment_probabilities, 0) if header.update_segment_map else 0
    macroblock.skip = header.use_skip_probability and bits.read_bool(header.skip_probability) == 1
    macroblock.luma_mode = bits.read_tree(tables.KEYFRAME_LUMA_MODE_TREE, tables.KEYFRAME_LUMA_MODE_PROBABILITIES, 0)
    modes = macroblock.subblock_modes
    if macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION:
        for index in range(16):
            above = above_modes[column * 4 + index] if index < 4 else modes[index - 4]
            left = left_modes[index >> 2] if (index & 3) == 0 else modes[index - 1]
            start = (above * SUBBLOCK_MODE_COUNT + left) * SUBBLOCK_PROBABILITY_COUNT
            modes[index] = bits.read_tree(tables.KEYFRAME_SUBBLOCK_MODE_TREE, tables.KEYFRAME_SUBBLOCK_MODE_PROBABILITIES, start)
    else:
        modes[:] = [_implied_subblock_mode(macroblock.luma_mode)] * 16
    for index in range(4):
        above_modes[column * 4 + index] = modes[12 + index]
        left_modes[index] = modes[index * 4 + 3]
    macroblock.chroma_mode = bits.read_tree(tables.KEYFRAME_CHROMA_MODE_TREE, tables.KEYFRAME_CHROMA_MODE_PROBABILITIES, 0)


def _clear_residual_contexts(contexts, macroblock: _MacroblockState, column: int) -> None:
    above_non_zero, left_non_zero, _, _ = contexts
    above = column * 9
    macroblock.coefficients[:] = [0] * len(macroblock.coefficients)
    macroblock.block_codes[:] = [0] * len(macroblock.block_codes)
    for index in range(8):
        above_non_zero[above + index] = 0
        left_non_zero[index] = 0
    if macroblock.luma_mode != LUMA_SUBBLOCK_PREDICTION:
        above_non_zero[above + 8] = 0
        left_non_zero[8] = 0


def _read_residuals(bits: _BoolDecoder, header: _LossyHeader, quantizers: _SegmentQuantizers, contexts, macroblock: _MacroblockState, column: int) -> bool:
    """Reads every coefficient of the macroblock, dequantized, and says whether any block had one."""
    above_non_zero, left_non_zero, _, _ = contexts
    segment, above = macroblock.segment_id, column * 9
    probabilities = header.coefficient_probabilities
    macroblock.coefficients[:] = [0] * len(macroblock.coefficients)
    macroblock.block_codes[:] = [0] * len(macroblock.block_codes)
    first, luma_type = 0, BLOCK_TYPE_LUMA_WITH_DC
    if macroblock.luma_mode != LUMA_SUBBLOCK_PREDICTION:
        y2 = [0] * 16
        context = above_non_zero[above + 8] + left_non_zero[8]
        count = _read_coefficients(bits, probabilities, BLOCK_TYPE_Y2, context, 0, quantizers.y2_dc[segment], quantizers.y2_ac[segment], y2)
        above_non_zero[above + 8] = left_non_zero[8] = 1 if count > 0 else 0
        _inverse_walsh_hadamard(y2, macroblock.coefficients)
        first = 1
        luma_type = BLOCK_TYPE_LUMA_AFTER_Y2
    for block_y in range(4):
        for block_x in range(4):
            block = block_y * 4 + block_x
            context = above_non_zero[above + block_x] + left_non_zero[block_y]
            count = _read_block(
                bits, probabilities, luma_type, context, first, quantizers.luma_dc[segment], quantizers.luma_ac[segment], macroblock, block * 16, block)
            above_non_zero[above + block_x] = left_non_zero[block_y] = 1 if count > first else 0
    for plane in range(2):
        offset = BLUE_COEFFICIENT_OFFSET if plane == 0 else RED_COEFFICIENT_OFFSET
        context_start = 4 + plane * 2
        for block_y in range(2):
            for block_x in range(2):
                block = 16 + plane * 4 + block_y * 2 + block_x
                context = above_non_zero[above + context_start + block_x] + left_non_zero[context_start + block_y]
                count = _read_block(
                    bits, probabilities, BLOCK_TYPE_CHROMA, context, 0, quantizers.chroma_dc[segment], quantizers.chroma_ac[segment],
                    macroblock, offset + (block_y * 2 + block_x) * 16, block)
                above_non_zero[above + context_start + block_x] = left_non_zero[context_start + block_y] = 1 if count > 0 else 0
    return any(code != 0 for code in macroblock.block_codes)


def _read_block(
        bits: _BoolDecoder, probabilities, block_type: int, context: int, first: int, dc_step: int, ac_step: int,
        macroblock: _MacroblockState, offset: int, block: int) -> int:
    raster = macroblock.coefficients[offset:offset + 16]
    count = _read_coefficients(bits, probabilities, block_type, context, first, dc_step, ac_step, raster)
    macroblock.coefficients[offset:offset + 16] = raster
    macroblock.block_codes[block] = 3 if count > 3 else 2 if count > 1 else 1 if raster[0] != 0 else 0
    return count


def _probability_start(block_type: int, band: int, context: int) -> int:
    return ((block_type * COEFFICIENT_BAND_COUNT + band) * CONTEXT_COUNT + context) * TOKEN_PROBABILITY_COUNT


def _wrap16(value: int) -> int:
    return ((value + 0x8000) & 0xFFFF) - 0x8000


def _read_coefficients(bits: _BoolDecoder, probabilities, block_type: int, context: int, first: int, dc_step: int, ac_step: int, output: list[int]) -> int:
    position = first
    start = _probability_start(block_type, tables.COEFFICIENT_BANDS[position], context)
    while position < 16:
        if bits.read_bool(probabilities[start]) == 0:
            return position
        while bits.read_bool(probabilities[start + 1]) == 0:
            position += 1
            if position == 16:
                return 16
            start = _probability_start(block_type, tables.COEFFICIENT_BANDS[position], 0)
        if bits.read_bool(probabilities[start + 2]) == 0:
            magnitude, next_context = 1, 1
        else:
            magnitude, next_context = _read_large_magnitude(bits, probabilities, start), 2
        signed_value = -magnitude if bits.read_bool(PROBABILITY_HALF) == 1 else magnitude
        output[tables.ZIGZAG_ORDER[position]] = _wrap16(signed_value * (ac_step if position > 0 else dc_step))
        if position < 15:
            start = _probability_start(block_type, tables.COEFFICIENT_BANDS[position + 1], next_context)
        position += 1
    return 16


def _read_large_magnitude(bits: _BoolDecoder, probabilities, start: int) -> int:
    token = bits.read_tree(tables.TOKEN_TREE, probabilities, start, 6)
    if token < 5:
        return token
    category = token - 5
    extra = 0
    for index in range(EXTRA_BIT_ROW_STRIDE):
        probability = tables.EXTRA_BIT_PROBABILITIES[category * EXTRA_BIT_ROW_STRIDE + index]
        if probability == 0:
            break
        extra = extra << 1 | bits.read_bool(probability)
    return tables.EXTRA_BIT_BASE[category] + extra


def _inverse_walsh_hadamard(values: list[int], coefficients: list[int]) -> None:
    temporary = [0] * 16
    for index in range(4):
        a0, a1 = values[index] + values[12 + index], values[4 + index] + values[8 + index]
        a2, a3 = values[4 + index] - values[8 + index], values[index] - values[12 + index]
        temporary[index] = a0 + a1
        temporary[8 + index] = a0 - a1
        temporary[4 + index] = a3 + a2
        temporary[12 + index] = a3 - a2
    for row in range(4):
        dc = temporary[row * 4] + 3
        a0, a1 = dc + temporary[row * 4 + 3], temporary[row * 4 + 1] + temporary[row * 4 + 2]
        a2, a3 = temporary[row * 4 + 1] - temporary[row * 4 + 2], dc - temporary[row * 4 + 3]
        coefficients[(row * 4 + 0) * 16] = _wrap16((a0 + a1) >> 3)
        coefficients[(row * 4 + 1) * 16] = _wrap16((a3 + a2) >> 3)
        coefficients[(row * 4 + 2) * 16] = _wrap16((a0 - a1) >> 3)
        coefficients[(row * 4 + 3) * 16] = _wrap16((a3 - a2) >> 3)


def _luma_index(x: int, y: int) -> int:
    return (y + 1) * WORK_BYTES_PER_ROW + x + 1


def _chroma_index(x: int, y: int) -> int:
    return (y + 1) * CHROMA_WORK_BYTES_PER_ROW + x + 1


def _reconstruct(frame: _LossyFrame, macroblock: _MacroblockState, luma: bytearray, blue: bytearray, red: bytearray, column: int, row: int) -> None:
    _fill_luma_borders(frame, luma, column, row)
    _fill_chroma_borders(frame.chroma_blue, frame.chroma_stride, blue, column, row)
    _fill_chroma_borders(frame.chroma_red, frame.chroma_stride, red, column, row)
    coefficients = macroblock.coefficients
    if macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION:
        for index in range(16):
            origin = _luma_index((index & 3) * 4, (index >> 2) * 4)
            _predict_subblock(luma, origin, macroblock.subblock_modes[index])
            _add_residual(coefficients, index * 16, luma, origin, WORK_BYTES_PER_ROW)
    else:
        _predict_whole(luma, _luma_index(0, 0), WORK_BYTES_PER_ROW, 16, macroblock.luma_mode, column > 0, row > 0)
        for index in range(16):
            _add_residual(coefficients, index * 16, luma, _luma_index((index & 3) * 4, (index >> 2) * 4), WORK_BYTES_PER_ROW)
    _predict_whole(blue, _chroma_index(0, 0), CHROMA_WORK_BYTES_PER_ROW, 8, macroblock.chroma_mode, column > 0, row > 0)
    _predict_whole(red, _chroma_index(0, 0), CHROMA_WORK_BYTES_PER_ROW, 8, macroblock.chroma_mode, column > 0, row > 0)
    for index in range(4):
        origin = _chroma_index((index & 1) * 4, (index >> 1) * 4)
        _add_residual(coefficients, BLUE_COEFFICIENT_OFFSET + index * 16, blue, origin, CHROMA_WORK_BYTES_PER_ROW)
        _add_residual(coefficients, RED_COEFFICIENT_OFFSET + index * 16, red, origin, CHROMA_WORK_BYTES_PER_ROW)
    _store_block(frame.luma, frame.luma_stride, luma, _luma_index(0, 0), WORK_BYTES_PER_ROW, 16, column * 16, row * 16)
    _store_block(frame.chroma_blue, frame.chroma_stride, blue, _chroma_index(0, 0), CHROMA_WORK_BYTES_PER_ROW, 8, column * 8, row * 8)
    _store_block(frame.chroma_red, frame.chroma_stride, red, _chroma_index(0, 0), CHROMA_WORK_BYTES_PER_ROW, 8, column * 8, row * 8)


def _store_block(plane: bytearray, stride: int, work: bytearray, origin: int, work_stride: int, size: int, x: int, y: int) -> None:
    for line in range(size):
        target = (y + line) * stride + x
        plane[target:target + size] = work[origin + line * work_stride:origin + line * work_stride + size]


def _fill_luma_borders(frame: _LossyFrame, work: bytearray, column: int, row: int) -> None:
    """Edges outside the frame read as 127 above and 129 left, which the format fixes."""
    x0, y0, stride = column * 16, row * 16, frame.luma_stride
    top_row = _luma_index(-1, -1)
    luma = frame.luma
    if row == 0:
        work[top_row:top_row + 21] = bytes([ABOVE_EDGE_VALUE]) * 21
    else:
        above = (y0 - 1) * stride
        work[top_row] = LEFT_EDGE_VALUE if column == 0 else luma[above + x0 - 1]
        work[top_row + 1:top_row + 17] = luma[above + x0:above + x0 + 16]
        if column < frame.macroblocks_wide - 1:
            work[top_row + 17:top_row + 21] = luma[above + x0 + 16:above + x0 + 20]
        else:
            work[top_row + 17:top_row + 21] = bytes([luma[above + x0 + 15]]) * 4
    for line in range(16):
        work[_luma_index(-1, line)] = LEFT_EDGE_VALUE if column == 0 else luma[(y0 + line) * stride + x0 - 1]
    for line in (3, 7, 11):
        target = _luma_index(16, line)
        work[target:target + 4] = work[top_row + 17:top_row + 21]


def _fill_chroma_borders(plane: bytearray, stride: int, work: bytearray, column: int, row: int) -> None:
    x0, y0, top_row = column * 8, row * 8, _chroma_index(-1, -1)
    if row == 0:
        work[top_row:top_row + 9] = bytes([ABOVE_EDGE_VALUE]) * 9
    else:
        work[top_row] = LEFT_EDGE_VALUE if column == 0 else plane[(y0 - 1) * stride + x0 - 1]
        work[top_row + 1:top_row + 9] = plane[(y0 - 1) * stride + x0:(y0 - 1) * stride + x0 + 8]
    for line in range(8):
        work[_chroma_index(-1, line)] = LEFT_EDGE_VALUE if column == 0 else plane[(y0 + line) * stride + x0 - 1]


def _clip(value: int) -> int:
    return 0 if value < 0 else 255 if value > 255 else value


def _predict_whole(work: bytearray, origin: int, stride: int, size: int, mode: int, left_available: bool, top_available: bool) -> None:
    """The 16x16 luma and 8x8 chroma predictors share their four modes."""
    shift = 4 if size == 16 else 3
    if mode == LUMA_DC_PREDICTION:
        total = count = 0
        if top_available:
            total += sum(work[origin - stride:origin - stride + size])
            count += 1
        if left_available:
            total += sum(work[origin + line * stride - 1] for line in range(size))
            count += 1
        dc = 128 if count == 0 else (total + size) >> (shift + 1) if count == 2 else (total + (size >> 1)) >> shift
        for line in range(size):
            work[origin + line * stride:origin + line * stride + size] = bytes([dc]) * size
    elif mode == LUMA_VERTICAL_PREDICTION:
        above = work[origin - stride:origin - stride + size]
        for line in range(size):
            work[origin + line * stride:origin + line * stride + size] = above
    elif mode == LUMA_HORIZONTAL_PREDICTION:
        for line in range(size):
            work[origin + line * stride:origin + line * stride + size] = bytes([work[origin + line * stride - 1]]) * size
    else:
        top_left = work[origin - stride - 1]
        for line in range(size):
            left = work[origin + line * stride - 1]
            for x in range(size):
                work[origin + line * stride + x] = _clip(left + work[origin - stride + x] - top_left)


def _average3(a: int, b: int, c: int) -> int:
    return (a + 2 * b + c + 2) >> 2


def _average2(a: int, b: int) -> int:
    return (a + b + 1) >> 1


def _predict_subblock(work: bytearray, origin: int, mode: int) -> None:
    bps = WORK_BYTES_PER_ROW
    top_left = work[origin - bps - 1]
    a, b, c, d, e, f, g, h = work[origin - bps:origin - bps + 8]
    i, j, k, l = work[origin - 1], work[origin + bps - 1], work[origin + 2 * bps - 1], work[origin + 3 * bps - 1]
    block = [[0] * 4 for _ in range(4)]

    def put(x: int, y: int, value: int) -> None:
        block[y][x] = value

    if mode == 0:
        dc = 4
        for index in range(4):
            dc += work[origin - bps + index] + work[origin + index * bps - 1]
        dc >>= 3
        block = [[dc] * 4 for _ in range(4)]
    elif mode == 1:
        block = [[_clip(work[origin + y * bps - 1] + work[origin - bps + x] - top_left) for x in range(4)] for y in range(4)]
    elif mode == 2:
        vertical = [_average3(top_left, a, b), _average3(a, b, c), _average3(b, c, d), _average3(c, d, e)]
        block = [list(vertical) for _ in range(4)]
    elif mode == 3:
        horizontal = [_average3(top_left, i, j), _average3(i, j, k), _average3(j, k, l), _average3(k, l, l)]
        block = [[value] * 4 for value in horizontal]
    elif mode == 4:
        put(0, 0, _average3(a, b, c))
        value = _average3(b, c, d)
        put(1, 0, value), put(0, 1, value)
        value = _average3(c, d, e)
        put(2, 0, value), put(1, 1, value), put(0, 2, value)
        value = _average3(d, e, f)
        put(3, 0, value), put(2, 1, value), put(1, 2, value), put(0, 3, value)
        value = _average3(e, f, g)
        put(3, 1, value), put(2, 2, value), put(1, 3, value)
        value = _average3(f, g, h)
        put(3, 2, value), put(2, 3, value)
        put(3, 3, _average3(g, h, h))
    elif mode == 5:
        put(0, 3, _average3(j, k, l))
        value = _average3(i, j, k)
        put(1, 3, value), put(0, 2, value)
        value = _average3(top_left, i, j)
        put(2, 3, value), put(1, 2, value), put(0, 1, value)
        value = _average3(a, top_left, i)
        put(3, 3, value), put(2, 2, value), put(1, 1, value), put(0, 0, value)
        value = _average3(b, a, top_left)
        put(3, 2, value), put(2, 1, value), put(1, 0, value)
        value = _average3(c, b, a)
        put(3, 1, value), put(2, 0, value)
        put(3, 0, _average3(d, c, b))
    elif mode == 6:
        value = _average2(top_left, a)
        put(0, 0, value), put(1, 2, value)
        value = _average2(a, b)
        put(1, 0, value), put(2, 2, value)
        value = _average2(b, c)
        put(2, 0, value), put(3, 2, value)
        put(3, 0, _average2(c, d))
        put(0, 3, _average3(k, j, i))
        put(0, 2, _average3(j, i, top_left))
        value = _average3(i, top_left, a)
        put(0, 1, value), put(1, 3, value)
        value = _average3(top_left, a, b)
        put(1, 1, value), put(2, 3, value)
        value = _average3(a, b, c)
        put(2, 1, value), put(3, 3, value)
        put(3, 1, _average3(b, c, d))
    elif mode == 7:
        put(0, 0, _average2(a, b))
        value = _average2(b, c)
        put(1, 0, value), put(0, 2, value)
        value = _average2(c, d)
        put(2, 0, value), put(1, 2, value)
        value = _average2(d, e)
        put(3, 0, value), put(2, 2, value)
        put(0, 1, _average3(a, b, c))
        value = _average3(b, c, d)
        put(1, 1, value), put(0, 3, value)
        value = _average3(c, d, e)
        put(2, 1, value), put(1, 3, value)
        value = _average3(d, e, f)
        put(3, 1, value), put(2, 3, value)
        put(3, 2, _average3(e, f, g))
        put(3, 3, _average3(f, g, h))
    elif mode == 8:
        value = _average2(i, top_left)
        put(0, 0, value), put(2, 1, value)
        value = _average2(j, i)
        put(0, 1, value), put(2, 2, value)
        value = _average2(k, j)
        put(0, 2, value), put(2, 3, value)
        put(0, 3, _average2(l, k))
        put(3, 0, _average3(a, b, c))
        put(2, 0, _average3(top_left, a, b))
        value = _average3(i, top_left, a)
        put(1, 0, value), put(3, 1, value)
        value = _average3(j, i, top_left)
        put(1, 1, value), put(3, 2, value)
        value = _average3(k, j, i)
        put(1, 2, value), put(3, 3, value)
        put(1, 3, _average3(l, k, j))
    else:
        put(0, 0, _average2(i, j))
        value = _average2(j, k)
        put(2, 0, value), put(0, 1, value)
        value = _average2(k, l)
        put(2, 1, value), put(0, 2, value)
        put(1, 0, _average3(i, j, k))
        value = _average3(j, k, l)
        put(3, 0, value), put(1, 1, value)
        value = _average3(k, l, l)
        put(3, 1, value), put(1, 2, value)
        put(3, 2, l), put(2, 2, l), put(0, 3, l), put(1, 3, l), put(2, 3, l), put(3, 3, l)
    for y in range(4):
        work[origin + y * bps:origin + y * bps + 4] = bytes(block[y])


def _multiply_one(value: int) -> int:
    return (_wrap32(value * TRANSFORM_SCALE_ONE) >> 16) + value


def _multiply_two(value: int) -> int:
    return _wrap32(value * TRANSFORM_SCALE_TWO) >> 16


def _wrap32(value: int) -> int:
    if INT32_MIN <= value <= INT32_MAX:
        return value
    return ((value + (1 << 31)) & MASK_32) - (1 << 31)


def _add_residual(coefficients: list[int], offset: int, work: bytearray, origin: int, stride: int) -> None:
    block = coefficients[offset:offset + 16]
    if not any(block):
        return
    temporary = [0] * 16
    for index in range(4):
        in0, in4, in8, in12 = block[index], block[4 + index], block[8 + index], block[12 + index]
        a, b = in0 + in8, in0 - in8
        c = _multiply_two(in4) - _multiply_one(in12)
        d = _multiply_one(in4) + _multiply_two(in12)
        temporary[index * 4] = a + d
        temporary[index * 4 + 1] = b + c
        temporary[index * 4 + 2] = b - c
        temporary[index * 4 + 3] = a - d
    for line in range(4):
        dc = temporary[line] + DC_TRANSFORM_ROUND
        a, b = dc + temporary[8 + line], dc - temporary[8 + line]
        c = _multiply_two(temporary[4 + line]) - _multiply_one(temporary[12 + line])
        d = _multiply_one(temporary[4 + line]) + _multiply_two(temporary[12 + line])
        row = origin + line * stride
        work[row] = _clip(work[row] + ((a + d) >> 3))
        work[row + 1] = _clip(work[row + 1] + ((b + c) >> 3))
        work[row + 2] = _clip(work[row + 2] + ((b - c) >> 3))
        work[row + 3] = _clip(work[row + 3] + ((a - d) >> 3))


def _clamp_signed(value: int, limit: int) -> int:
    return -limit if value < -limit else limit - 1 if value > limit - 1 else value


def _signed_byte_clamp(value: int) -> int:
    return _clamp_signed(value, 128)


def _signed_nibble(value: int) -> int:
    return _clamp_signed(value, 16)


def _needs_simple_filter(plane: bytearray, at: int, step: int, threshold: int) -> bool:
    return 4 * abs(plane[at - step] - plane[at]) + abs(plane[at - 2 * step] - plane[at + step]) <= threshold


def _needs_filter(plane: bytearray, at: int, step: int, edge_threshold: int, interior_threshold: int) -> bool:
    if not _needs_simple_filter(plane, at, step, edge_threshold):
        return False
    p3, p2, p1, p0 = plane[at - 4 * step], plane[at - 3 * step], plane[at - 2 * step], plane[at - step]
    q0, q1, q2, q3 = plane[at], plane[at + step], plane[at + 2 * step], plane[at + 3 * step]
    return (abs(p3 - p2) <= interior_threshold and abs(p2 - p1) <= interior_threshold and abs(p1 - p0) <= interior_threshold
            and abs(q3 - q2) <= interior_threshold and abs(q2 - q1) <= interior_threshold and abs(q1 - q0) <= interior_threshold)


def _high_variance(plane: bytearray, at: int, step: int, threshold: int) -> bool:
    return abs(plane[at - 2 * step] - plane[at - step]) > threshold or abs(plane[at + step] - plane[at]) > threshold


def _filter_edge_pair(plane: bytearray, at: int, step: int) -> None:
    p1, p0, q0, q1 = plane[at - 2 * step], plane[at - step], plane[at], plane[at + step]
    a = 3 * (q0 - p0) + _signed_byte_clamp(p1 - q1)
    a1, a2 = _signed_nibble((a + 4) >> 3), _signed_nibble((a + 3) >> 3)
    plane[at - step] = _clip(p0 + a2)
    plane[at] = _clip(q0 - a1)


def _filter_inner_four(plane: bytearray, at: int, step: int) -> None:
    p1, p0, q0, q1 = plane[at - 2 * step], plane[at - step], plane[at], plane[at + step]
    a = 3 * (q0 - p0)
    a1, a2 = _signed_nibble((a + 4) >> 3), _signed_nibble((a + 3) >> 3)
    a3 = (a1 + 1) >> 1
    plane[at - 2 * step] = _clip(p1 + a3)
    plane[at - step] = _clip(p0 + a2)
    plane[at] = _clip(q0 - a1)
    plane[at + step] = _clip(q1 - a3)


def _filter_edge_six(plane: bytearray, at: int, step: int) -> None:
    p2, p1, p0 = plane[at - 3 * step], plane[at - 2 * step], plane[at - step]
    q0, q1, q2 = plane[at], plane[at + step], plane[at + 2 * step]
    a = _signed_byte_clamp(3 * (q0 - p0) + _signed_byte_clamp(p1 - q1))
    a1, a2, a3 = (27 * a + 63) >> 7, (18 * a + 63) >> 7, (9 * a + 63) >> 7
    plane[at - 3 * step] = _clip(p2 + a3)
    plane[at - 2 * step] = _clip(p1 + a2)
    plane[at - step] = _clip(p0 + a1)
    plane[at] = _clip(q0 - a1)
    plane[at + step] = _clip(q1 - a2)
    plane[at + 2 * step] = _clip(q2 - a3)


def _filter_loop(plane: bytearray, at: int, across: int, along: int, count: int, limit: int, interior: int, high_variance: int, macroblock_edge: bool) -> None:
    edge_threshold = 2 * limit + 1
    for _ in range(count):
        if _needs_filter(plane, at, across, edge_threshold, interior):
            if _high_variance(plane, at, across, high_variance):
                _filter_edge_pair(plane, at, across)
            elif macroblock_edge:
                _filter_edge_six(plane, at, across)
            else:
                _filter_inner_four(plane, at, across)
        at += along


def _simple_filter_loop(plane: bytearray, at: int, across: int, along: int, limit: int) -> None:
    threshold = 2 * limit + 1
    for _ in range(16):
        if _needs_simple_filter(plane, at, across, threshold):
            _filter_edge_pair(plane, at, across)
        at += along


def _apply_loop_filter(frame: _LossyFrame, header: _LossyHeader) -> None:
    for row in range(frame.macroblocks_high):
        for column in range(frame.macroblocks_wide):
            strength = frame.filters[row * frame.macroblocks_wide + column]
            if strength[0] == 0:
                continue
            luma_at = row * 16 * frame.luma_stride + column * 16
            chroma_at = row * 8 * frame.chroma_stride + column * 8
            if header.simple_filter:
                _filter_simple(frame, strength, luma_at, column, row)
            else:
                _filter_complex(frame, strength, luma_at, chroma_at, column, row)


def _filter_simple(frame: _LossyFrame, strength: tuple[int, int, int, bool], luma_at: int, column: int, row: int) -> None:
    limit, _, _, inner = strength
    stride = frame.luma_stride
    if column > 0:
        _simple_filter_loop(frame.luma, luma_at, 1, stride, limit + 4)
    if inner:
        for edge in range(4, 16, 4):
            _simple_filter_loop(frame.luma, luma_at + edge, 1, stride, limit)
    if row > 0:
        _simple_filter_loop(frame.luma, luma_at, stride, 1, limit + 4)
    if inner:
        for edge in range(4, 16, 4):
            _simple_filter_loop(frame.luma, luma_at + edge * stride, stride, 1, limit)


def _filter_complex(frame: _LossyFrame, strength: tuple[int, int, int, bool], luma_at: int, chroma_at: int, column: int, row: int) -> None:
    limit, interior, variance, inner = strength
    stride, chroma_stride = frame.luma_stride, frame.chroma_stride
    blue, red = frame.chroma_blue, frame.chroma_red
    if column > 0:
        _filter_loop(frame.luma, luma_at, 1, stride, 16, limit + 4, interior, variance, True)
        _filter_loop(blue, chroma_at, 1, chroma_stride, 8, limit + 4, interior, variance, True)
        _filter_loop(red, chroma_at, 1, chroma_stride, 8, limit + 4, interior, variance, True)
    if inner:
        for edge in range(4, 16, 4):
            _filter_loop(frame.luma, luma_at + edge, 1, stride, 16, limit, interior, variance, False)
        _filter_loop(blue, chroma_at + 4, 1, chroma_stride, 8, limit, interior, variance, False)
        _filter_loop(red, chroma_at + 4, 1, chroma_stride, 8, limit, interior, variance, False)
    if row > 0:
        _filter_loop(frame.luma, luma_at, stride, 1, 16, limit + 4, interior, variance, True)
        _filter_loop(blue, chroma_at, chroma_stride, 1, 8, limit + 4, interior, variance, True)
        _filter_loop(red, chroma_at, chroma_stride, 1, 8, limit + 4, interior, variance, True)
    if inner:
        for edge in range(4, 16, 4):
            _filter_loop(frame.luma, luma_at + edge * stride, stride, 1, 16, limit, interior, variance, False)
        _filter_loop(blue, chroma_at + 4 * chroma_stride, chroma_stride, 1, 8, limit, interior, variance, False)
        _filter_loop(red, chroma_at + 4 * chroma_stride, chroma_stride, 1, 8, limit, interior, variance, False)


def _upsample_pairs(upper: np.ndarray, lower: np.ndarray, width: int) -> tuple[np.ndarray, np.ndarray]:
    """libwebp's fancy chroma upsampling of each pair of chroma rows into a top and a bottom output row."""
    pairs = upper.shape[0]
    last_pair = (width - 1) >> 1
    top = np.empty((pairs, width), dtype=np.int32)
    bottom = np.empty((pairs, width), dtype=np.int32)
    top[:, 0] = (3 * upper[:, 0] + lower[:, 0] + 2) >> 2
    bottom[:, 0] = (3 * lower[:, 0] + upper[:, 0] + 2) >> 2
    if last_pair >= 1:
        steps = np.arange(1, last_pair + 1)
        top_left, top_here = upper[:, steps - 1], upper[:, steps]
        left, current = lower[:, steps - 1], lower[:, steps]
        average = top_left + top_here + left + current + 8
        diagonal_one_two = (average + 2 * (top_here + left)) >> 3
        diagonal_zero_three = (average + 2 * (top_left + current)) >> 3
        top[:, 2 * steps - 1] = (diagonal_one_two + top_left) >> 1
        top[:, 2 * steps] = (diagonal_zero_three + top_here) >> 1
        bottom[:, 2 * steps - 1] = (diagonal_zero_three + left) >> 1
        bottom[:, 2 * steps] = (diagonal_one_two + current) >> 1
    if width % 2 == 0:
        top[:, width - 1] = (3 * upper[:, last_pair] + lower[:, last_pair] + 2) >> 2
        bottom[:, width - 1] = (3 * lower[:, last_pair] + upper[:, last_pair] + 2) >> 2
    return top, bottom


def _full_chroma(plane: bytearray, stride: int, width: int, height: int) -> np.ndarray:
    chroma_rows = _divide_up(height, 2)
    columns = ((width - 1) >> 1) + 1
    chroma = np.frombuffer(plane, dtype=np.uint8).reshape(-1, stride)[:chroma_rows, :columns].astype(np.int32)
    output = np.empty((height, width), dtype=np.int32)
    output[0] = _upsample_pairs(chroma[0:1], chroma[0:1], width)[0][0]
    if chroma_rows > 1:
        top, bottom = _upsample_pairs(chroma[:-1], chroma[1:], width)
        output[1:2 * chroma_rows - 2:2] = top
        output[2:2 * chroma_rows - 1:2] = bottom
    if height % 2 == 0:
        output[height - 1] = _upsample_pairs(chroma[-1:], chroma[-1:], width)[0][0]
    return output


def _clip_colour(value: np.ndarray) -> np.ndarray:
    return np.where((value >= 0) & (value < COLOUR_RANGE), value >> COLOUR_FIX_BITS, np.where(value < 0, 0, 255)).astype(np.uint8)


def _yuv_to_image(frame: _LossyFrame, alpha_plane: bytearray | None) -> PixelImage:
    """Upsamples chroma the way libwebp's default output does, so the pixels equal its."""
    width, height = frame.width, frame.height
    luma = np.frombuffer(frame.luma, dtype=np.uint8).reshape(-1, frame.luma_stride)[:height, :width].astype(np.int32)
    blue = _full_chroma(frame.chroma_blue, frame.chroma_stride, width, height)
    red = _full_chroma(frame.chroma_red, frame.chroma_stride, width, height)
    scaled_luma = (luma * 19077) >> 8
    channels = [
        _clip_colour(scaled_luma + ((red * 26149) >> 8) - 14234),
        _clip_colour(scaled_luma - ((blue * 6419) >> 8) - ((red * 13320) >> 8) + 8708),
        _clip_colour(scaled_luma + ((blue * 33050) >> 8) - 17685),
    ]
    if alpha_plane is not None:
        channels.append(np.frombuffer(alpha_plane, dtype=np.uint8).reshape(height, width))
    samples = np.stack(channels, axis=-1)
    return PixelImage(width, height, PixelLayout.RGB if alpha_plane is None else PixelLayout.RGBA, 8, samples.tobytes())
