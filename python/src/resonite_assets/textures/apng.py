from __future__ import annotations

import enum
import struct
from dataclasses import dataclass, replace
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from .animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from .pixel_image import PixelImage, PixelLayout
from .png_read import ANIMATION_CHUNK_NAMES, MAX_CHUNK_LENGTH, PngImage, PngInfo, _AnimationChunk, _Header, _parse_chunks, _reconstruct, is_png


ANIMATION_CONTROL_BYTES = 8
FRAME_CONTROL_BYTES = 26
SEQUENCE_NUMBER_BYTES = 4
IMPLICIT_DELAY_DENOMINATOR = 100


class ApngDispose(enum.IntEnum):
    NONE = 0
    BACKGROUND = 1
    PREVIOUS = 2


class ApngBlend(enum.IntEnum):
    SOURCE = 0
    OVER = 1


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
