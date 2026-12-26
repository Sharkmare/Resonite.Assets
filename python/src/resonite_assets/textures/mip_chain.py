from __future__ import annotations

import enum
import math
from dataclasses import dataclass, field

import numpy as np

from .dds import CHANNELS, DdsImage, DdsStorage, choose_storage, clamped, mip_sizes, quantize

# Every sum follows the .NET reference's order and precision so all three write the same bytes.

LANCZOS_LOBES = 3
KAISER_HALF_WIDTH = 3.0
KAISER_ALPHA = 4.0
GAUSSIAN_SIGMA = 0.5
GAUSSIAN_HALF_WIDTH = 4 * GAUSSIAN_SIGMA
CUBIC_HALF_WIDTH = 2.0
COVERAGE_SCALE_SEARCH_STEPS = 24
COVERAGE_SCALE_CEILING = np.float32(64)
NORMAL_LENGTH_FLOOR = 1e-8
BESSEL_SERIES_TOLERANCE = 1e-17


# The cubics are Mitchell-Netravali (B,C) = (0,1/2), (1/3,1/3), (1,0).
class MipFilter(enum.Enum):
    BOX = "box"
    LINEAR = "linear"
    CATMULL_ROM = "catmull-rom"
    MITCHELL = "mitchell"
    B_SPLINE = "b-spline"
    GAUSSIAN = "gaussian"
    KAISER = "kaiser"
    LANCZOS = "lanczos"
    NEAREST = "nearest"


class EdgeMode(enum.Enum):
    WRAP = "wrap"
    CLAMP = "clamp"


# SRGB averages colour in linear light, LINEAR the stored values (masks, roughness, HDR).
class ColourSpace(enum.Enum):
    SRGB = "srgb"
    LINEAR = "linear"


@dataclass
class ChainSettings:
    filter: MipFilter = MipFilter.BOX
    level_filters: dict[int, MipFilter] = field(default_factory=dict)
    edge: EdgeMode = EdgeMode.WRAP
    colour_space: ColourSpace = ColourSpace.SRGB
    normal_map: bool = False
    alpha_cutoff: float | None = None
    supplied_levels: dict[int, np.ndarray] = field(default_factory=dict)

    def filter_for(self, level: int) -> MipFilter:
        return self.level_filters.get(level, self.filter)


def srgb_to_linear(encoded: np.ndarray) -> np.ndarray:
    encoded = np.asarray(encoded, dtype=np.float64)
    return np.where(encoded <= 0.04045, encoded / 12.92, np.power((encoded + 0.055) / 1.055, 2.4))


def linear_to_srgb(linear: np.ndarray) -> np.ndarray:
    linear = np.asarray(linear, dtype=np.float64)
    # Math.Max(linear, 0.0): NaN stays NaN, and both zeros become +0.
    clipped = np.where(linear > 0.0, linear, np.where(np.isnan(linear), linear, 0.0))
    with np.errstate(invalid="ignore"):
        return np.where(clipped <= 0.0031308, clipped * 12.92, 1.055 * np.power(clipped, 1.0 / 2.4) - 0.055)


def _sinc(x: float) -> float:
    return 1.0 if x == 0.0 else math.sin(math.pi * x) / (math.pi * x)


def _bessel_i0(x: float) -> float:
    total, term, half_squared, k = 1.0, 1.0, x * x / 4.0, 1
    while term > BESSEL_SERIES_TOLERANCE * total:
        term *= half_squared / (float(k) * k)
        total += term
        k += 1
    return total


def _lanczos(distance: float) -> float:
    distance = abs(distance)
    return _sinc(distance) * _sinc(distance / LANCZOS_LOBES) if distance < LANCZOS_LOBES else 0.0


def _kaiser(distance: float) -> float:
    if abs(distance) >= KAISER_HALF_WIDTH:
        return 0.0
    ratio = distance / KAISER_HALF_WIDTH
    window = _bessel_i0(KAISER_ALPHA * math.sqrt(max(1.0 - ratio * ratio, 0.0))) / _bessel_i0(KAISER_ALPHA)
    return _sinc(distance) * window


def _tent(distance: float) -> float:
    return max(0.0, 1.0 - abs(distance))


