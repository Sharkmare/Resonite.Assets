from __future__ import annotations

import enum
import math
from dataclasses import dataclass
from typing import Sequence

from .pixel_image import PixelImage

INT64_MAX = (1 << 63) - 1


class ImageFileFormat(enum.Enum):
    PNG = "png"
    JPEG = "jpeg"
    GIF = "gif"
    WEBP = "webp"


@dataclass(frozen=True)
class FrameDelay:
    """Exact, so frames timed in milliseconds, centiseconds or any fraction add up without drift."""

    numerator: int
    denominator: int

    def __post_init__(self) -> None:
        if self.numerator < 0:
            raise ValueError(f"A delay cannot be negative, got {self.numerator}.")
        if self.denominator <= 0:
            raise ValueError(f"A delay denominator must be positive, got {self.denominator}.")
        divisor = math.gcd(self.numerator, self.denominator)
        object.__setattr__(self, "numerator", self.numerator // divisor)
        object.__setattr__(self, "denominator", self.denominator // divisor)

    @staticmethod
    def zero() -> FrameDelay:
        return FrameDelay(0, 1)

    @staticmethod
    def from_milliseconds(milliseconds: int) -> FrameDelay:
        return FrameDelay(milliseconds, 1000)

    @staticmethod
    def from_centiseconds(centiseconds: int) -> FrameDelay:
        return FrameDelay(centiseconds, 100)

    @property
    def seconds(self) -> float:
        return float(self.numerator) / float(self.denominator)

    def __add__(self, other: FrameDelay) -> FrameDelay:
        denominator = self.denominator // math.gcd(self.denominator, other.denominator) * other.denominator
        numerator = self.numerator * (denominator // self.denominator) + other.numerator * (denominator // other.denominator)
        if denominator > INT64_MAX or numerator > INT64_MAX:
            raise OverflowError("The sum of the delays does not fit 64 bits.")
        return FrameDelay(numerator, denominator)

    def __str__(self) -> str:
        return f"{self.numerator} s" if self.denominator == 1 else f"{self.numerator}/{self.denominator} s"


@dataclass(frozen=True)
class AnimationFrame:
    canvas: PixelImage
    delay: FrameDelay


@dataclass(frozen=True)
class FrameTiming:
    index: int
    start: FrameDelay
    delay: FrameDelay


@dataclass(frozen=True)
class FrameTimingTable:
    frames: Sequence[FrameTiming]
    total: FrameDelay


class AnimatedImage:
    """Frames arrive composited onto the full canvas, so disposal and blending stay in the decoders."""

    def __init__(self, frames: Sequence[AnimationFrame], loop_count: int, source: ImageFileFormat, still_fallback: PixelImage | None = None) -> None:
        if len(frames) == 0:
            raise ValueError("An animated image has at least one frame.")
        if loop_count < 0:
            raise ValueError(f"The loop count cannot be negative, got {loop_count}.")
        first = frames[0].canvas
        for index in range(1, len(frames)):
            canvas = frames[index].canvas
            if (canvas.width, canvas.height, canvas.layout, canvas.bit_depth) != (first.width, first.height, first.layout, first.bit_depth):
                raise ValueError(
                    f"Frame {index} is {canvas.width}x{canvas.height} {canvas.layout.display_name} {canvas.bit_depth}-bit; "
                    f"frame 0 is {first.width}x{first.height} {first.layout.display_name} {first.bit_depth}-bit.")
        self.width = first.width
        self.height = first.height
        self.frames = list(frames)
        self.loop_count = loop_count
        self.source = source
        self.still_fallback = still_fallback

    def timing(self) -> FrameTimingTable:
        timings = []
        start = FrameDelay.zero()
        for index, frame in enumerate(self.frames):
            timings.append(FrameTiming(index, start, frame.delay))
            try:
                start = start + frame.delay
            except OverflowError:
                raise OverflowError(f"The delays do not fit 64 bits from frame {index}, "
                                    f"whose delay is {frame.delay.numerator}/{frame.delay.denominator}.") from None
        return FrameTimingTable(timings, start)
