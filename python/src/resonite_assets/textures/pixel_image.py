from __future__ import annotations

import enum

import numpy as np

RGBA_CHANNELS = 4
ALLOWED_BIT_DEPTHS = (8, 16)


class UnsupportedImageError(NotImplementedError):
    """An image feature this library reads no further than naming it."""


class PixelLayout(enum.IntEnum):
    GRAY = 1
    GRAY_ALPHA = 2
    RGB = 3
    RGBA = 4

    @property
    def display_name(self) -> str:
        return _DISPLAY_NAMES[self]

    @property
    def json_name(self) -> str:
        return _JSON_NAMES[self]


_DISPLAY_NAMES = {PixelLayout.GRAY: "Gray", PixelLayout.GRAY_ALPHA: "GrayAlpha", PixelLayout.RGB: "Rgb", PixelLayout.RGBA: "Rgba"}
_JSON_NAMES = {PixelLayout.GRAY: "gray", PixelLayout.GRAY_ALPHA: "gray-alpha", PixelLayout.RGB: "rgb", PixelLayout.RGBA: "rgba"}


class RgbaImage:
    """Top row first, four float32 values a texel: 0 to 1 for 8-bit data, raw for floats."""

    CHANNELS = RGBA_CHANNELS

    def __init__(self, width: int, height: int, pixels=None) -> None:
        if width < 1 or height < 1:
            raise ValueError(f"Size must be positive, got {width}x{height}.")
        expected = width * height * RGBA_CHANNELS
        if pixels is None:
            pixels = np.zeros(expected, dtype=np.float32)
        else:
            pixels = np.asarray(pixels, dtype=np.float32).reshape(-1)
        if pixels.size != expected:
            raise ValueError(f"{width}x{height} RGBA needs {expected} values, got {pixels.size}.")
        self.width = width
        self.height = height
        self.pixels = pixels

    def offset(self, x: int, y: int) -> int:
        return (y * self.width + x) * RGBA_CHANNELS

    def __getitem__(self, position: tuple[int, int, int]) -> float:
        x, y, channel = position
        return float(self.pixels[self.offset(x, y) + channel])

    def __setitem__(self, position: tuple[int, int, int], value: float) -> None:
        x, y, channel = position
        self.pixels[self.offset(x, y) + channel] = value

    def clone(self) -> RgbaImage:
        return RgbaImage(self.width, self.height, self.pixels.copy())

    def same_values(self, other: RgbaImage) -> bool:
        return self.width == other.width and self.height == other.height and self.pixels.tobytes() == other.pixels.tobytes()


