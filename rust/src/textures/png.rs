use std::io::{Cursor, Read, Write};

use flate2::read::ZlibDecoder;
use flate2::write::ZlibEncoder;
use flate2::{Compression, Crc};

use super::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use super::image_file::ImageFileFormat;
use super::pixel_image::{PixelImage, PixelLayout};
use crate::error::{invalid_argument, invalid_data, not_supported, Error, Result};

pub const SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];
const CHUNK_HEADER_BYTES: usize = 8;
const CHUNK_CRC_BYTES: usize = 4;
const MAX_CHUNK_LENGTH: u32 = i32::MAX as u32;
const MAX_ICC_NAME_BYTES: usize = 79;
const MAX_ICC_PROFILE_BYTES: u64 = 64 << 20;
const MAX_DEFLATE_RATIO: u64 = 1032;
const ANIMATION_CONTROL_BYTES: usize = 8;
const FRAME_CONTROL_BYTES: usize = 26;
const SEQUENCE_NUMBER_BYTES: usize = 4;
const IMPLICIT_DELAY_DENOMINATOR: i64 = 100;
const IDAT_CHUNK_BYTES: usize = 1 << 18;
const FILTER_COUNT: usize = 5;
const DRAIN_BYTES: usize = 256;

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

// Bit 5 of a chunk name's first letter is clear (upper case) on a chunk a reader must understand.
fn is_critical(chunk: u32) -> bool {
    chunk & 0x2000_0000 == 0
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

#[derive(Clone, Copy)]
struct AnimationChunk {
    kind: u32,
    data_start: usize,
    length: usize,
    after_image_data: bool,
}

struct ParsedPng {
    header: Header,
    info: PngInfo,
    palette: Vec<u8>,
    palette_alpha: Option<Vec<u8>>,
    image_data: Vec<(usize, usize)>,
    animation_chunks: Vec<AnimationChunk>,
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<PngImage> {
    read(&std::fs::read(path)?)
}

// Like libpng, a damaged ancillary chunk is dropped and named in damaged_chunks, other damage refuses.
pub fn read(file: &[u8]) -> Result<PngImage> {
    let parsed = parse_chunks(file)?;
    let pixels = reconstruct(
        &parsed.header,
        file,
        &parsed.image_data,
        &parsed.palette,
        parsed.palette_alpha.as_deref(),
    )?;
    Ok(PngImage {
        pixels,
        info: parsed.info,
    })
}

struct ChunkScan {
    header: Option<Header>,
    palette: Vec<u8>,
    palette_alpha: Option<Vec<u8>>,
    transparent_colour: Option<Vec<u16>>,
    gamma: Option<u32>,
    srgb_intent: Option<u8>,
    icc: Option<(String, Vec<u8>)>,
    skipped: Vec<String>,
    damaged: Vec<String>,
    image_data: Vec<(usize, usize)>,
    animation_chunks: Vec<AnimationChunk>,
    palette_seen: bool,
    image_data_seen: bool,
    image_data_ended: bool,
}

fn parse_chunks(file: &[u8]) -> Result<ParsedPng> {
    if !is_png(file) {
        return Err(invalid_data(
            "Not a PNG file: the 8-byte signature does not match.",
        ));
    }
    let mut scan = ChunkScan {
        header: None,
        palette: Vec::new(),
        palette_alpha: None,
        transparent_colour: None,
        gamma: None,
        srgb_intent: None,
        icc: None,
        skipped: Vec::new(),
        damaged: Vec::new(),
        image_data: Vec::new(),
        animation_chunks: Vec::new(),
        palette_seen: false,
        image_data_seen: false,
        image_data_ended: false,
    };
    let mut position = SIGNATURE.len();
    let mut end_seen = false;
    while !end_seen {
        if file.len() - position < CHUNK_HEADER_BYTES + CHUNK_CRC_BYTES {
            return Err(invalid_data(format!(
                "The file ends at byte {} inside a chunk header; the IEND chunk is missing.",
                file.len()
            )));
        }
        let length = be_u32(file, position);
        let kind = be_u32(file, position + 4);
        let name = chunk_name(kind);
        if length > MAX_CHUNK_LENGTH {
            return Err(invalid_data(format!(
                "Chunk {name} at byte {position} claims {length} bytes, over the 2^31-1 limit."
            )));
        }
        let data_start = position + CHUNK_HEADER_BYTES;
        let length_bytes = length as usize;
        if file.len() - data_start < length_bytes + CHUNK_CRC_BYTES {
            return Err(invalid_data(format!(
                "Chunk {name} at byte {position} claims {length} bytes, past the end of the file."
            )));
        }
        let data = &file[data_start..data_start + length_bytes];
        let stored_crc = be_u32(file, data_start + length_bytes);
        let actual_crc = crc_of(&[&file[position + 4..position + 8], data]);
        let chunk_start = position;
        position = data_start + length_bytes + CHUNK_CRC_BYTES;
        if stored_crc != actual_crc {
            if scan.header.is_some() && !is_critical(kind) {
                scan.damaged.push(name);
                continue;
            }
            return Err(invalid_data(format!(
                "Chunk {name} at byte {chunk_start} fails its CRC: stored {stored_crc:08X}, computed {actual_crc:08X}."
            )));
        }
        if scan.header.is_none() && kind != IHDR {
            return Err(invalid_data(format!(
                "The first chunk is {name}; a PNG starts with IHDR."
            )));
        }
        if scan.image_data_seen && kind != IDAT {
            scan.image_data_ended = true;
        }
        end_seen = scan_chunk(&mut scan, kind, &name, data, data_start)?;
    }
    if !scan.image_data_seen {
        return Err(invalid_data("The file has no IDAT chunk."));
    }
    let header = scan.header.expect("IHDR was seen before any chunk");
    if header.colour_type == PngColourType::Palette && !scan.palette_seen {
        return Err(invalid_data("A palette image has no PLTE chunk."));
    }
    let info = PngInfo {
        colour_type: header.colour_type,
        bit_depth: header.bit_depth,
        interlaced: header.interlaced,
        gamma: scan.gamma,
        srgb_intent: scan.srgb_intent,
        icc_profile_name: scan.icc.as_ref().map(|(name, _)| name.clone()),
        icc_profile: scan.icc.map(|(_, profile)| profile),
        transparent_colour: scan.transparent_colour,
        palette_size: scan.palette.len() / 3,
        skipped_chunks: scan.skipped,
        damaged_chunks: scan.damaged,
    };
    Ok(ParsedPng {
        header,
        info,
        palette: scan.palette,
        palette_alpha: scan.palette_alpha,
        image_data: scan.image_data,
        animation_chunks: scan.animation_chunks,
    })
}

// Returns whether the chunk was IEND.
fn scan_chunk(
    scan: &mut ChunkScan,
    kind: u32,
    name: &str,
    data: &[u8],
    data_start: usize,
) -> Result<bool> {
    if kind == IHDR {
        if scan.header.is_some() {
            return Err(invalid_data("The file has a second IHDR chunk."));
        }
        scan.header = Some(parse_header(data)?);
        return Ok(false);
    }
    let header = scan.header.expect("IHDR was seen before any chunk");
    if kind == PLTE {
        scan_palette(scan, &header, data)?;
    } else if kind == IDAT {
        if scan.image_data_ended {
            return Err(invalid_data("The IDAT chunks are not consecutive."));
        }
        if header.colour_type == PngColourType::Palette && !scan.palette_seen {
            return Err(invalid_data(
                "A palette image has IDAT before its PLTE chunk.",
            ));
        }
        scan.image_data_seen = true;
        scan.image_data.push((data_start, data.len()));
    } else if kind == IEND {
        return Ok(true);
    } else if kind == CGBI {
        return Err(not_supported(
            "The file has a CgBI chunk: it is Apple's iPhone-optimised PNG variant (raw deflate, BGRA, premultiplied alpha), which is not PNG.",
        ));
    } else if kind == ACTL || kind == FCTL || kind == FDAT {
        scan.skipped.push(name.to_owned());
        scan.animation_chunks.push(AnimationChunk {
            kind,
            data_start,
            length: data.len(),
            after_image_data: scan.image_data_seen,
        });
    } else if is_critical(kind) {
        return Err(not_supported(format!(
            "The file has the critical chunk {name}, which this reader does not know."
        )));
    } else if scan.image_data_seen && (kind == TRNS || kind == GAMA || kind == SRGB || kind == ICCP)
    {
        scan.skipped.push(name.to_owned());
    } else if kind == TRNS {
        scan_transparency(scan, &header, data)?;
    } else if kind == GAMA {
        if data.len() != 4 {
            return Err(invalid_data(format!(
                "gAMA holds {} bytes, not 4.",
                data.len()
            )));
        }
        scan.gamma = Some(be_u32(data, 0));
    } else if kind == SRGB {
        if data.len() != 1 {
            return Err(invalid_data(format!(
                "sRGB holds {} bytes, not 1.",
                data.len()
            )));
        }
        scan.srgb_intent = Some(data[0]);
    } else if kind == ICCP {
        scan.icc = Some(parse_icc(data)?);
    } else {
        scan.skipped.push(name.to_owned());
    }
    Ok(false)
}

fn scan_palette(scan: &mut ChunkScan, header: &Header, data: &[u8]) -> Result<()> {
    if scan.palette_seen {
        return Err(invalid_data("The file has a second PLTE chunk."));
    }
    if scan.image_data_seen {
        return Err(invalid_data("PLTE comes after IDAT."));
    }
    if matches!(
        header.colour_type,
        PngColourType::Gray | PngColourType::GrayAlpha
    ) {
        return Err(invalid_data(format!(
            "A {} image cannot have a PLTE chunk.",
            header.colour_type.name()
        )));
    }
    let entries = data.len() / 3;
    if !data.len().is_multiple_of(3) || !(1..=256).contains(&entries) {
        return Err(invalid_data(format!(
            "PLTE holds {} bytes; it needs 1 to 256 RGB entries.",
            data.len()
        )));
    }
    if header.colour_type == PngColourType::Palette && entries > 1 << header.bit_depth {
        return Err(invalid_data(format!(
            "PLTE holds {entries} entries, more than {}-bit indices reach.",
            header.bit_depth
        )));
    }
    scan.palette = data.to_vec();
    scan.palette_seen = true;
    Ok(())
}

fn scan_transparency(scan: &mut ChunkScan, header: &Header, data: &[u8]) -> Result<()> {
    if scan.palette_alpha.is_some() || scan.transparent_colour.is_some() {
        return Err(invalid_data("The file has a second tRNS chunk."));
    }
    match header.colour_type {
        PngColourType::Palette => {
            if !scan.palette_seen {
                return Err(invalid_data("tRNS comes before PLTE."));
            }
            if data.len() > scan.palette.len() / 3 {
                return Err(invalid_data(format!(
                    "tRNS holds {} alpha values for a {}-entry palette.",
                    data.len(),
                    scan.palette.len() / 3
                )));
            }
            scan.palette_alpha = Some(data.to_vec());
        }
        PngColourType::Gray | PngColourType::Rgb => {
            let samples = if header.colour_type == PngColourType::Gray {
                1
            } else {
                3
            };
            if data.len() != samples * 2 {
                return Err(invalid_data(format!(
                    "tRNS on a {} image holds {} bytes, not {}.",
                    header.colour_type.name(),
                    samples * 2,
                    data.len()
                )));
            }
            let mut colour = Vec::with_capacity(samples);
            for sample in 0..samples {
                let value = be_u16(data, sample * 2);
                if value as u32 >= 1 << header.bit_depth {
                    return Err(invalid_data(format!(
                        "tRNS colour sample {value} does not fit {} bits.",
                        header.bit_depth
                    )));
                }
                colour.push(value);
            }
            scan.transparent_colour = Some(colour);
        }
        _ => {
            return Err(invalid_data(format!(
                "A {} image already has alpha and cannot have tRNS.",
                header.colour_type.name()
            )));
        }
    }
    Ok(())
}

fn parse_header(data: &[u8]) -> Result<Header> {
    if data.len() != 13 {
        return Err(invalid_data(format!(
            "IHDR holds {} bytes, not 13.",
            data.len()
        )));
    }
    let width = be_u32(data, 0);
    let height = be_u32(data, 4);
    let bit_depth = data[8] as usize;
    let code = data[9];
    if width == 0 || height == 0 || width > i32::MAX as u32 || height > i32::MAX as u32 {
        return Err(invalid_data(format!(
            "IHDR gives the size {width}x{height}; each side is 1 to 2^31-1."
        )));
    }
    let Some(colour_type) = PngColourType::from_code(code) else {
        return Err(invalid_data(format!(
            "IHDR gives colour type {code}, which PNG does not define."
        )));
    };
    if !colour_type.allows_depth(bit_depth) {
        return Err(invalid_data(format!(
            "IHDR gives bit depth {bit_depth}, which colour type {} does not allow.",
            colour_type.name()
        )));
    }
    if data[10] != 0 {
        return Err(invalid_data(format!(
            "IHDR gives compression method {}; PNG defines only 0.",
            data[10]
        )));
    }
    if data[11] != 0 {
        return Err(invalid_data(format!(
            "IHDR gives filter method {}; PNG defines only 0.",
            data[11]
        )));
    }
    if data[12] > 1 {
        return Err(invalid_data(format!(
            "IHDR gives interlace method {}; PNG defines 0 and 1.",
            data[12]
        )));
    }
    let output_channels = if colour_type == PngColourType::Palette {
        4
    } else {
        colour_type.channels()
    };
    let output_bytes =
        width as u64 * height as u64 * output_channels as u64 * if bit_depth == 16 { 2 } else { 1 };
    if output_bytes > super::MAX_ARRAY_BYTES {
        return Err(invalid_data(format!(
            "A {width}x{height} image does not fit in one array."
        )));
    }
    Ok(Header {
        width: width as usize,
        height: height as usize,
        bit_depth,
        colour_type,
        interlaced: data[12] == 1,
    })
}

fn parse_icc(data: &[u8]) -> Result<(String, Vec<u8>)> {
    let terminator = data.iter().position(|&byte| byte == 0);
    let Some(terminator) = terminator.filter(|&at| (1..=MAX_ICC_NAME_BYTES).contains(&at)) else {
        return Err(invalid_data("iCCP has no profile name of 1 to 79 bytes."));
    };
    if terminator + 2 > data.len() {
        return Err(invalid_data("iCCP ends after its name."));
    }
    if data[terminator + 1] != 0 {
        return Err(invalid_data(format!(
            "iCCP gives compression method {}; PNG defines only 0.",
            data[terminator + 1]
        )));
    }
    let name: String = data[..terminator]
        .iter()
        .map(|&byte| byte as char)
        .collect();
    let mut profile = Vec::new();
    ZlibDecoder::new(&data[terminator + 2..])
        .take(MAX_ICC_PROFILE_BYTES + 1)
        .read_to_end(&mut profile)
        .map_err(|error| invalid_data(error.to_string()))?;
    if profile.len() as u64 > MAX_ICC_PROFILE_BYTES {
        return Err(invalid_data(format!(
            "The iCCP profile inflates past {MAX_ICC_PROFILE_BYTES} bytes."
        )));
    }
    Ok((name, profile))
}

fn palette_table(palette: &[u8], palette_alpha: Option<&[u8]>, pixel_bytes: usize) -> Vec<u8> {
    let mut table = vec![0u8; 256 * pixel_bytes];
    for entry in 0..palette.len() / 3 {
        let target = entry * pixel_bytes;
        table[target..target + 3].copy_from_slice(&palette[entry * 3..entry * 3 + 3]);
        if pixel_bytes == 4 {
            table[target + 3] = palette_alpha
                .and_then(|alpha| alpha.get(entry).copied())
                .unwrap_or(0xFF);
        }
    }
    table
}

// Reads to the zlib stream's end so its Adler-32 is checked, ignoring trailing data as libpng does.
fn reconstruct(
    header: &Header,
    file: &[u8],
    ranges: &[(usize, usize)],
    palette: &[u8],
    palette_alpha: Option<&[u8]>,
) -> Result<PixelImage> {
    let layout = match header.colour_type {
        PngColourType::Gray => PixelLayout::Gray,
        PngColourType::GrayAlpha => PixelLayout::GrayAlpha,
        PngColourType::Rgb => PixelLayout::Rgb,
        PngColourType::Rgba => PixelLayout::Rgba,
        PngColourType::Palette => {
            if palette_alpha.is_some() {
                PixelLayout::Rgba
            } else {
                PixelLayout::Rgb
            }
        }
    };
    let compressed_bytes: u64 = ranges.iter().map(|&(_, length)| length as u64).sum();
    let pixel_bits = header.width as u64 * header.height as u64 * header.bits_per_pixel() as u64;
    if compressed_bytes * MAX_DEFLATE_RATIO < pixel_bits / 8 {
        return Err(invalid_data(format!(
            "The IDAT data is {compressed_bytes} bytes, too few to fill a {}x{} image.",
            header.width, header.height
        )));
    }
    let mut image = PixelImage::new(
        header.width,
        header.height,
        layout,
        if header.bit_depth == 16 { 16 } else { 8 },
    )?;
    let pixel_bytes = image.channels() * image.bytes_per_sample();
    let table = if header.colour_type == PngColourType::Palette {
        palette_table(palette, palette_alpha, pixel_bytes)
    } else {
        Vec::new()
    };
    let palette_entries = palette.len() / 3;
    let filter_step = header.filter_step();
    let stride = image.stride();

    let compressed: Vec<u8> = ranges
        .iter()
        .flat_map(|&(start, length)| file[start..start + length].iter().copied())
        .collect();
    let mut zlib = ZlibDecoder::new(Cursor::new(compressed));
    let too_short = || {
        invalid_data(format!(
            "The IDAT data inflates to fewer than the {} bytes the image needs.",
            header.raw_size()
        ))
    };
    let widest_row = header.row_bytes(header.width);
    let mut current_row = vec![0u8; widest_row];
    let mut prior_row = vec![0u8; widest_row];
    let mut pass_row = if header.interlaced {
        vec![0u8; header.width * pixel_bytes]
    } else {
        Vec::new()
    };
    let mut inflated: u64 = 0;
    for (width, height, pass) in header.passes() {
        let row_bytes = header.row_bytes(width);
        for row in 0..height {
            let mut filter = [0u8; 1];
            read_inflated(&mut zlib, &mut filter, &too_short)?;
            read_inflated(&mut zlib, &mut current_row[..row_bytes], &too_short)?;
            let prior = if row == 0 {
                None
            } else {
                Some(&prior_row[..row_bytes])
            };
            unfilter(
                filter[0],
                &mut current_row[..row_bytes],
                prior,
                filter_step,
                inflated,
            )?;
            inflated += 1 + row_bytes as u64;
            match pass {
                None => expand_row(
                    header,
                    &current_row[..row_bytes],
                    width,
                    &mut image.samples[row * stride..(row + 1) * stride],
                    &table,
                    palette_entries,
                    pixel_bytes,
                )?,
                Some(pass) => {
                    let (start_x, start_y, step_x, step_y) = ADAM7[pass];
                    expand_row(
                        header,
                        &current_row[..row_bytes],
                        width,
                        &mut pass_row,
                        &table,
                        palette_entries,
                        pixel_bytes,
                    )?;
                    let mut target = (start_y + row * step_y) * stride + start_x * pixel_bytes;
                    for column in 0..width {
                        image.samples[target..target + pixel_bytes]
                            .copy_from_slice(&pass_row[column * pixel_bytes..][..pixel_bytes]);
                        target += step_x * pixel_bytes;
                    }
                }
            }
            std::mem::swap(&mut current_row, &mut prior_row);
        }
    }
    let mut drain = [0u8; DRAIN_BYTES];
    loop {
        match zlib.read(&mut drain) {
            Ok(0) => break,
            Ok(_) => {}
            Err(error) => return Err(invalid_data(error.to_string())),
        }
    }
    Ok(image)
}

fn read_inflated(
    zlib: &mut impl Read,
    target: &mut [u8],
    too_short: &impl Fn() -> Error,
) -> Result<()> {
    zlib.read_exact(target).map_err(|error| {
        if error.kind() == std::io::ErrorKind::UnexpectedEof {
            too_short()
        } else {
            invalid_data(error.to_string())
        }
    })
}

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

fn unfilter(
    filter: u8,
    current: &mut [u8],
    prior: Option<&[u8]>,
    step: usize,
    offset: u64,
) -> Result<()> {
    let length = current.len();
    let above = |index: usize| prior.map_or(0u8, |row| row[index]);
    match filter {
        0 => {}
        1 => {
            for index in step..length {
                current[index] = current[index].wrapping_add(current[index - step]);
            }
        }
        2 => {
            if let Some(row) = prior {
                for index in 0..length {
                    current[index] = current[index].wrapping_add(row[index]);
                }
            }
        }
        3 => {
            for index in 0..length {
                let left = if index >= step {
                    current[index - step]
                } else {
                    0
                };
                let average = (left as u32 + above(index) as u32) >> 1;
                current[index] = current[index].wrapping_add(average as u8);
            }
        }
        4 => {
            for index in 0..length {
                let left = if index >= step {
                    current[index - step]
                } else {
                    0
                };
                let upper_left = if index >= step {
                    above(index - step)
                } else {
                    0
                };
                let prediction = paeth(left, above(index), upper_left);
                current[index] = current[index].wrapping_add(prediction);
            }
        }
        _ => {
            return Err(invalid_data(format!(
                "The row at byte {offset} of the inflated data has filter type {filter}; PNG defines 0 to 4."
            )));
        }
    }
    Ok(())
}

fn expand_row(
    header: &Header,
    source: &[u8],
    width: usize,
    target: &mut [u8],
    palette_table: &[u8],
    palette_entries: usize,
    pixel_bytes: usize,
) -> Result<()> {
    let depth = header.bit_depth;
    if header.colour_type != PngColourType::Palette && depth >= 8 {
        target[..width * pixel_bytes].copy_from_slice(&source[..width * pixel_bytes]);
        return Ok(());
    }
    let mask = (1usize << depth) - 1;
    let pixels_per_byte = 8 / depth;
    let packed_value = |column: usize| {
        (source[column / pixels_per_byte] as usize >> (8 - depth * (column % pixels_per_byte + 1)))
            & mask
    };
    if header.colour_type == PngColourType::Palette {
        for column in 0..width {
            let index = if depth == 8 {
                source[column] as usize
            } else {
                packed_value(column)
            };
            if index >= palette_entries {
                return Err(invalid_data(format!(
                    "A pixel uses palette index {index}; the palette has {palette_entries} entries."
                )));
            }
            target[column * pixel_bytes..(column + 1) * pixel_bytes]
                .copy_from_slice(&palette_table[index * pixel_bytes..(index + 1) * pixel_bytes]);
        }
        return Ok(());
    }
    let scale = 255 / mask;
    for (column, slot) in target.iter_mut().enumerate().take(width) {
        *slot = (packed_value(column) * scale) as u8;
    }
    Ok(())
}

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

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ApngDispose {
    None = 0,
    Background = 1,
    Previous = 2,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ApngBlend {
    Source = 0,
    Over = 1,
}

// One fcTL as stored, so a zero delay denominator is still 0 here.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ApngFrameControl {
    pub x: usize,
    pub y: usize,
    pub width: usize,
    pub height: usize,
    pub delay_numerator: u16,
    pub delay_denominator: u16,
    pub dispose: ApngDispose,
    pub blend: ApngBlend,
}

#[derive(Clone, Debug)]
pub struct ApngImage {
    pub animation: AnimatedImage,
    pub info: PngInfo,
    pub controls: Vec<ApngFrameControl>,
    pub declared_plays: u32,
}

pub fn is_animated(file: &[u8]) -> Result<bool> {
    if !is_png(file) {
        return Ok(false);
    }
    Ok(parse_chunks(file)?
        .animation_chunks
        .iter()
        .any(|chunk| chunk.kind == ACTL && !chunk.after_image_data))
}

pub fn read_animated_file(path: impl AsRef<std::path::Path>) -> Result<ApngImage> {
    read_animated(&std::fs::read(path)?)
}

struct ApngFrameData {
    control: ApngFrameControl,
    data: Vec<(usize, usize)>,
}

// Every frame is the full canvas at the file's bit depth, as RGBA.
pub fn read_animated(file: &[u8]) -> Result<ApngImage> {
    let parsed = parse_chunks(file)?;
    if let Some(damaged) = parsed
        .info
        .damaged_chunks
        .iter()
        .find(|name| matches!(name.as_str(), "acTL" | "fcTL" | "fdAT"))
    {
        return Err(invalid_data(format!(
            "The animation chunk {damaged} fails its CRC, so the frames cannot be trusted."
        )));
    }
    let chunks = &parsed.animation_chunks;
    let controls: Vec<&AnimationChunk> = chunks.iter().filter(|chunk| chunk.kind == ACTL).collect();
    if controls.is_empty() || controls[0].after_image_data {
        return Err(invalid_data(
            "The file has no acTL chunk before its image data, so it is a still PNG; read it with png::read.",
        ));
    }
    if controls.len() > 1 {
        return Err(invalid_data("The file has a second acTL chunk."));
    }
    let control = chunk_data(file, controls[0]);
    if control.len() != ANIMATION_CONTROL_BYTES {
        return Err(invalid_data(format!(
            "acTL holds {} bytes, not {ANIMATION_CONTROL_BYTES}.",
            control.len()
        )));
    }
    let declared_frames = be_u32(control, 0);
    let declared_plays = be_u32(control, 4);
    if declared_frames == 0 {
        return Err(invalid_data("acTL declares 0 frames."));
    }
    if declared_plays > i32::MAX as u32 {
        return Err(invalid_data(format!(
            "acTL declares {declared_plays} plays."
        )));
    }

    let header = parsed.header;
    let mut frames: Vec<ApngFrameData> = Vec::new();
    let mut default_image_is_frame = false;
    let mut expected_sequence = 0u32;
    for chunk in chunks {
        if chunk.kind == ACTL {
            continue;
        }
        let data = chunk_data(file, chunk);
        let name = chunk_name(chunk.kind);
        if data.len() < SEQUENCE_NUMBER_BYTES {
            return Err(invalid_data(format!(
                "{name} holds {} bytes, too few for its sequence number.",
                data.len()
            )));
        }
        let sequence = be_u32(data, 0);
        if sequence != expected_sequence {
            return Err(invalid_data(format!(
                "{name} has sequence number {sequence} where {expected_sequence} comes next."
            )));
        }
        expected_sequence += 1;
        if chunk.kind == FCTL {
            let frame_control = parse_frame_control(data, &header, frames.len())?;
            if !chunk.after_image_data {
                if !frames.is_empty() {
                    return Err(invalid_data("Two fcTL chunks come before the image data."));
                }
                if frame_control.x != 0
                    || frame_control.y != 0
                    || frame_control.width != header.width
                    || frame_control.height != header.height
                {
                    return Err(invalid_data(format!(
                        "The fcTL of the default image gives {}x{} at ({}, {}); it must cover the whole {}x{} image.",
                        frame_control.width,
                        frame_control.height,
                        frame_control.x,
                        frame_control.y,
                        header.width,
                        header.height
                    )));
                }
                default_image_is_frame = true;
                frames.push(ApngFrameData {
                    control: frame_control,
                    data: parsed.image_data.clone(),
                });
            } else {
                frames.push(ApngFrameData {
                    control: frame_control,
                    data: Vec::new(),
                });
            }
        } else {
            if !chunk.after_image_data {
                return Err(invalid_data("An fdAT chunk comes before the image data."));
            }
            if frames.is_empty() {
                return Err(invalid_data("An fdAT chunk comes before any fcTL."));
            }
            if default_image_is_frame && frames.len() == 1 {
                return Err(invalid_data(
                    "An fdAT chunk adds to the default image, which IDAT already holds.",
                ));
            }
            frames.last_mut().expect("a frame exists").data.push((
                chunk.data_start + SEQUENCE_NUMBER_BYTES,
                chunk.length - SEQUENCE_NUMBER_BYTES,
            ));
        }
    }
    if frames.len() != declared_frames as usize {
        return Err(invalid_data(format!(
            "acTL declares {declared_frames} frames; the file has {}.",
            frames.len()
        )));
    }
    for (index, frame) in frames.iter().enumerate() {
        if frame.data.is_empty() {
            return Err(invalid_data(format!("Frame {index} has no image data.")));
        }
    }

    let mut canvas = Canvas::new(
        header.width,
        header.height,
        if header.bit_depth == 16 { 16 } else { 8 },
    )?;
    let mut animation_frames = Vec::with_capacity(frames.len());
    for frame in &frames {
        let control = frame.control;
        let frame_header = Header {
            width: control.width,
            height: control.height,
            ..header
        };
        let decoded = reconstruct(
            &frame_header,
            file,
            &frame.data,
            &parsed.palette,
            parsed.palette_alpha.as_deref(),
        )?;
        let keyed = PngImage {
            pixels: decoded,
            info: parsed.info.clone(),
        };
        let pixels = keyed.with_transparent_colour_as_alpha()?.to_rgba()?;
        let before =
            (control.dispose == ApngDispose::Previous).then(|| canvas.copy_region(&control));
        canvas.draw(&pixels, &control);
        animation_frames.push(AnimationFrame {
            canvas: canvas.snapshot()?,
            delay: frame_delay(&control)?,
        });
        if control.dispose == ApngDispose::Background {
            canvas.clear(&control);
        } else if let Some(before) = before {
            canvas.restore(&control, &before);
        }
    }

    let fallback = if default_image_is_frame {
        None
    } else {
        Some(reconstruct(
            &header,
            file,
            &parsed.image_data,
            &parsed.palette,
            parsed.palette_alpha.as_deref(),
        )?)
    };
    let animation = AnimatedImage::new(
        animation_frames,
        declared_plays,
        ImageFileFormat::Png,
        fallback,
    )?;
    Ok(ApngImage {
        animation,
        info: parsed.info,
        controls: frames.iter().map(|frame| frame.control).collect(),
        declared_plays,
    })
}

fn chunk_data<'a>(file: &'a [u8], chunk: &AnimationChunk) -> &'a [u8] {
    &file[chunk.data_start..chunk.data_start + chunk.length]
}

