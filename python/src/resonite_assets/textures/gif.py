from __future__ import annotations

import enum
import struct
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import MAX_ARRAY_BYTES, PixelImage, PixelLayout

HEADER_BYTES = 6
SCREEN_DESCRIPTOR_BYTES = 7
EXTENSION_INTRODUCER = 0x21
IMAGE_SEPARATOR = 0x2C
TRAILER = 0x3B
GRAPHIC_CONTROL_LABEL = 0xF9
COMMENT_LABEL = 0xFE
APPLICATION_LABEL = 0xFF
GRAPHIC_CONTROL_BYTES = 4
IMAGE_DESCRIPTOR_BYTES = 9
APPLICATION_IDENTIFIER_BYTES = 11
RGB_BYTES = 3
RGBA_BYTES = 4
INTERLACE_STARTS = (0, 4, 2, 1)
INTERLACE_STEPS = (8, 8, 4, 2)
MAX_CODE_BITS = 12
MAX_CODES = 1 << MAX_CODE_BITS
MIN_CODE_SIZE = 2
MAX_CODE_SIZE = 8
LOOP_IDENTIFIERS = (b"NETSCAPE2.0", b"ANIMEXTS1.0")


class GifDispose(enum.IntEnum):
    UNSPECIFIED = 0
    DO_NOT_DISPOSE = 1
    RESTORE_TO_BACKGROUND = 2
    RESTORE_TO_PREVIOUS = 3


@dataclass(frozen=True)
class GifFrameControl:
    """One image descriptor with the graphic control extension before it, as the file stores them."""

    x: int
    y: int
    width: int
    height: int
    interlaced: bool
    delay_centiseconds: int
    dispose_value: int
    transparent_index: int | None
    user_input: bool
    local_palette: bool

    @property
    def dispose(self) -> GifDispose:
        """Values 4 to 7 are undefined by the specification, and read as unspecified."""
        return GifDispose(self.dispose_value) if self.dispose_value <= GifDispose.RESTORE_TO_PREVIOUS else GifDispose.UNSPECIFIED


@dataclass(frozen=True)
class GifInfo:
    version: str
    width: int
    height: int
    background_index: int
    pixel_aspect_ratio: int
    global_palette: bytes | None
    netscape_loop_count: int | None
    comments: list[str]


@dataclass
class GifImage:
    animation: AnimatedImage
    info: GifInfo
    controls: list[GifFrameControl]


@dataclass(frozen=True)
class _GraphicControl:
    dispose_value: int = 0
    user_input: bool = False
    transparent_index: int | None = None
    delay_centiseconds: int = 0


class _Reader:
    def __init__(self, file: bytes) -> None:
        self._file = file
        self.position = HEADER_BYTES

    @property
    def at_end(self) -> bool:
        return self.position >= len(self._file)

    def take(self, count: int, what: str) -> bytes:
        if self.position + count > len(self._file):
            raise AssetFormatError(f"The file ends inside {what}, at byte {len(self._file)}.")
        taken = self._file[self.position:self.position + count]
        self.position += count
        return taken

    def sub_block(self, what: str) -> bytes:
        """The next data sub-block, or an empty one at the terminator."""
        return self.take(self.take(1, what)[0], what)

    def skip_sub_blocks(self) -> None:
        while len(self.sub_block("a data sub-block")) != 0:
            pass

    def join_sub_blocks(self, what: str) -> bytes:
        joined = bytearray()
        block = self.sub_block(what)
        while len(block) != 0:
            joined += block
            block = self.sub_block(what)
        return bytes(joined)


def is_gif(data: bytes) -> bool:
    return bytes(data[:HEADER_BYTES]) in (b"GIF87a", b"GIF89a")


def read_file(path: str | Path) -> GifImage:
    return read(Path(path).read_bytes())