class PixelImage:
    """Samples at their stored depth, 16-bit ones big-endian, so a row is the file's row unfiltered."""

    def __init__(self, width: int, height: int, layout: PixelLayout, bit_depth: int, samples: bytes | bytearray | None = None) -> None:
        if width < 1 or height < 1:
            raise ValueError(f"Size must be positive, got {width}x{height}.")
        if bit_depth not in ALLOWED_BIT_DEPTHS:
            raise ValueError(f"Samples are 8 or 16 bits, got {bit_depth}.")
        try:
            layout = PixelLayout(layout)
        except ValueError:
            raise ValueError(f"Unknown layout {layout}.") from None
        expected = width * height * int(layout) * (bit_depth // 8)
        if samples is None:
            samples = bytearray(expected)
        elif not isinstance(samples, bytearray):
            samples = bytearray(samples)
        if len(samples) != expected:
            raise ValueError(f"{width}x{height} {layout.display_name} at {bit_depth} bits needs {expected} bytes, got {len(samples)}.")
        self.width = width
        self.height = height
        self.layout = layout
        self.bit_depth = bit_depth
        self.samples = samples

    @property
    def channels(self) -> int:
        return int(self.layout)

    @property
    def bytes_per_sample(self) -> int:
        return self.bit_depth // 8

    @property
    def stride(self) -> int:
        return self.width * self.channels * self.bytes_per_sample

    @property
    def has_alpha(self) -> bool:
        return self.layout in (PixelLayout.GRAY_ALPHA, PixelLayout.RGBA)

    @property
    def max_sample(self) -> int:
        return (1 << self.bit_depth) - 1

    def sample(self, x: int, y: int, channel: int) -> int:
        index = (y * self.width + x) * self.channels + channel
        if self.bit_depth == 8:
            return self.samples[index]
        return self.samples[index * 2] << 8 | self.samples[index * 2 + 1]

    def same_samples(self, other: PixelImage) -> bool:
        return (self.width == other.width and self.height == other.height and self.layout == other.layout
                and self.bit_depth == other.bit_depth and self.samples == other.samples)

    def sample_array(self) -> np.ndarray:
        """Every sample as an integer array shaped (pixels, channels)."""
        if self.bit_depth == 8:
            flat = np.frombuffer(self.samples, dtype=np.uint8)
        else:
            flat = np.frombuffer(self.samples, dtype=">u2")
        return flat.reshape(self.width * self.height, self.channels).astype(np.int64)

    @staticmethod
    def from_sample_array(width: int, height: int, layout: PixelLayout, bit_depth: int, values: np.ndarray) -> PixelImage:
        dtype = np.uint8 if bit_depth == 8 else ">u2"
        return PixelImage(width, height, layout, bit_depth, values.astype(dtype).tobytes())

    def to_rgba_image(self) -> RgbaImage:
        """A float holds every 16-bit sample exactly, so this loses nothing."""
        scale = np.float32(1) / np.float32(self.max_sample)
        values = self.sample_array().astype(np.float32) * scale
        count = self.width * self.height
        texels = np.ones((count, RGBA_CHANNELS), dtype=np.float32)
        if self.layout in (PixelLayout.GRAY, PixelLayout.GRAY_ALPHA):
            texels[:, 0:3] = values[:, 0:1]
            if self.layout == PixelLayout.GRAY_ALPHA:
                texels[:, 3] = values[:, 1]
        else:
            texels[:, 0:3] = values[:, 0:3]
            if self.layout == PixelLayout.RGBA:
                texels[:, 3] = values[:, 3]
        return RgbaImage(self.width, self.height, texels.reshape(-1))

    @staticmethod
    def from_rgba_image(image: RgbaImage, bit_depth: int) -> PixelImage:
        """RGBA samples at 8 or 16 bits rounded to nearest, refusing any value outside 0 to 1."""
        pixels = PixelImage(image.width, image.height, PixelLayout.RGBA, bit_depth)
        values = image.pixels
        inside = (values >= 0) & (values <= 1)
        if not inside.all():
            index = int(np.argmin(inside))
            texel = index // RGBA_CHANNELS
            raise ValueError(f"Texel ({texel % image.width}, {texel // image.width}) channel {index % RGBA_CHANNELS} is outside 0 to 1.")
        scaled = values.astype(np.float64) * pixels.max_sample
        rounded = np.floor(scaled + 0.5).astype(np.int64)
        return PixelImage.from_sample_array(image.width, image.height, PixelLayout.RGBA, bit_depth, rounded.reshape(-1, RGBA_CHANNELS))

    def to_rgba(self) -> PixelImage:
        """The samples as RGBA at the same depth, gray copied to red, green and blue, missing alpha at maximum."""
        if self.layout == PixelLayout.RGBA:
            return self
        values = self.sample_array()
        count = self.width * self.height
        rgba = np.full((count, RGBA_CHANNELS), self.max_sample, dtype=np.int64)
        if self.layout in (PixelLayout.GRAY, PixelLayout.GRAY_ALPHA):
            rgba[:, 0:3] = values[:, 0:1]
            if self.layout == PixelLayout.GRAY_ALPHA:
                rgba[:, 3] = values[:, 1]
        else:
            rgba[:, 0:3] = values[:, 0:3]
        return PixelImage.from_sample_array(self.width, self.height, PixelLayout.RGBA, self.bit_depth, rgba)
