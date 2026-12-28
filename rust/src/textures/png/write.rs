use std::io::Write;

use flate2::write::ZlibEncoder;
use flate2::Compression;

use super::super::pixel_image::{PixelImage, PixelLayout};
use super::*;
use crate::error::{invalid_argument, Result};

const IDAT_CHUNK_BYTES: usize = 1 << 18;
const FILTER_COUNT: usize = 5;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PngFilterChoice {
    Adaptive = -1,
    None = 0,
    Sub = 1,
    Up = 2,
    Average = 3,
    Paeth = 4,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PngCompression {
    Optimal,
    Fastest,
    NoCompression,
    SmallestSize,
}

impl PngCompression {
    fn level(self) -> Compression {
        match self {
            PngCompression::Optimal => Compression::new(6),
            PngCompression::Fastest => Compression::new(1),
            PngCompression::NoCompression => Compression::new(0),
            PngCompression::SmallestSize => Compression::new(9),
        }
    }
}

#[derive(Clone, Debug)]
pub struct PngWriteOptions {
    pub filter: PngFilterChoice,
    pub compression: PngCompression,
    // Adam7 writes seven passes so a viewer can show a coarse image early, at the cost of a larger file.
    pub interlaced: bool,
    // A tRNS colour is written only for a gray or RGB image at the depth it was read at.
    pub metadata: Option<PngInfo>,
}

impl Default for PngWriteOptions {
    fn default() -> Self {
        PngWriteOptions {
            filter: PngFilterChoice::Adaptive,
            compression: PngCompression::Optimal,
            interlaced: false,
            metadata: None,
        }
    }
}

pub fn write_file(
    path: impl AsRef<std::path::Path>,
    image: &PixelImage,
    options: &PngWriteOptions,
) -> Result<()> {
    std::fs::write(path, write(image, options)?)?;
    Ok(())
}

// Lossless: nothing is palettised or reduced in depth.
pub fn write(image: &PixelImage, options: &PngWriteOptions) -> Result<Vec<u8>> {
    let colour_type = match image.layout {
        PixelLayout::Gray => PngColourType::Gray,
        PixelLayout::GrayAlpha => PngColourType::GrayAlpha,
        PixelLayout::Rgb => PngColourType::Rgb,
        PixelLayout::Rgba => PngColourType::Rgba,
    };
    let mut output = SIGNATURE.to_vec();
    let mut header = [0u8; 13];
    header[..4].copy_from_slice(&(image.width as u32).to_be_bytes());
    header[4..8].copy_from_slice(&(image.height as u32).to_be_bytes());
    header[8] = image.bit_depth as u8;
    header[9] = colour_type as u8;
    header[12] = options.interlaced as u8;
    write_chunk(&mut output, IHDR, &header);

    if let Some(metadata) = &options.metadata {
        if let Some(profile) = &metadata.icc_profile {
            let name = metadata
                .icc_profile_name
                .as_deref()
                .unwrap_or("ICC profile");
            let chunk = icc_chunk(name, profile, options.compression)?;
            write_chunk(&mut output, ICCP, &chunk);
        }
        if let Some(intent) = metadata.srgb_intent {
            write_chunk(&mut output, SRGB, &[intent]);
        }
        if let Some(gamma) = metadata.gamma {
            write_chunk(&mut output, GAMA, &gamma.to_be_bytes());
        }
        if let Some(key) = &metadata.transparent_colour {
            let colour_layout = matches!(image.layout, PixelLayout::Gray | PixelLayout::Rgb);
            if metadata.bit_depth == image.bit_depth
                && key.len() == image.channels()
                && colour_layout
            {
                let value: Vec<u8> = key.iter().flat_map(|sample| sample.to_be_bytes()).collect();
                write_chunk(&mut output, TRNS, &value);
            }
        }
    }

    let compressed = deflate(image, options)?;
    for piece in compressed.chunks(IDAT_CHUNK_BYTES) {
        write_chunk(&mut output, IDAT, piece);
    }
    write_chunk(&mut output, IEND, &[]);
    Ok(output)
}

fn write_chunk(output: &mut Vec<u8>, kind: u32, data: &[u8]) {
    output.extend_from_slice(&(data.len() as u32).to_be_bytes());
    let type_bytes = kind.to_be_bytes();
    output.extend_from_slice(&type_bytes);
    output.extend_from_slice(data);
    output.extend_from_slice(&crc_of(&[&type_bytes, data]).to_be_bytes());
}

fn icc_chunk(name: &str, profile: &[u8], compression: PngCompression) -> Result<Vec<u8>> {
    let name_bytes: Vec<u8> = name
        .chars()
        .map(|letter| u8::try_from(letter as u32).unwrap_or(b'?'))
        .collect();
    if !(1..=MAX_ICC_NAME_BYTES).contains(&name_bytes.len()) {
        return Err(invalid_argument(format!(
            "An ICC profile name is 1 to 79 bytes, got {}.",
            name_bytes.len()
        )));
    }
    let mut chunk = name_bytes;
    chunk.extend_from_slice(&[0, 0]);
    let mut zlib = ZlibEncoder::new(chunk, compression.level());
    zlib.write_all(profile)?;
    Ok(zlib.finish()?)
}

fn deflate(image: &PixelImage, options: &PngWriteOptions) -> Result<Vec<u8>> {
    let step = image.channels() * image.bytes_per_sample();
    let mut zlib = ZlibEncoder::new(Vec::new(), options.compression.level());
    if !options.interlaced {
        write_rows(
            &mut zlib,
            &image.samples,
            image.width,
            image.height,
            step,
            options.filter,
        )?;
    } else {
        let header = Header {
            width: image.width,
            height: image.height,
            bit_depth: image.bit_depth,
            colour_type: PngColourType::Gray,
            interlaced: true,
        };
        let stride = image.stride();
        for (width, height, pass) in header.passes() {
            let (start_x, start_y, step_x, step_y) =
                ADAM7[pass.expect("interlaced passes are numbered")];
            let mut pass_samples = vec![0u8; width * height * step];
            for row in 0..height {
                let source_row = (start_y + row * step_y) * stride;
                for column in 0..width {
                    let from = source_row + (start_x + column * step_x) * step;
                    let to = (row * width + column) * step;
                    pass_samples[to..to + step].copy_from_slice(&image.samples[from..from + step]);
                }
            }
            write_rows(
                &mut zlib,
                &pass_samples,
                width,
                height,
                step,
                options.filter,
            )?;
        }
    }
    Ok(zlib.finish()?)
}

fn write_rows(
    zlib: &mut impl Write,
    samples: &[u8],
    width: usize,
    height: usize,
    step: usize,
    choice: PngFilterChoice,
) -> Result<()> {
    let stride = width * step;
    let mut candidates = vec![vec![0u8; 1 + stride]; FILTER_COUNT];
    for row in 0..height {
        let current = &samples[row * stride..(row + 1) * stride];
        let prior = if row == 0 {
            None
        } else {
            Some(&samples[(row - 1) * stride..row * stride])
        };
        let chosen = if choice == PngFilterChoice::Adaptive {
            let mut chosen = 0;
            let mut best = u64::MAX;
            for (filter, candidate) in candidates.iter_mut().enumerate() {
                apply_filter(filter, current, prior, step, &mut candidate[1..]);
                candidate[0] = filter as u8;
                let cost = signed_magnitude(&candidate[1..]);
                if cost < best {
                    best = cost;
                    chosen = filter;
                }
            }
            chosen
        } else {
            let filter = choice as usize;
            apply_filter(filter, current, prior, step, &mut candidates[filter][1..]);
            candidates[filter][0] = filter as u8;
            filter
        };
        zlib.write_all(&candidates[chosen])?;
    }
    Ok(())
}

fn signed_magnitude(filtered: &[u8]) -> u64 {
    filtered
        .iter()
        .map(|&value| {
            if value < 128 {
                value as u64
            } else {
                256 - value as u64
            }
        })
        .sum()
}

// The forward filters, each byte minus its prediction modulo 256, a missing row above read as zeros.
fn apply_filter(
    filter: usize,
    current: &[u8],
    prior: Option<&[u8]>,
    step: usize,
    target: &mut [u8],
) {
    for index in 0..current.len() {
        let left = if index >= step {
            current[index - step]
        } else {
            0
        };
        let above = prior.map_or(0, |row| row[index]);
        let upper_left = match prior {
            Some(row) if index >= step => row[index - step],
            _ => 0,
        };
        let prediction = match filter {
            0 => 0,
            1 => left,
            2 => above,
            3 => ((left as u32 + above as u32) >> 1) as u8,
            _ => paeth(left, above, upper_left),
        };
        target[index] = current[index].wrapping_sub(prediction);
    }
}