def _gaussian(distance: float) -> float:
    return 0.0 if abs(distance) >= GAUSSIAN_HALF_WIDTH else math.exp(-distance * distance / (2 * GAUSSIAN_SIGMA * GAUSSIAN_SIGMA))


def _cubic(distance: float, b: float, c: float) -> float:
    x = abs(distance)
    if x < 1:
        return ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + (6 - 2 * b)) / 6
    if x < 2:
        return ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6
    return 0.0


_KERNELS = {
    MipFilter.LINEAR: (_tent, 1.0),
    MipFilter.CATMULL_ROM: (lambda distance: _cubic(distance, 0, 0.5), CUBIC_HALF_WIDTH),
    MipFilter.MITCHELL: (lambda distance: _cubic(distance, 1.0 / 3, 1.0 / 3), CUBIC_HALF_WIDTH),
    MipFilter.B_SPLINE: (lambda distance: _cubic(distance, 1, 0), CUBIC_HALF_WIDTH),
    MipFilter.GAUSSIAN: (_gaussian, GAUSSIAN_HALF_WIDTH),
    MipFilter.LANCZOS: (_lanczos, LANCZOS_LOBES),
    MipFilter.KAISER: (_kaiser, KAISER_HALF_WIDTH),
}


def _edge_index(index: int, length: int, edge: EdgeMode) -> int:
    return index % length if edge is EdgeMode.WRAP else min(max(index, 0), length - 1)


# The normalised (source, weight) taps of every target texel along one axis, in source order.
def resample_taps(source_length: int, target_length: int, mip_filter: MipFilter, edge: EdgeMode) -> list[list[tuple[int, float]]]:
    scale = source_length / target_length
    taps = []
    for target in range(target_length):
        if mip_filter is MipFilter.NEAREST:
            taps.append([(min(int((target + 0.5) * scale), source_length - 1), 1.0)])
            continue
        texels = []
        if mip_filter is MipFilter.BOX:
            start, end = target * scale, (target + 1) * scale
            for texel in range(math.floor(start), math.ceil(end)):
                texels.append((texel, min(texel + 1, end) - max(texel, start)))
        else:
            kernel, half_width = _KERNELS[mip_filter]
            stretch = max(scale, 1.0)
            support = half_width * stretch
            centre = (target + 0.5) * scale - 0.5
            for texel in range(math.floor(centre - support), math.ceil(centre + support) + 1):
                texels.append((texel, kernel((texel - centre) / stretch)))
        texels = [(texel, weight) for texel, weight in texels if weight != 0.0]
        total = 0.0
        for _, weight in texels:
            total += weight
        taps.append([(_edge_index(texel, source_length, edge), weight / total) for texel, weight in texels])
    return taps


def _padded(taps):
    # Rows shorter than the longest are zero padded, which is safe because no row is read past its count.
    longest = max(len(row) for row in taps)
    sources = np.zeros((len(taps), longest), dtype=np.int64)
    weights = np.zeros((len(taps), longest), dtype=np.float64)
    counts = np.array([len(row) for row in taps])
    for index, row in enumerate(taps):
        for position, (source, weight) in enumerate(row):
            sources[index, position], weights[index, position] = source, weight
    return sources, weights, counts


# Separable: columns first, then rows, each sum taken in tap order in float64.
def resample(pixels: np.ndarray, width: int, height: int, mip_filter: MipFilter, edge: EdgeMode) -> np.ndarray:
    source = np.asarray(pixels, dtype=np.float32)
    source_height, source_width = source.shape[:2]
    vertical = resample_taps(source_height, height, mip_filter, edge)
    horizontal = resample_taps(source_width, width, mip_filter, edge)
    columns_done = np.zeros((height, source_width, CHANNELS), dtype=np.float64)
    sources, weights, counts = _padded(vertical)
    for position in range(sources.shape[1]):
        rows = counts > position
        columns_done[rows] += weights[rows, position][:, None, None] * source[sources[rows, position]].astype(np.float64)
    result = np.zeros((height, width, CHANNELS), dtype=np.float64)
    sources, weights, counts = _padded(horizontal)
    for position in range(sources.shape[1]):
        columns = counts > position
        result[:, columns] += weights[columns, position][None, :, None] * columns_done[:, sources[columns, position]]
    return result.astype(np.float32)