fn frame_delay(control: &ApngFrameControl) -> Result<FrameDelay> {
    let denominator = if control.delay_denominator == 0 {
        IMPLICIT_DELAY_DENOMINATOR
    } else {
        control.delay_denominator as i64
    };
    FrameDelay::new(control.delay_numerator as i64, denominator)
}

fn parse_frame_control(data: &[u8], header: &Header, index: usize) -> Result<ApngFrameControl> {
    if data.len() != FRAME_CONTROL_BYTES {
        return Err(invalid_data(format!(
            "The fcTL of frame {index} holds {} bytes, not {FRAME_CONTROL_BYTES}.",
            data.len()
        )));
    }
    let width = be_u32(data, 4) as u64;
    let height = be_u32(data, 8) as u64;
    let x = be_u32(data, 12) as u64;
    let y = be_u32(data, 16) as u64;
    if width == 0
        || height == 0
        || x + width > header.width as u64
        || y + height > header.height as u64
    {
        return Err(invalid_data(format!(
            "Frame {index} is {width}x{height} at ({x}, {y}), outside the {}x{} image.",
            header.width, header.height
        )));
    }
    let dispose = match data[24] {
        0 => ApngDispose::None,
        1 => ApngDispose::Background,
        2 => ApngDispose::Previous,
        other => {
            return Err(invalid_data(format!(
                "Frame {index} has dispose operation {other}; APNG defines 0 to 2."
            )));
        }
    };
    let blend = match data[25] {
        0 => ApngBlend::Source,
        1 => ApngBlend::Over,
        other => {
            return Err(invalid_data(format!(
                "Frame {index} has blend operation {other}; APNG defines 0 and 1."
            )));
        }
    };
    Ok(ApngFrameControl {
        x: x as usize,
        y: y as usize,
        width: width as usize,
        height: height as usize,
        delay_numerator: be_u16(data, 20),
        delay_denominator: be_u16(data, 22),
        dispose,
        blend,
    })
}

