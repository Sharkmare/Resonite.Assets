use std::collections::BTreeMap;

use super::dds::{clamp, mip_sizes, DdsImage, DdsStorage, RgbaImage, CHANNELS};
use crate::error::{invalid_argument, Result};

// Sums follow the .NET reference's order and precision, so the three languages write the same bytes.

pub const LANCZOS_LOBES: f64 = 3.0;
pub const KAISER_HALF_WIDTH: f64 = 3.0;
pub const KAISER_ALPHA: f64 = 4.0;
pub const GAUSSIAN_SIGMA: f64 = 0.5;
pub const GAUSSIAN_HALF_WIDTH: f64 = 4.0 * GAUSSIAN_SIGMA;
const CUBIC_HALF_WIDTH: f64 = 2.0;
const COVERAGE_SCALE_SEARCH_STEPS: usize = 24;
const COVERAGE_SCALE_CEILING: f32 = 64.0;
const NORMAL_LENGTH_FLOOR: f64 = 1e-8;
const BESSEL_SERIES_TOLERANCE: f64 = 1e-17;

// The cubics are Mitchell-Netravali (B,C) = (0,1/2), (1/3,1/3), (1,0) (docs/formats/dds.md).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Default)]
pub enum MipFilter {
    #[default]
    Box,
    Linear,
    CatmullRom,
    Mitchell,
    BSpline,
    Gaussian,
    Kaiser,
    Lanczos,
    Nearest,
}

pub const FILTERS: [MipFilter; 9] = [
    MipFilter::Box,
    MipFilter::Linear,
    MipFilter::CatmullRom,
    MipFilter::Mitchell,
    MipFilter::BSpline,
    MipFilter::Gaussian,
    MipFilter::Kaiser,
    MipFilter::Lanczos,
    MipFilter::Nearest,
];