def alpha_coverage(alpha: np.ndarray, cutoff: float) -> float:
    alpha = np.asarray(alpha, dtype=np.float32)
    return int(np.count_nonzero(alpha >= np.float32(cutoff))) / alpha.size


def _scaled_alpha(alpha: np.ndarray, scale: np.float32) -> np.ndarray:
    return clamped(alpha * scale, np.float32(0), np.float32(1))


# Castano's coverage method, bisecting an alpha scale until the share above the cutoff matches.
def preserve_coverage(alpha: np.ndarray, cutoff: float, target_coverage: float) -> np.ndarray:
    alpha = np.asarray(alpha, dtype=np.float32)
    low, high = np.float32(0), COVERAGE_SCALE_CEILING
    for _ in range(COVERAGE_SCALE_SEARCH_STEPS):
        middle = np.float32((low + high) / np.float32(2))
        if alpha_coverage(_scaled_alpha(alpha, middle), cutoff) < target_coverage:
            low = middle
        else:
            high = middle
    low_error = abs(alpha_coverage(_scaled_alpha(alpha, low), cutoff) - target_coverage)
    high_error = abs(alpha_coverage(_scaled_alpha(alpha, high), cutoff) - target_coverage)
    return _scaled_alpha(alpha, low if low_error <= high_error else high)


