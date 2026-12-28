use flate2::Crc;

use super::pixel_image::{PixelImage, PixelLayout};
use crate::error::Result;

mod apng;
mod read;
mod write;

pub use apng::{
    is_animated, read_animated, read_animated_file, ApngBlend, ApngDispose, ApngFrameControl,
    ApngImage,
};
pub use read::{read, read_file};
pub use write::{write, write_file, PngCompression, PngFilterChoice, PngWriteOptions};

pub const SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];
const MAX_ICC_NAME_BYTES: usize = 79;

// First column, first row, column step and row step of each Adam7 pass.
const ADAM7: [(usize, usize, usize, usize); 7] = [
    (0, 0, 8, 8),
    (4, 0, 8, 8),
    (0, 4, 4, 8),
    (2, 0, 4, 4),
    (0, 2, 2, 4),
    (1, 0, 2, 2),
    (0, 1, 1, 2),
];

const fn chunk_type(name: &[u8; 4]) -> u32 {
    u32::from_be_bytes(*name)
}

const IHDR: u32 = chunk_type(b"IHDR");
const PLTE: u32 = chunk_type(b"PLTE");
const IDAT: u32 = chunk_type(b"IDAT");
const IEND: u32 = chunk_type(b"IEND");
const TRNS: u32 = chunk_type(b"tRNS");
const GAMA: u32 = chunk_type(b"gAMA");
const SRGB: u32 = chunk_type(b"sRGB");
const ICCP: u32 = chunk_type(b"iCCP");
const CGBI: u32 = chunk_type(b"CgBI");
const ACTL: u32 = chunk_type(b"acTL");
const FCTL: u32 = chunk_type(b"fcTL");
const FDAT: u32 = chunk_type(b"fdAT");

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PngColourType {
    Gray = 0,
    Rgb = 2,
    Palette = 3,
    GrayAlpha = 4,
    Rgba = 6,
}

impl PngColourType {
    pub fn name(self) -> &'static str {
        match self {
            PngColourType::Gray => "Gray",
            PngColourType::Rgb => "Rgb",
            PngColourType::Palette => "Palette",
            PngColourType::GrayAlpha => "GrayAlpha",
            PngColourType::Rgba => "Rgba",
        }
    }

    pub fn from_code(code: u8) -> Option<PngColourType> {
        [
            PngColourType::Gray,
            PngColourType::Rgb,
            PngColourType::Palette,
            PngColourType::GrayAlpha,
            PngColourType::Rgba,
        ]
        .into_iter()
        .find(|candidate| *candidate as u8 == code)
    }

    fn channels(self) -> usize {
        match self {
            PngColourType::Gray | PngColourType::Palette => 1,
            PngColourType::Rgb => 3,
            PngColourType::GrayAlpha => 2,
            PngColourType::Rgba => 4,
        }
    }

    fn allows_depth(self, bit_depth: usize) -> bool {
        match self {
            PngColourType::Gray => matches!(bit_depth, 1 | 2 | 4 | 8 | 16),
            PngColourType::Palette => matches!(bit_depth, 1 | 2 | 4 | 8),
            _ => matches!(bit_depth, 8 | 16),
        }
    }
}

// What the file said besides its samples, gamma, sRGB intent and ICC profile kept but never applied.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PngInfo {
    pub colour_type: PngColourType,
    pub bit_depth: usize,
    pub interlaced: bool,
    pub gamma: Option<u32>,
    pub srgb_intent: Option<u8>,
    pub icc_profile_name: Option<String>,
    pub icc_profile: Option<Vec<u8>>,
    // tRNS on a gray or RGB image: the one transparent colour as stored.
    pub transparent_colour: Option<Vec<u16>>,
    pub palette_size: usize,
    // Ancillary chunks the reader does not interpret, by name, in file order.
    pub skipped_chunks: Vec<String>,
    // Ancillary chunks dropped because they failed their CRC, by name, in file order.
    pub damaged_chunks: Vec<String>,
}