impl MipFilter {
    pub fn name(self) -> &'static str {
        match self {
            MipFilter::Box => "box",
            MipFilter::Linear => "linear",
            MipFilter::CatmullRom => "catmull-rom",
            MipFilter::Mitchell => "mitchell",
            MipFilter::BSpline => "b-spline",
            MipFilter::Gaussian => "gaussian",
            MipFilter::Kaiser => "kaiser",
            MipFilter::Lanczos => "lanczos",
            MipFilter::Nearest => "nearest",
        }
    }

    pub fn parse(name: &str) -> Result<MipFilter> {
        FILTERS
            .into_iter()
            .find(|filter| filter.name() == name)
            .ok_or_else(|| invalid_argument(format!("Unknown mip filter '{name}'.")))
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
pub enum EdgeMode {
    #[default]
    Wrap,
    Clamp,
}

// Srgb averages colour in linear light, Linear the stored values (masks, roughness, HDR).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
pub enum ColourSpace {
    #[default]
    Srgb,
    Linear,
}

#[derive(Clone, Debug, Default)]
pub struct ChainSettings {
    pub filter: MipFilter,
    pub level_filters: BTreeMap<usize, MipFilter>,
    pub edge: EdgeMode,
    pub colour_space: ColourSpace,
    pub normal_map: bool,
    pub alpha_cutoff: Option<f32>,
    pub supplied_levels: BTreeMap<usize, RgbaImage>,
}

impl ChainSettings {
    pub fn filter_for(&self, level: usize) -> MipFilter {
        self.level_filters
            .get(&level)
            .copied()
            .unwrap_or(self.filter)
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ResampleTap {
    pub source: usize,
    pub weight: f64,
}

// Math.Max(value, 0.0) for doubles: NaN stays NaN and both zeros become +0.
fn net_max_zero(value: f64) -> f64 {
    if value.is_nan() || value > 0.0 {
        value
    } else {
        0.0
    }
}

pub fn srgb_to_linear(encoded: f64) -> f64 {
    if encoded <= 0.04045 {
        encoded / 12.92
    } else {
        ((encoded + 0.055) / 1.055).powf(2.4)
    }
}

pub fn linear_to_srgb(linear: f64) -> f64 {
    let clipped = net_max_zero(linear);
    if clipped <= 0.0031308 {
        clipped * 12.92
    } else {
        1.055 * clipped.powf(1.0 / 2.4) - 0.055
    }
}

fn sinc(x: f64) -> f64 {
    if x == 0.0 {
        1.0
    } else {
        (std::f64::consts::PI * x).sin() / (std::f64::consts::PI * x)
    }
}

fn bessel_i0(x: f64) -> f64 {
    let (mut sum, mut term, half_squared) = (1.0, 1.0, x * x / 4.0);
    let mut k = 1.0f64;
    while term > BESSEL_SERIES_TOLERANCE * sum {
        term *= half_squared / (k * k);
        sum += term;
        k += 1.0;
    }
    sum
}

fn cubic(distance: f64, b: f64, c: f64) -> f64 {
    let x = distance.abs();
    if x < 1.0 {
        ((12.0 - 9.0 * b - 6.0 * c) * x * x * x
            + (-18.0 + 12.0 * b + 6.0 * c) * x * x
            + (6.0 - 2.0 * b))
            / 6.0
    } else if x < 2.0 {
        ((-b - 6.0 * c) * x * x * x
            + (6.0 * b + 30.0 * c) * x * x
            + (-12.0 * b - 48.0 * c) * x
            + (8.0 * b + 24.0 * c))
            / 6.0
    } else {
        0.0
    }
}

fn kernel(filter: MipFilter, distance: f64) -> f64 {
    match filter {
        MipFilter::Linear => (1.0 - distance.abs()).max(0.0),
        MipFilter::CatmullRom => cubic(distance, 0.0, 0.5),
        MipFilter::Mitchell => cubic(distance, 1.0 / 3.0, 1.0 / 3.0),
        MipFilter::BSpline => cubic(distance, 1.0, 0.0),
        MipFilter::Gaussian => {
            if distance.abs() >= GAUSSIAN_HALF_WIDTH {
                0.0
            } else {
                (-distance * distance / (2.0 * GAUSSIAN_SIGMA * GAUSSIAN_SIGMA)).exp()
            }
        }
        MipFilter::Lanczos => {
            let distance = distance.abs();
            if distance < LANCZOS_LOBES {
                sinc(distance) * sinc(distance / LANCZOS_LOBES)
            } else {
                0.0
            }
        }
        MipFilter::Kaiser => {
            if distance.abs() >= KAISER_HALF_WIDTH {
                return 0.0;
            }
            let ratio = distance / KAISER_HALF_WIDTH;
            let window = bessel_i0(KAISER_ALPHA * (1.0 - ratio * ratio).max(0.0).sqrt())
                / bessel_i0(KAISER_ALPHA);
            sinc(distance) * window
        }
        MipFilter::Box | MipFilter::Nearest => unreachable!("box and nearest have no kernel"),
    }
}

fn half_width(filter: MipFilter) -> f64 {
    match filter {
        MipFilter::Linear => 1.0,
        MipFilter::Gaussian => GAUSSIAN_HALF_WIDTH,
        MipFilter::Lanczos => LANCZOS_LOBES,
        MipFilter::Kaiser => KAISER_HALF_WIDTH,
        _ => CUBIC_HALF_WIDTH,
    }
}

fn edge_index(index: i64, length: usize, edge: EdgeMode) -> usize {
    let length = length as i64;
    match edge {
        EdgeMode::Wrap => index.rem_euclid(length) as usize,
        EdgeMode::Clamp => index.clamp(0, length - 1) as usize,
    }
}

// The normalised source taps of every target texel along one axis, in source order.
pub fn resample_taps(
    source_length: usize,
    target_length: usize,
    filter: MipFilter,
    edge: EdgeMode,
) -> Vec<Vec<ResampleTap>> {
    let scale = source_length as f64 / target_length as f64;
    (0..target_length)
        .map(|target| {
            let target = target as f64;
            if filter == MipFilter::Nearest {
                let source = (((target + 0.5) * scale) as usize).min(source_length - 1);
                return vec![ResampleTap {
                    source,
                    weight: 1.0,
                }];
            }
            let mut texels: Vec<(i64, f64)> = Vec::new();
            if filter == MipFilter::Box {
                let (start, end) = (target * scale, (target + 1.0) * scale);
                for texel in (start.floor() as i64)..(end.ceil() as i64) {
                    texels.push((
                        texel,
                        (texel as f64 + 1.0).min(end) - (texel as f64).max(start),
                    ));
                }
            } else {
                let stretch = scale.max(1.0);
                let support = half_width(filter) * stretch;
                let centre = (target + 0.5) * scale - 0.5;
                for texel in
                    ((centre - support).floor() as i64)..=((centre + support).ceil() as i64)
                {
                    texels.push((texel, kernel(filter, (texel as f64 - centre) / stretch)));
                }
            }
            texels.retain(|(_, weight)| *weight != 0.0);
            let mut total = 0.0;
            for (_, weight) in &texels {
                total += weight;
            }
            texels
                .iter()
                .map(|(texel, weight)| ResampleTap {
                    source: edge_index(*texel, source_length, edge),
                    weight: weight / total,
                })
                .collect()
        })
        .collect()
}

// Separable: columns first, then rows, each sum taken in tap order in f64.
pub fn resample(
    image: &RgbaImage,
    width: usize,
    height: usize,
    filter: MipFilter,
    edge: EdgeMode,
) -> RgbaImage {
    let vertical = resample_taps(image.height, height, filter, edge);
    let horizontal = resample_taps(image.width, width, filter, edge);
    let source_row = image.width * CHANNELS;
    let mut columns_done = vec![0.0f64; height * source_row];
    for (target_y, row) in columns_done.chunks_exact_mut(source_row).enumerate() {
        for tap in &vertical[target_y] {
            let source = &image.pixels[tap.source * source_row..(tap.source + 1) * source_row];
            for (sum, value) in row.iter_mut().zip(source) {
                *sum += tap.weight * f64::from(*value);
            }
        }
    }
    let mut pixels = vec![0.0f32; width * height * CHANNELS];
    for (target_y, row) in columns_done.chunks_exact(source_row).enumerate() {
        for (target_x, taps) in horizontal.iter().enumerate() {
            let mut sums = [0.0f64; CHANNELS];
            for tap in taps {
                for (channel, sum) in sums.iter_mut().enumerate() {
                    *sum += tap.weight * row[tap.source * CHANNELS + channel];
                }
            }
            let destination = (target_y * width + target_x) * CHANNELS;
            for (channel, sum) in sums.iter().enumerate() {
                pixels[destination + channel] = *sum as f32;
            }
        }
    }
    RgbaImage {
        width,
        height,
        pixels,
    }
}

pub fn alpha_coverage(alpha: &[f32], cutoff: f32) -> f64 {
    alpha.iter().filter(|value| **value >= cutoff).count() as f64 / alpha.len() as f64
}

pub fn alpha_channel(image: &RgbaImage) -> Vec<f32> {
    image
        .pixels
        .as_chunks::<CHANNELS>()
        .0
        .iter()
        .map(|texel| texel[3])
        .collect()
}

fn scaled_alpha(alpha: &[f32], scale: f32) -> Vec<f32> {
    alpha
        .iter()
        .map(|value| clamp(value * scale, 0.0, 1.0))
        .collect()
}

// Bisects an alpha scale so coverage at the cutoff matches the target (Castano's method).
pub fn preserve_coverage(alpha: &[f32], cutoff: f32, target_coverage: f64) -> Vec<f32> {
    let (mut low, mut high) = (0.0f32, COVERAGE_SCALE_CEILING);
    for _ in 0..COVERAGE_SCALE_SEARCH_STEPS {
        let middle = (low + high) / 2.0;
        if alpha_coverage(&scaled_alpha(alpha, middle), cutoff) < target_coverage {
            low = middle;
        } else {
            high = middle;
        }
    }
    let low_error = (alpha_coverage(&scaled_alpha(alpha, low), cutoff) - target_coverage).abs();
    let high_error = (alpha_coverage(&scaled_alpha(alpha, high), cutoff) - target_coverage).abs();
    scaled_alpha(alpha, if low_error <= high_error { low } else { high })
}

// Math.Min and Math.Max for floats: NaN wins, and -0 is below +0.
fn net_min(left: f32, right: f32) -> f32 {
    if left.is_nan() || right.is_nan() {
        f32::NAN
    } else if left < right || (left == right && left.is_sign_negative()) {
        left
    } else {
        right
    }
}

fn net_max(left: f32, right: f32) -> f32 {
    if left.is_nan() || right.is_nan() {
        f32::NAN
    } else if left > right || (left == right && left.is_sign_positive()) {
        left
    } else {
        right
    }
}

// Level 0 converted, once and only when a filter needs it, into the space the filter averages in.
struct PreparedSource<'a> {
    settings: &'a ChainSettings,
    level_zero: &'a RgbaImage,
    converted: Option<RgbaImage>,
    minimum: [f32; CHANNELS],
    maximum: [f32; CHANNELS],
    coverage: Option<f64>,
}

impl<'a> PreparedSource<'a> {
    fn new(level_zero: &'a RgbaImage, settings: &'a ChainSettings) -> PreparedSource<'a> {
        let mut minimum = [f32::INFINITY; CHANNELS];
        let mut maximum = [f32::NEG_INFINITY; CHANNELS];
        for texel in level_zero.pixels.as_chunks::<CHANNELS>().0 {
            for channel in 0..CHANNELS {
                minimum[channel] = net_min(minimum[channel], texel[channel]);
                maximum[channel] = net_max(maximum[channel], texel[channel]);
            }
        }
        let coverage = settings
            .alpha_cutoff
            .map(|cutoff| alpha_coverage(&alpha_channel(level_zero), cutoff));
        PreparedSource {
            settings,
            level_zero,
            converted: None,
            minimum,
            maximum,
            coverage,
        }
    }

    fn converted_source(&mut self) -> &RgbaImage {
        let (settings, level_zero) = (self.settings, self.level_zero);
        self.converted.get_or_insert_with(|| {
            let mut converted = level_zero.clone();
            for texel in converted.pixels.as_chunks_mut::<CHANNELS>().0 {
                for value in &mut texel[..3] {
                    if settings.normal_map {
                        *value = *value * 2.0 - 1.0;
                    } else if settings.colour_space == ColourSpace::Srgb {
                        *value = srgb_to_linear(f64::from(*value)) as f32;
                    }
                }
            }
            converted
        })
    }

    fn level(&mut self, width: usize, height: usize, filter: MipFilter) -> RgbaImage {
        // Nearest averages nothing, and a round trip through linear light would drift its exact values.
        let converts = filter != MipFilter::Nearest;
        let edge = self.settings.edge;
        let mut resampled = if converts {
            resample(self.converted_source(), width, height, filter, edge)
        } else {
            resample(self.level_zero, width, height, filter, edge)
        };
        let renormalises = converts && self.settings.normal_map;
        for texel in resampled.pixels.as_chunks_mut::<CHANNELS>().0 {
            if renormalises {
                let (mut x, mut y, mut z) = (
                    f64::from(texel[0]),
                    f64::from(texel[1]),
                    f64::from(texel[2]),
                );
                let length = (x * x + y * y + z * z).sqrt();
                if length > NORMAL_LENGTH_FLOOR {
                    (x, y, z) = (x / length, y / length, z / length);
                } else {
                    (x, y, z) = (0.0, 0.0, 1.0);
                }
                texel[0] = (x * 0.5 + 0.5) as f32;
                texel[1] = (y * 0.5 + 0.5) as f32;
                texel[2] = (z * 0.5 + 0.5) as f32;
            } else if converts && self.settings.colour_space == ColourSpace::Srgb {
                for value in &mut texel[..3] {
                    *value = linear_to_srgb(f64::from(*value)) as f32;
                }
            }
            // Negative lobes ring past level 0's range, but clamping would shorten a renormalised normal.
            let first_clamped = if renormalises { 3 } else { 0 };
            let limits = self.minimum.iter().zip(&self.maximum).skip(first_clamped);
            for (value, (low, high)) in texel[first_clamped..].iter_mut().zip(limits) {
                *value = clamp(*value, *low, *high);
            }
        }
        if let (Some(target), Some(cutoff)) = (self.coverage, self.settings.alpha_cutoff) {
            let kept = preserve_coverage(&alpha_channel(&resampled), cutoff, target);
            for (texel, alpha) in resampled
                .pixels
                .as_chunks_mut::<CHANNELS>()
                .0
                .iter_mut()
                .zip(kept)
            {
                texel[3] = alpha;
            }
        }
        resampled
    }
}

fn refuse_changed_values(
    level_zero: &RgbaImage,
    settings: &ChainSettings,
    level_count: usize,
) -> Result<()> {
    let filters: Vec<MipFilter> = (1..level_count)
        .filter(|index| !settings.supplied_levels.contains_key(index))
        .map(|index| settings.filter_for(index))
        .collect();
    if filters.is_empty() {
        return Ok(());
    }
    let decodes_srgb = !settings.normal_map
        && settings.colour_space == ColourSpace::Srgb
        && filters.iter().any(|&filter| filter != MipFilter::Nearest);
    let rings = filters.iter().any(|filter| {
        matches!(
            filter,
            MipFilter::CatmullRom | MipFilter::Mitchell | MipFilter::Kaiser | MipFilter::Lanczos
        )
    });
    for (index, &value) in level_zero.pixels.iter().enumerate() {
        let channel = index % CHANNELS;
        let reason = if decodes_srgb && channel < 3 && value < 0.0 {
            "negative colour has no sRGB value"
        } else if rings && value.is_infinite() {
            "this filter has negative weights, which make NaN of infinity"
        } else {
            continue;
        };
        let texel = index / CHANNELS;
        let shown = match value {
            f32::INFINITY => "infinity".to_owned(),
            f32::NEG_INFINITY => "-infinity".to_owned(),
            _ => value.to_string(),
        };
        return Err(invalid_argument(format!(
            "Level 0 texel ({}, {}) channel {} is {shown}: {reason}.",
            texel % level_zero.width,
            texel / level_zero.width,
            &"RGBA"[channel..=channel]
        )));
    }
    Ok(())
}

// Each level is resampled from level 0, so a supplied level changes only the level it names.
pub fn build(level_zero: &RgbaImage, settings: &ChainSettings) -> Result<Vec<RgbaImage>> {
    if let Some(cutoff) = settings.alpha_cutoff {
        if !(cutoff > 0.0 && cutoff < 1.0) {
            return Err(invalid_argument(format!(
                "Alpha cutoff {cutoff} must lie strictly between 0 and 1."
            )));
        }
    }
    let sizes = mip_sizes(level_zero.width, level_zero.height)?;
    let chain_name = format!("{}x{}", level_zero.width, level_zero.height);
    for (index, supplied) in &settings.supplied_levels {
        if *index == 0 {
            return Err(invalid_argument(
                "Level 0 is the source image; pass it as the source, not as a supplied level.",
            ));
        }
        let Some((width, height)) = sizes.get(*index) else {
            return Err(invalid_argument(format!(
                "Supplied level {index}: a {chain_name} chain has levels 0 to {}.",
                sizes.len() - 1
            )));
        };
        if supplied.width != *width || supplied.height != *height {
            return Err(invalid_argument(format!(
                "Supplied level {index} is {}x{}, level {index} of {chain_name} is {width}x{height}.",
                supplied.width, supplied.height
            )));
        }
    }
    for index in settings.level_filters.keys() {
        if *index == 0 {
            return Err(invalid_argument(
                "Level 0 is the source image; it has no filter.",
            ));
        }
        if *index >= sizes.len() {
            return Err(invalid_argument(format!(
                "Filter for level {index}: a {chain_name} chain has levels 0 to {}.",
                sizes.len() - 1
            )));
        }
    }
    refuse_changed_values(level_zero, settings, sizes.len())?;
    let mut source: Option<PreparedSource> = None;
    let mut chain = vec![level_zero.clone()];
    for (index, (width, height)) in sizes.iter().enumerate().skip(1) {
        if let Some(supplied) = settings.supplied_levels.get(&index) {
            chain.push(supplied.clone());
            continue;
        }
        let prepared = source.get_or_insert_with(|| PreparedSource::new(level_zero, settings));
        chain.push(prepared.level(*width, *height, settings.filter_for(index)));
    }
    Ok(chain)
}

// Uses the smallest storage that holds level 0 and the supplied levels exactly.
pub fn build_dds(
    level_zero: &RgbaImage,
    settings: &ChainSettings,
    requested: Option<DdsStorage>,
) -> Result<DdsImage> {
    let mut inputs = vec![level_zero];
    inputs.extend(settings.supplied_levels.values());
    let storage = DdsStorage::choose(&inputs, requested)?;
    let levels = build(level_zero, settings)?
        .iter()
        .map(|level| storage.quantize_image(level))
        .collect();
    Ok(DdsImage { storage, levels })
}
