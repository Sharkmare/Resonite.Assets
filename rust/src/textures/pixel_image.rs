use super::dds::{RgbaImage, CHANNELS};
use crate::error::{invalid_argument, Result};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PixelLayout {
    Gray = 1,
    GrayAlpha = 2,
    Rgb = 3,
    Rgba = 4,
}

impl PixelLayout {
    pub fn name(self) -> &'static str {
        match self {
            PixelLayout::Gray => "Gray",
            PixelLayout::GrayAlpha => "GrayAlpha",
            PixelLayout::Rgb => "Rgb",
            PixelLayout::Rgba => "Rgba",
        }
    }

    pub fn channels(self) -> usize {
        self as usize
    }
}

// Samples at their stored depth, 16-bit ones big-endian, so a row is the file's row unfiltered.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PixelImage {
    pub width: usize,
    pub height: usize,
    pub layout: PixelLayout,
    pub bit_depth: usize,
    pub samples: Vec<u8>,
}

impl PixelImage {
    pub fn new(
        width: usize,
        height: usize,
        layout: PixelLayout,
        bit_depth: usize,
    ) -> Result<PixelImage> {
        require_shape(width, height, bit_depth)?;
        let length = width * height * layout.channels() * (bit_depth / 8);
        PixelImage::from_samples(width, height, layout, bit_depth, vec![0; length])
    }

    pub fn from_samples(
        width: usize,
        height: usize,
        layout: PixelLayout,
        bit_depth: usize,
        samples: Vec<u8>,
    ) -> Result<PixelImage> {
        require_shape(width, height, bit_depth)?;
        let expected = width * height * layout.channels() * (bit_depth / 8);
        if samples.len() != expected {
            return Err(invalid_argument(format!(
                "{width}x{height} {} at {bit_depth} bits needs {expected} bytes, got {}.",
                layout.name(),
                samples.len()
            )));
        }
        Ok(PixelImage {
            width,
            height,
            layout,
            bit_depth,
            samples,
        })
    }

    pub fn channels(&self) -> usize {
        self.layout.channels()
    }

    pub fn bytes_per_sample(&self) -> usize {
        self.bit_depth / 8
    }

    pub fn stride(&self) -> usize {
        self.width * self.channels() * self.bytes_per_sample()
    }

    pub fn has_alpha(&self) -> bool {
        matches!(self.layout, PixelLayout::GrayAlpha | PixelLayout::Rgba)
    }

    pub fn max_sample(&self) -> u32 {
        (1 << self.bit_depth) - 1
    }

    pub fn sample(&self, x: usize, y: usize, channel: usize) -> u32 {
        self.at((y * self.width + x) * self.channels() + channel)
    }

    pub fn same_samples(&self, other: &PixelImage) -> bool {
        self == other
    }

    // Divides each sample by the maximum, so an 8-bit sample is exactly what Bgra8 reads back.
    pub fn to_rgba_image(&self) -> Result<RgbaImage> {
        let maximum = self.max_sample() as f32;
        let channels = self.channels();
        let mut pixels = vec![0.0_f32; self.width * self.height * CHANNELS];
        for (pixel, texel) in pixels.as_chunks_mut::<CHANNELS>().0.iter_mut().enumerate() {
            let source = pixel * channels;
            let first = self.at(source) as f32 / maximum;
            let mut alpha = 1.0_f32;
            let (red, green, blue) = match self.layout {
                PixelLayout::Gray => (first, first, first),
                PixelLayout::GrayAlpha => {
                    alpha = self.at(source + 1) as f32 / maximum;
                    (first, first, first)
                }
                PixelLayout::Rgb | PixelLayout::Rgba => {
                    if self.layout == PixelLayout::Rgba {
                        alpha = self.at(source + 3) as f32 / maximum;
                    }
                    (
                        first,
                        self.at(source + 1) as f32 / maximum,
                        self.at(source + 2) as f32 / maximum,
                    )
                }
            };
            texel.copy_from_slice(&[red, green, blue, alpha]);
        }
        RgbaImage::from_pixels(self.width, self.height, pixels)
    }

    // RGBA samples at 8 or 16 bits rounded to nearest, refusing any value outside 0 to 1.
    pub fn from_rgba_image(image: &RgbaImage, bit_depth: usize) -> Result<PixelImage> {
        let mut pixels = PixelImage::new(image.width, image.height, PixelLayout::Rgba, bit_depth)?;
        let maximum = pixels.max_sample() as f64;
        for (index, &value) in image.pixels.iter().enumerate() {
            if !(0.0..=1.0).contains(&value) {
                let texel = index / CHANNELS;
                return Err(invalid_argument(format!(
                    "Texel ({}, {}) channel {} is outside 0 to 1.",
                    texel % image.width,
                    texel / image.width,
                    index % CHANNELS
                )));
            }
            pixels.put(index, (value as f64 * maximum).round() as u32);
        }
        Ok(pixels)
    }

    // The samples as RGBA at the same depth, gray copied to red, green and blue, alpha at maximum.
    pub fn to_rgba(&self) -> Result<PixelImage> {
        if self.layout == PixelLayout::Rgba {
            return Ok(self.clone());
        }
        let mut rgba = PixelImage::new(self.width, self.height, PixelLayout::Rgba, self.bit_depth)?;
        let channels = self.channels();
        let maximum = self.max_sample();
        for pixel in 0..self.width * self.height {
            let source = pixel * channels;
            let (red, green, blue, alpha) = match self.layout {
                PixelLayout::Gray => {
                    let gray = self.at(source);
                    (gray, gray, gray, maximum)
                }
                PixelLayout::GrayAlpha => {
                    let gray = self.at(source);
                    (gray, gray, gray, self.at(source + 1))
                }
                _ => (
                    self.at(source),
                    self.at(source + 1),
                    self.at(source + 2),
                    maximum,
                ),
            };
            for (channel, value) in [red, green, blue, alpha].into_iter().enumerate() {
                rgba.put(pixel * 4 + channel, value);
            }
        }
        Ok(rgba)
    }

    fn at(&self, sample_index: usize) -> u32 {
        if self.bit_depth == 8 {
            self.samples[sample_index] as u32
        } else {
            (self.samples[sample_index * 2] as u32) << 8 | self.samples[sample_index * 2 + 1] as u32
        }
    }

    fn put(&mut self, sample_index: usize, value: u32) {
        if self.bit_depth == 8 {
            self.samples[sample_index] = value as u8;
        } else {
            self.samples[sample_index * 2] = (value >> 8) as u8;
            self.samples[sample_index * 2 + 1] = value as u8;
        }
    }
}

fn require_shape(width: usize, height: usize, bit_depth: usize) -> Result<()> {
    if width < 1 || height < 1 {
        return Err(invalid_argument(format!(
            "Size must be positive, got {width}x{height}."
        )));
    }
    if bit_depth != 8 && bit_depth != 16 {
        return Err(invalid_argument(format!(
            "Samples are 8 or 16 bits, got {bit_depth}."
        )));
    }
    Ok(())
}
