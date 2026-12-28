use std::io::{Cursor, Read};

use flate2::read::ZlibDecoder;

use super::super::pixel_image::{PixelImage, PixelLayout};
use super::*;
use crate::error::{invalid_data, not_supported, Error, Result};

const CHUNK_HEADER_BYTES: usize = 8;
const CHUNK_CRC_BYTES: usize = 4;
const MAX_CHUNK_LENGTH: u32 = i32::MAX as u32;
const MAX_ICC_PROFILE_BYTES: u64 = 64 << 20;
const MAX_DEFLATE_RATIO: u64 = 1032;
const DRAIN_BYTES: usize = 256;

// Bit 5 of a chunk name's first letter is clear (upper case) on a chunk a reader must understand.
fn is_critical(chunk: u32) -> bool {
    chunk & 0x2000_0000 == 0
}

#[derive(Clone, Copy)]
pub(super) struct AnimationChunk {
    pub(super) kind: u32,
    pub(super) data_start: usize,
    pub(super) length: usize,
    pub(super) after_image_data: bool,
}

pub(super) struct ParsedPng {
    pub(super) header: Header,
    pub(super) info: PngInfo,
    pub(super) palette: Vec<u8>,
    pub(super) palette_alpha: Option<Vec<u8>>,
    pub(super) image_data: Vec<(usize, usize)>,
    pub(super) animation_chunks: Vec<AnimationChunk>,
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

pub(super) fn parse_chunks(file: &[u8]) -> Result<ParsedPng> {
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
    if output_bytes > super::super::MAX_ARRAY_BYTES {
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
pub(super) fn reconstruct(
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