def read(file: bytes) -> GifImage:
    """With no NETSCAPE loop extension a GIF plays once, and N repeats mean N + 1 plays."""
    if not is_gif(file):
        raise AssetFormatError("The file does not start with GIF87a or GIF89a.")
    reader = _Reader(file)
    screen = reader.take(SCREEN_DESCRIPTOR_BYTES, "the logical screen descriptor")
    width, height = struct.unpack_from("<HH", screen)
    packed = screen[4]
    if width == 0 or height == 0:
        raise AssetFormatError(f"The logical screen is {width}x{height}.")
    if width * height * RGBA_BYTES > MAX_ARRAY_BYTES:
        raise AssetFormatError(f"The logical screen at byte {HEADER_BYTES} is {width}x{height}, too large for one RGBA canvas.")
    global_palette = reader.take(RGB_BYTES << ((packed & 7) + 1), "the global colour table") if packed & 0x80 else None

    comments: list[str] = []
    frames: list[AnimationFrame] = []
    controls: list[GifFrameControl] = []
    canvas = np.zeros((height, width, RGBA_BYTES), dtype=np.uint8)
    loop_count = None
    pending = None
    saw_trailer = False
    while not reader.at_end and not saw_trailer:
        introducer_at = reader.position
        introducer = reader.take(1, "a block")[0]
        if introducer == TRAILER:
            saw_trailer = True
        elif introducer == EXTENSION_INTRODUCER:
            label = reader.take(1, "an extension label")[0]
            if label == GRAPHIC_CONTROL_LABEL:
                block = reader.sub_block("a graphic control extension")
                if len(block) != GRAPHIC_CONTROL_BYTES:
                    raise AssetFormatError(
                        f"The graphic control extension at byte {introducer_at} holds {len(block)} bytes, not {GRAPHIC_CONTROL_BYTES}.")
                pending = _GraphicControl(
                    (block[0] >> 2) & 7, (block[0] & 2) != 0, block[3] if block[0] & 1 else None, struct.unpack_from("<H", block, 1)[0])
                reader.skip_sub_blocks()
            elif label == COMMENT_LABEL:
                comments.append(reader.join_sub_blocks("a comment").decode("latin-1"))
            elif label == APPLICATION_LABEL:
                identifier = reader.sub_block("an application extension")
                data = reader.join_sub_blocks("an application extension")
                if (len(identifier) == APPLICATION_IDENTIFIER_BYTES and len(data) >= 3 and data[0] == 1
                        and identifier.startswith(LOOP_IDENTIFIERS)):
                    loop_count = struct.unpack_from("<H", data, 1)[0]
            else:
                reader.skip_sub_blocks()
        elif introducer == IMAGE_SEPARATOR:
            control = pending or _GraphicControl()
            pending = None
            frames.append(_read_frame(reader, len(frames), width, height, global_palette, control, canvas, controls))
        else:
            raise AssetFormatError(f"Byte {introducer_at} is 0x{introducer:02X}, not a block introducer.")
    if not frames:
        raise AssetFormatError("The file holds no image.")
    info = GifInfo(file[3:6].decode("ascii"), width, height, screen[5], screen[6], global_palette, loop_count, comments)
    plays = 1 if loop_count is None else (0 if loop_count == 0 else loop_count + 1)
    return GifImage(AnimatedImage(frames, plays, ImageFileFormat.GIF), info, controls)


def _read_frame(
        reader: _Reader, index: int, width: int, height: int, global_palette: bytes | None, control: _GraphicControl,
        canvas: np.ndarray, controls: list[GifFrameControl]) -> AnimationFrame:
    descriptor = reader.take(IMAGE_DESCRIPTOR_BYTES, "an image descriptor")
    x, y, frame_width, frame_height = struct.unpack_from("<HHHH", descriptor)
    packed = descriptor[8]
    if frame_width == 0 or frame_height == 0 or x + frame_width > width or y + frame_height > height:
        raise AssetFormatError(f"Frame {index} is {frame_width}x{frame_height} at ({x}, {y}), outside the {width}x{height} logical screen.")
    local, interlaced = (packed & 0x80) != 0, (packed & 0x40) != 0
    palette = reader.take(RGB_BYTES << ((packed & 7) + 1), "a local colour table") if local else global_palette
    if palette is None:
        raise AssetFormatError(f"Frame {index} has no local colour table and the file has no global one.")
    minimum_code_size = reader.take(1, "the LZW minimum code size")[0]
    indices = _decode_lzw(reader.join_sub_blocks("the image data"), minimum_code_size, frame_width * frame_height, index)
    palette_size = len(palette) // RGB_BYTES
    frame_control = GifFrameControl(
        x, y, frame_width, frame_height, interlaced, control.delay_centiseconds, control.dispose_value,
        control.transparent_index, control.user_input, local)
    controls.append(frame_control)

    dispose = frame_control.dispose
    region = canvas[y:y + frame_height, x:x + frame_width]
    before = region.copy() if dispose == GifDispose.RESTORE_TO_PREVIOUS else None
    stored = np.frombuffer(indices, dtype=np.uint8).reshape(frame_height, frame_width)
    visible = np.ones(stored.shape, dtype=bool) if control.transparent_index is None else stored != control.transparent_index
    past = visible & (stored >= palette_size)
    if past.any():
        raise AssetFormatError(f"Frame {index} uses colour {int(stored[past][0])}, and its table holds {palette_size}.")
    colours = np.zeros((256, RGBA_BYTES), dtype=np.uint8)
    colours[:palette_size, 0:3] = np.frombuffer(palette, dtype=np.uint8).reshape(palette_size, RGB_BYTES)
    colours[:, 3] = 255
    row_order = [_interlaced_row(row, frame_height) for row in range(frame_height)] if interlaced else list(range(frame_height))
    placed = region[row_order]
    placed[visible] = colours[stored[visible]]
    region[row_order] = placed
    snapshot = PixelImage(width, height, PixelLayout.RGBA, 8, canvas.tobytes())
    if dispose == GifDispose.RESTORE_TO_BACKGROUND:
        region[...] = 0
    elif before is not None:
        region[...] = before
    return AnimationFrame(snapshot, FrameDelay.from_centiseconds(control.delay_centiseconds))


