from __future__ import annotations

import enum
import struct
from dataclasses import dataclass, replace
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import MAX_ARRAY_BYTES, PixelImage, PixelLayout
from .webp_lossless import _decode_lossless
from .webp_lossy import _decode_lossy, _read_uint24
from .webp_lossless import *
from .webp_lossy import *


RIFF_HEADER_BYTES = 12
CHUNK_HEADER_BYTES = 8
EXTENDED_HEADER_BYTES = 10
ANIMATION_HEADER_BYTES = 6
FRAME_HEADER_BYTES = 16
RGBA_BYTES = 4
ALPHA_FLAG = 0x10
ANIMATION_FLAG = 0x02
EXTENDED_SIZE_OFFSET = 4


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
    if canvas_width * canvas_height * RGBA_BYTES > MAX_ARRAY_BYTES:
        raise AssetFormatError(f"The canvas at byte {extended.start + EXTENDED_SIZE_OFFSET} is {canvas_width}x{canvas_height}, too large for one RGBA canvas.")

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