// The output buffer, transparent black until the first frame is drawn.
struct Canvas {
    image: PixelImage,
}

impl Canvas {
    fn new(width: usize, height: usize, bit_depth: usize) -> Result<Canvas> {
        Ok(Canvas {
            image: PixelImage::new(width, height, PixelLayout::Rgba, bit_depth)?,
        })
    }

    fn pixel_bytes(&self) -> usize {
        4 * self.image.bytes_per_sample()
    }

    fn offset(&self, x: usize, y: usize) -> usize {
        (y * self.image.width + x) * self.pixel_bytes()
    }

    fn snapshot(&self) -> Result<PixelImage> {
        Ok(self.image.clone())
    }

    fn copy_region(&self, region: &ApngFrameControl) -> Vec<u8> {
        let row_bytes = region.width * self.pixel_bytes();
        let mut copy = Vec::with_capacity(row_bytes * region.height);
        for row in 0..region.height {
            let at = self.offset(region.x, region.y + row);
            copy.extend_from_slice(&self.image.samples[at..at + row_bytes]);
        }
        copy
    }

    fn restore(&mut self, region: &ApngFrameControl, copy: &[u8]) {
        let row_bytes = region.width * self.pixel_bytes();
        for row in 0..region.height {
            let at = self.offset(region.x, region.y + row);
            self.image.samples[at..at + row_bytes]
                .copy_from_slice(&copy[row * row_bytes..(row + 1) * row_bytes]);
        }
    }