def _interlaced_row(stored_row: int, height: int) -> int:
    """Interlaced rows arrive as four passes, from rows 0, 4, 2 and 1 in steps of 8, 8, 4 and 2."""
    for start, step in zip(INTERLACE_STARTS, INTERLACE_STEPS):
        rows_in_pass = (height - start + step - 1) // step
        if stored_row < rows_in_pass:
            return start + stored_row * step
        stored_row -= rows_in_pass
    raise ValueError("The stored row lies past the last pass.")


def _decode_lzw(codes: bytes, minimum_code_size: int, pixel_count: int, frame_index: int) -> bytes:
    """Expands GIF's LZW codes into palette indices and refuses data that ends early."""
    if not MIN_CODE_SIZE <= minimum_code_size <= MAX_CODE_SIZE:
        raise AssetFormatError(
            f"Frame {frame_index} has LZW minimum code size {minimum_code_size}, not {MIN_CODE_SIZE} to {MAX_CODE_SIZE}.")
    clear_code = 1 << minimum_code_size
    end_code = clear_code + 1
    prefix = [0] * MAX_CODES
    suffix = [0] * MAX_CODES
    output = bytearray(pixel_count)
    written = 0
    next_code = end_code + 1
    code_size = minimum_code_size + 1
    previous = -1
    first = 0
    bit_buffer = bit_count = position = 0
    while written < pixel_count:
        while bit_count < code_size and position < len(codes):
            bit_buffer |= codes[position] << bit_count
            position += 1
            bit_count += 8
        if bit_count < code_size:
            break
        code = bit_buffer & ((1 << code_size) - 1)
        bit_buffer >>= code_size
        bit_count -= code_size
        if code == clear_code:
            next_code = end_code + 1
            code_size = minimum_code_size + 1
            previous = -1
            continue
        if code == end_code:
            break
        if previous < 0:
            if code >= clear_code:
                raise AssetFormatError(f"Frame {frame_index} starts a code run with the table code {code}.")
            output[written] = code
            written += 1
            first = previous = code
            continue
        current = code
        stack = []
        if code > next_code or (code == next_code and next_code >= MAX_CODES):
            raise AssetFormatError(f"Frame {frame_index} uses LZW code {code} where the table ends at {next_code}.")
        if code == next_code:
            stack.append(first)
            code = previous
        while code >= clear_code:
            stack.append(suffix[code])
            code = prefix[code]
        first = code
        stack.append(code)
        while stack and written < pixel_count:
            output[written] = stack.pop()
            written += 1
        if next_code < MAX_CODES:
            prefix[next_code] = previous
            suffix[next_code] = first
            next_code += 1
            if next_code == 1 << code_size and code_size < MAX_CODE_BITS:
                code_size += 1
        previous = current
    if written < pixel_count:
        raise AssetFormatError(f"Frame {frame_index} has image data for {written} of its {pixel_count} pixels.")
    return bytes(output)