impl PngInfo {
    pub fn new(colour_type: PngColourType, bit_depth: usize) -> PngInfo {
        PngInfo {
            colour_type,
            bit_depth,
            interlaced: false,
            gamma: None,
            srgb_intent: None,
            icc_profile_name: None,
            icc_profile: None,
            transparent_colour: None,
            palette_size: 0,
            skipped_chunks: Vec::new(),
            damaged_chunks: Vec::new(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PngImage {
    pub pixels: PixelImage,
    pub info: PngInfo,
}

impl PngImage {
    // The colour key becomes alpha 0 and every other texel opaque, an image without a key unchanged.
    pub fn with_transparent_colour_as_alpha(&self) -> Result<PixelImage> {
        let Some(key) = &self.info.transparent_colour else {
            return Ok(self.pixels.clone());
        };
        let source = &self.pixels;
        let layout = if source.layout == PixelLayout::Gray {
            PixelLayout::GrayAlpha
        } else {
            PixelLayout::Rgba
        };
        let mut target = PixelImage::new(source.width, source.height, layout, source.bit_depth)?;
        let scale = if source.bit_depth == 8 && self.info.bit_depth < 8 {
            255 / ((1u32 << self.info.bit_depth) - 1)
        } else {
            1
        };
        let colour_channels = source.channels();
        let bytes_per_sample = source.bytes_per_sample();
        let source_bytes = colour_channels * bytes_per_sample;
        let target_bytes = source_bytes + bytes_per_sample;
        for pixel in 0..source.width * source.height {
            let source_offset = pixel * source_bytes;
            let target_offset = pixel * target_bytes;
            let mut matches = true;
            for (channel, &key_sample) in key.iter().enumerate().take(colour_channels) {
                let offset = source_offset + channel * bytes_per_sample;
                let value = if bytes_per_sample == 1 {
                    source.samples[offset] as u32
                } else {
                    (source.samples[offset] as u32) << 8 | source.samples[offset + 1] as u32
                };
                if value != key_sample as u32 * scale {
                    matches = false;
                }
            }
            target.samples[target_offset..target_offset + source_bytes]
                .copy_from_slice(&source.samples[source_offset..source_offset + source_bytes]);
            let alpha = if matches { 0 } else { 0xFF };
            for part in 0..bytes_per_sample {
                target.samples[target_offset + source_bytes + part] = alpha;
            }
        }
        Ok(target)
    }
}

pub fn is_png(bytes: &[u8]) -> bool {
    bytes.starts_with(&SIGNATURE)
}

fn chunk_name(chunk: u32) -> String {
    chunk
        .to_be_bytes()
        .iter()
        .map(|&letter| {
            if (b' '..=b'~').contains(&letter) {
                letter as char
            } else {
                '?'
            }
        })
        .collect()
}

fn crc_of(parts: &[&[u8]]) -> u32 {
    let mut crc = Crc::new();
    for part in parts {
        crc.update(part);
    }
    crc.sum()
}

fn be_u32(bytes: &[u8], at: usize) -> u32 {
    u32::from_be_bytes([bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]])
}

fn be_u16(bytes: &[u8], at: usize) -> u16 {
    u16::from_be_bytes([bytes[at], bytes[at + 1]])
}

#[derive(Clone, Copy)]
struct Header {
    width: usize,
    height: usize,
    bit_depth: usize,
    colour_type: PngColourType,
    interlaced: bool,
}

impl Header {
    fn bits_per_pixel(&self) -> usize {
        self.colour_type.channels() * self.bit_depth
    }

    // The byte distance the filters compare across: one pixel, or one byte below 8 bits a pixel.
    fn filter_step(&self) -> usize {
        (self.bits_per_pixel() / 8).max(1)
    }

    fn row_bytes(&self, width: usize) -> usize {
        (width * self.bits_per_pixel()).div_ceil(8)
    }

    fn passes(&self) -> Vec<(usize, usize, Option<usize>)> {
        if !self.interlaced {
            return vec![(self.width, self.height, None)];
        }
        let mut passes = Vec::new();
        for (pass, &(x, y, step_x, step_y)) in ADAM7.iter().enumerate() {
            let width = (self.width + step_x - 1).saturating_sub(x) / step_x;
            let height = (self.height + step_y - 1).saturating_sub(y) / step_y;
            if width > 0 && height > 0 {
                passes.push((width, height, Some(pass)));
            }
        }
        passes
    }

    fn raw_size(&self) -> u64 {
        self.passes()
            .iter()
            .map(|&(width, height, _)| height as u64 * (1 + self.row_bytes(width) as u64))
            .sum()
    }
}

#[inline]
fn paeth(left: u8, above: u8, upper_left: u8) -> u8 {
    let (left, above, upper_left) = (left as i32, above as i32, upper_left as i32);
    let distance_left = (above - upper_left).abs();
    let distance_above = (left - upper_left).abs();
    let distance_upper_left = (left + above - 2 * upper_left).abs();
    let mut prediction = left;
    let mut best = distance_left;
    if distance_above < best {
        prediction = above;
    }
    best = best.min(distance_above);
    if distance_upper_left < best {
        prediction = upper_left;
    }
    prediction as u8
}
