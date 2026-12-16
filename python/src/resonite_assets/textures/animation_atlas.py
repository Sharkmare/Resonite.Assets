from __future__ import annotations

from dataclasses import dataclass

import numpy as np

from ..animations import Animation, DiscreteTrack
from ..values import ElementType
from .animated_image import AnimatedImage, FrameTiming, FrameTimingTable
from .pixel_image import PixelImage

ENGINE_MAX_SIDE = 16384
DEFAULT_FRAME_PROPERTY = "Frame"


class AtlasTooLargeError(ValueError):
    """The smallest grid still exceeds the texture limit, so nothing was scaled or split."""

    def __init__(self, frames: int, frame_width: int, frame_height: int, columns: int, rows: int, max_side: int) -> None:
        super().__init__(
            f"{frames} frames of {frame_width}x{frame_height} need at least a {columns}x{rows} grid, "
            f"{columns * frame_width}x{rows * frame_height} pixels, and the texture limit is {max_side} on each side. "
            "Nothing was scaled or split.")
        self.frames = frames
        self.frame_width = frame_width
        self.frame_height = frame_height
        self.columns = columns
        self.rows = rows
        self.max_side = max_side


@dataclass(frozen=True)
class AtlasStep:
    """From position seconds on, the frame is frame."""

    position: float
    frame: int


@dataclass
class AnimationAtlas:
    """Frames run row-major from the top-left cell, the order UVAtlasAnimator counts in."""

    image: PixelImage
    columns: int
    rows: int
    frame_width: int
    frame_height: int
    timing: FrameTimingTable
    loop_count: int

    @property
    def frame_count(self) -> int:
        return len(self.timing.frames)

    @staticmethod
    def pack(animation: AnimatedImage, max_side: int = ENGINE_MAX_SIDE) -> AnimationAtlas:
        if max_side < 1:
            raise ValueError(f"The side limit must be at least 1, got {max_side}.")
        frames = len(animation.frames)
        frame_width, frame_height = animation.width, animation.height
        grid = _smallest_grid(frames, frame_width, frame_height, max_side)
        if grid is None:
            columns, rows = _smallest_grid(frames, frame_width, frame_height, None)
            raise AtlasTooLargeError(frames, frame_width, frame_height, columns, rows, max_side)
        columns, rows = grid
        first = animation.frames[0].canvas
        pixel_bytes = first.channels * first.bytes_per_sample
        atlas = np.zeros((rows * frame_height, columns * frame_width, pixel_bytes), dtype=np.uint8)
        for index, frame in enumerate(animation.frames):
            cell = np.frombuffer(frame.canvas.samples, dtype=np.uint8).reshape(frame_height, frame_width, pixel_bytes)
            left, top = index % columns * frame_width, index // columns * frame_height
            atlas[top:top + frame_height, left:left + frame_width] = cell
        image = PixelImage(columns * frame_width, rows * frame_height, first.layout, first.bit_depth, atlas.tobytes())
        return AnimationAtlas(image, columns, rows, frame_width, frame_height, animation.timing(), animation.loop_count)

    def gradient_steps(self) -> list[AtlasStep]:
        """Steps at each frame's start, skipping zero-delay frames, which are never on screen."""
        return [AtlasStep(_float32(frame.start.seconds), frame.index) for frame in self._shown()]

    def animx_clip(self, name: str, node: str, property_name: str = DEFAULT_FRAME_PROPERTY) -> Animation:
        """A discrete int track keyed at each shown frame's start, for UVAtlasAnimator.Frame."""
        track = DiscreteTrack(ElementType.INT, node, property_name)
        for frame in self._shown():
            track.insert(_float32(frame.start.seconds), frame.index)
        clip = Animation(name=name, global_duration=_float32(self.timing.total.seconds))
        clip.tracks.append(track)
        return clip

    def _shown(self) -> list[FrameTiming]:
        return [frame for frame in self.timing.frames if frame.delay.numerator != 0]


def _float32(value: float) -> float:
    return float(np.float32(value))


def _smallest_grid(frames: int, frame_width: int, frame_height: int, max_side: int | None) -> tuple[int, int] | None:
    """The grid with the shortest longer side, then the fewest empty cells."""
    best = None
    best_side = best_empty = None
    for columns in range(1, frames + 1):
        rows = (frames + columns - 1) // columns
        width, height = columns * frame_width, rows * frame_height
        if max_side is not None and (width > max_side or height > max_side):
            continue
        side, empty = max(width, height), columns * rows - frames
        if best is not None and (side > best_side or (side == best_side and empty >= best_empty)):
            continue
        best, best_side, best_empty = (columns, rows), side, empty
    return best