# Folded as Math.Min and Math.Max do, where a NaN wins and -0 is below +0.
def channel_extremes(pixels: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    flat = np.asarray(pixels, dtype=np.float32).reshape(-1, CHANNELS)
    zero = flat == 0
    negative_zero = (zero & np.signbit(flat)).any(axis=0)
    positive_zero = (zero & ~np.signbit(flat)).any(axis=0)
    minimum = flat.min(axis=0).astype(np.float32)
    maximum = flat.max(axis=0).astype(np.float32)
    minimum = np.where((minimum == 0) & negative_zero, np.float32(-0.0), minimum).astype(np.float32)
    maximum = np.where(maximum == 0, np.where(positive_zero, np.float32(0.0), np.float32(-0.0)), maximum).astype(np.float32)
    return minimum, maximum


class _PreparedSource:
    def __init__(self, level_zero: np.ndarray, settings: ChainSettings):
        self.settings = settings
        self.level_zero = level_zero
        self.converted = None
        self.minimum, self.maximum = channel_extremes(level_zero)
        self.coverage = alpha_coverage(level_zero[..., 3], settings.alpha_cutoff) if settings.alpha_cutoff is not None else None

    def _converted_source(self) -> np.ndarray:
        if self.converted is None:
            converted = self.level_zero.copy()
            colour = self.level_zero[..., :3]
            if self.settings.normal_map:
                converted[..., :3] = colour * np.float32(2) - np.float32(1)
            elif self.settings.colour_space is ColourSpace.SRGB:
                converted[..., :3] = srgb_to_linear(colour).astype(np.float32)
            self.converted = converted
        return self.converted

    def level(self, width: int, height: int, mip_filter: MipFilter) -> np.ndarray:
        # Nearest skips conversion, since a linear-light round trip would drift the exact values it keeps.
        converts = mip_filter is not MipFilter.NEAREST
        pixels = resample(self._converted_source() if converts else self.level_zero, width, height, mip_filter, self.settings.edge)
        first_clamped = 0
        if converts and self.settings.normal_map:
            vector = pixels[..., :3].astype(np.float64)
            length = np.sqrt(vector[..., 0] * vector[..., 0] + vector[..., 1] * vector[..., 1] + vector[..., 2] * vector[..., 2])
            long_enough = length > NORMAL_LENGTH_FLOOR
            with np.errstate(invalid="ignore", divide="ignore"):
                unit = np.where(long_enough[..., None], vector / length[..., None], np.array([0.0, 0.0, 1.0]))
            pixels[..., :3] = (unit * 0.5 + 0.5).astype(np.float32)
            first_clamped = 3
        elif converts and self.settings.colour_space is ColourSpace.SRGB:
            pixels[..., :3] = linear_to_srgb(pixels[..., :3]).astype(np.float32)
        # Negative-lobe kernels ring past level 0's range, so clamp to it, except a renormalised normal.
        pixels[..., first_clamped:] = clamped(pixels[..., first_clamped:], self.minimum[first_clamped:], self.maximum[first_clamped:])
        if self.coverage is not None:
            pixels[..., 3] = preserve_coverage(pixels[..., 3], self.settings.alpha_cutoff, self.coverage)
        return pixels


def _refuse_changed_values(level_zero: np.ndarray, settings: ChainSettings, level_count: int) -> None:
    filters = {settings.filter_for(index) for index in range(1, level_count) if index not in settings.supplied_levels}
    if not filters:
        return
    decodes_srgb = not settings.normal_map and settings.colour_space is ColourSpace.SRGB and bool(filters - {MipFilter.NEAREST})
    rings = bool(filters & {MipFilter.CATMULL_ROM, MipFilter.MITCHELL, MipFilter.KAISER, MipFilter.LANCZOS})
    colour = np.arange(CHANNELS) < 3
    rules = [
        (decodes_srgb, lambda: (level_zero < 0) & colour, "negative colour has no sRGB value"),
        (rings, lambda: np.isinf(level_zero), "this filter has negative weights, which make NaN of infinity"),
    ]
    offences = [(int(np.argmax(found)), order, reason)
                for order, (applies, find, reason) in enumerate(rules) if applies and (found := find()).any()]
    if not offences:
        return
    position, _, reason = min(offences)
    row, column, channel = np.unravel_index(position, level_zero.shape)
    value = level_zero[row, column, channel]
    shown = ("infinity" if value > 0 else "-infinity") if np.isinf(value) else np.format_float_positional(value, trim="-")
    raise ValueError(f"Level 0 texel ({column}, {row}) channel {'RGBA'[channel]} is {shown}: {reason}.")


# Each level is resampled from level 0, so a supplied level changes exactly the level it names.
def build(level_zero: np.ndarray, settings: ChainSettings | None = None) -> list[np.ndarray]:
    settings = settings or ChainSettings()
    level_zero = np.asarray(level_zero, dtype=np.float32)
    cutoff = settings.alpha_cutoff
    if cutoff is not None and not 0 < cutoff < 1:
        raise ValueError(f"Alpha cutoff {cutoff} must lie strictly between 0 and 1.")
    height, width = level_zero.shape[:2]
    sizes = mip_sizes(width, height)
    for index, supplied in settings.supplied_levels.items():
        if index == 0:
            raise ValueError("Level 0 is the source image; pass it as the source, not as a supplied level.")
        if not 0 < index < len(sizes):
            raise ValueError(f"Supplied level {index}: a {width}x{height} chain has levels 0 to {len(sizes) - 1}.")
        if np.shape(supplied) != (sizes[index][1], sizes[index][0], CHANNELS):
            raise ValueError(f"Supplied level {index} has shape {np.shape(supplied)}, level {index} of {width}x{height} is {sizes[index][0]}x{sizes[index][1]}.")
    for index in settings.level_filters:
        if index == 0:
            raise ValueError("Level 0 is the source image; it has no filter.")
        if not 0 < index < len(sizes):
            raise ValueError(f"Filter for level {index}: a {width}x{height} chain has levels 0 to {len(sizes) - 1}.")
    _refuse_changed_values(level_zero, settings, len(sizes))
    source = None
    chain = [level_zero]
    for index in range(1, len(sizes)):
        if index in settings.supplied_levels:
            chain.append(np.asarray(settings.supplied_levels[index], dtype=np.float32))
            continue
        source = source or _PreparedSource(level_zero, settings)
        chain.append(source.level(sizes[index][0], sizes[index][1], settings.filter_for(index)))
    return chain


# Each level rounded to the smallest storage holding level 0 and the supplied levels exactly.
def build_dds(level_zero: np.ndarray, settings: ChainSettings | None = None, requested: DdsStorage | None = None) -> DdsImage:
    settings = settings or ChainSettings()
    storage = choose_storage([level_zero, *settings.supplied_levels.values()], requested)
    return DdsImage(storage, [quantize(level, storage) for level in build(level_zero, settings)])