    fn clear(&mut self, region: &ApngFrameControl) {
        let row_bytes = region.width * self.pixel_bytes();
        for row in 0..region.height {
            let at = self.offset(region.x, region.y + row);
            self.image.samples[at..at + row_bytes].fill(0);
        }
    }

    fn read_sample(&self, samples: &[u8], pixel: usize, channel: usize) -> i64 {
        if self.image.bit_depth == 8 {
            samples[pixel + channel] as i64
        } else {
            (samples[pixel + channel * 2] as i64) << 8 | samples[pixel + channel * 2 + 1] as i64
        }
    }

    fn write_sample(&mut self, pixel: usize, channel: usize, value: i64) {
        if self.image.bit_depth == 8 {
            self.image.samples[pixel + channel] = value as u8;
        } else {
            self.image.samples[pixel + channel * 2] = (value >> 8) as u8;
            self.image.samples[pixel + channel * 2 + 1] = value as u8;
        }
    }

    fn draw(&mut self, frame: &PixelImage, region: &ApngFrameControl) {
        let pixel_bytes = self.pixel_bytes();
        let row_bytes = region.width * pixel_bytes;
        if region.blend == ApngBlend::Source {
            for row in 0..region.height {
                let at = self.offset(region.x, region.y + row);
                self.image.samples[at..at + row_bytes]
                    .copy_from_slice(&frame.samples[row * row_bytes..(row + 1) * row_bytes]);
            }
            return;
        }
        let maximum = self.image.max_sample() as i64;
        for row in 0..region.height {
            for column in 0..region.width {
                let from = (row * region.width + column) * pixel_bytes;
                let to = self.offset(region.x + column, region.y + row);
                let source: Vec<i64> = (0..4)
                    .map(|channel| self.read_sample(&frame.samples, from, channel))
                    .collect();
                let target: Vec<i64> = (0..4)
                    .map(|channel| self.read_sample(&self.image.samples, to, channel))
                    .collect();
                let source_alpha = source[3];
                if source_alpha == 0 {
                    continue;
                }
                if source_alpha == maximum {
                    self.image.samples[to..to + pixel_bytes]
                        .copy_from_slice(&frame.samples[from..from + pixel_bytes]);
                    continue;
                }
                // Scaling by max squared keeps the blend in integers so it rounds to nearest once.
                let target_weight = target[3] * (maximum - source_alpha);
                let alpha_scaled = source_alpha * maximum + target_weight;
                for channel in 0..3 {
                    let numerator =
                        source[channel] * source_alpha * maximum + target[channel] * target_weight;
                    self.write_sample(
                        to,
                        channel,
                        (2 * numerator + alpha_scaled) / (2 * alpha_scaled),
                    );
                }
                self.write_sample(to, 3, (2 * alpha_scaled + maximum) / (2 * maximum));
            }
        }
    }
}
