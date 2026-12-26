use std::collections::BTreeMap;
use std::sync::OnceLock;

use super::pixel_image::{PixelImage, PixelLayout};
use crate::error::{invalid_data, not_supported, Result};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum JpegColourTransform {
    None,
    // Three components converted from YCbCr with the JFIF equations.
    YCbCr,
    // Three components already RGB: an Adobe APP14 transform of 0, or components named R, G, B.
    Rgb,
}

// What the file said besides its samples, the EXIF orientation and ICC profile kept but never applied.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct JpegInfo {
    pub progressive: bool,
    pub components: usize,
    // Each component's horizontal and vertical sampling factors in frame order, 2x2,1x1,1x1 is 4:2:0.
    pub sampling: String,
    pub colour_transform: JpegColourTransform,
    pub restart_interval: usize,
    pub scans: usize,
    // EXIF tag 0x0112, 1 to 8, telling a viewer how to turn the stored image before showing it.
    pub orientation: Option<u16>,
    // APP2 ICC_PROFILE chunks joined in sequence order.
    pub icc_profile: Option<Vec<u8>>,
    // Markers this reader does not interpret, as two hex digits, in file order.
    pub skipped_markers: Vec<String>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct JpegImage {
    pub pixels: PixelImage,
    pub info: JpegInfo,
}

// What this reader refuses, by name, with a not-supported error.
pub const UNSUPPORTED: [&str; 8] = [
    "arithmetic coding (SOF9 to SOF15, DAC)",
    "12-bit and 16-bit sample precision",
    "lossless JPEG (SOF3, SOF7, SOF11, SOF15)",
    "hierarchical JPEG (SOF5 to SOF7, SOF13 to SOF15, DHP, EXP)",
    "four-component CMYK and YCCK",
    "two-component images",
    "a frame height given later by a DNL marker",
    "sampling factors that do not divide the largest one",
];

const MARKER_PREFIX: u8 = 0xFF;
const SOI: u8 = 0xD8;
const EOI: u8 = 0xD9;
const SOS: u8 = 0xDA;
const DQT: u8 = 0xDB;
const DNL: u8 = 0xDC;
const DRI: u8 = 0xDD;
const DHT: u8 = 0xC4;
const DAC: u8 = 0xCC;
const RST0: u8 = 0xD0;
const RST7: u8 = 0xD7;
const APP0: u8 = 0xE0;
const APP1: u8 = 0xE1;
const APP2: u8 = 0xE2;
const APP14: u8 = 0xEE;
const BLOCK_SIZE: usize = 64;
const MAX_SAMPLING_FACTOR: usize = 4;
const MAX_BLOCKS_IN_MCU: usize = 10;
const EXIF_ORIENTATION_TAG: u16 = 0x0112;
const FAST_BITS: usize = 9;
const SCALE_BITS: u32 = 16;
const ONE_HALF: i32 = 1 << (SCALE_BITS - 1);
const SQUARE_ROOT_OF_TWO: f32 = std::f32::consts::SQRT_2;
const ODD_ROTATION: f32 = 1.847_759;
const ODD_ROTATION_LOW: f32 = 1.082_392_2;
const ODD_ROTATION_HIGH: f32 = -2.613_126;

// Entry k is the natural (row-major) position of the k-th coefficient in a scan.
const ZIGZAG: [u8; 64] = [
    0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20,
    13, 6, 7, 14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59,
    52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
];

pub fn is_jpeg(bytes: &[u8]) -> bool {
    bytes.len() >= 3 && bytes[0] == MARKER_PREFIX && bytes[1] == SOI && bytes[2] == MARKER_PREFIX
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<JpegImage> {
    read(&std::fs::read(path)?)
}

// Corrupt or truncated data is invalid data, and anything in UNSUPPORTED is not supported.
pub fn read(file: &[u8]) -> Result<JpegImage> {
    let mut decoder = Decoder::new(file);
    decoder.read_markers()?;
    decoder.finish()
}

fn read_u16(bytes: &[u8], offset: usize) -> usize {
    u16::from_be_bytes([bytes[offset], bytes[offset + 1]]) as usize
}

fn read_exif_u16(bytes: &[u8], offset: usize, little_endian: bool) -> u16 {
    let pair = [bytes[offset], bytes[offset + 1]];
    if little_endian {
        u16::from_le_bytes(pair)
    } else {
        u16::from_be_bytes(pair)
    }
}

// Tag 0x0112 of IFD0 in an APP1 Exif segment, either byte order, or None if absent or malformed.
fn exif_orientation(segment: &[u8]) -> Option<u16> {
    let tiff = segment.strip_prefix(b"Exif\0\0")?;
    if tiff.len() < 8 {
        return None;
    }
    let little = tiff[0] == b'I' && tiff[1] == b'I';
    if !little && !(tiff[0] == b'M' && tiff[1] == b'M') {
        return None;
    }
    let offset_bytes = [tiff[4], tiff[5], tiff[6], tiff[7]];
    let ifd = if little {
        u32::from_le_bytes(offset_bytes)
    } else {
        u32::from_be_bytes(offset_bytes)
    } as usize;
    if ifd < 8 || ifd + 2 > tiff.len() {
        return None;
    }
    let entries = read_exif_u16(tiff, ifd, little) as usize;
    for entry in 0..entries {
        let offset = ifd + 2 + entry * 12;
        if offset + 12 > tiff.len() {
            return None;
        }
        if read_exif_u16(tiff, offset, little) != EXIF_ORIENTATION_TAG {
            continue;
        }
        let value = read_exif_u16(tiff, offset + 8, little);
        return (1..=8).contains(&value).then_some(value);
    }
    None
}

struct Component {
    id: u8,
    horizontal: usize,
    vertical: usize,
    quant_table: usize,
    blocks_wide: usize,
    blocks_high: usize,
    blocks_per_line: usize,
    sample_width: usize,
    sample_height: usize,
    coefficients: Vec<i16>,
    latched_quant: Option<[u16; BLOCK_SIZE]>,
    dc_predictor: i32,
    dc_table: usize,
    ac_table: usize,
}

// A DHT table where codes up to FAST_BITS long take one lookup and longer ones go by length.
struct HuffmanTable {
    fast: [u16; 1 << FAST_BITS],
    max_code: [i32; 17],
    value_offset: [i32; 17],
    symbols: Vec<u8>,
    fast_ac: [i32; 1 << FAST_BITS],
}

impl HuffmanTable {
    fn new(counts: &[u8], symbols: &[u8]) -> Result<HuffmanTable> {
        let mut table = HuffmanTable {
            fast: [0; 1 << FAST_BITS],
            max_code: [0; 17],
            value_offset: [0; 17],
            symbols: symbols.to_vec(),
            fast_ac: [0; 1 << FAST_BITS],
        };
        let mut code: i32 = 0;
        let mut index: i32 = 0;
        for length in 1..=16usize {
            let count = counts[length - 1] as i32;
            table.value_offset[length] = index - code;
            if count == 0 {
                table.max_code[length] = -1;
            } else {
                if code + count > 1 << length {
                    return Err(invalid_data(
                        "A Huffman table assigns more codes than its lengths allow.",
                    ));
                }
                for _ in 0..count {
                    if length <= FAST_BITS {
                        let shift = FAST_BITS - length;
                        for fill in 0..1i32 << shift {
                            table.fast[((code << shift) | fill) as usize] =
                                (length as u16) << 8 | table.symbols[index as usize] as u16;
                        }
                    }
                    code += 1;
                    index += 1;
                }
                table.max_code[length] = code - 1;
            }
            code <<= 1;
        }
        for peek in 0..1usize << FAST_BITS {
            let entry = table.fast[peek] as i32;
            if entry == 0 {
                continue;
            }
            let length = (entry >> 8) as usize;
            let symbol = entry & 0xFF;
            let run = symbol >> 4;
            let magnitude = (symbol & 15) as usize;
            if magnitude == 0 || length + magnitude > FAST_BITS {
                continue;
            }
            let bits = ((peek >> (FAST_BITS - length - magnitude)) & ((1 << magnitude) - 1)) as i32;
            let value = if bits < 1 << (magnitude - 1) {
                bits - (1 << magnitude) + 1
            } else {
                bits
            };
            table.fast_ac[peek] = value << 8 | run << 4 | (length + magnitude) as i32;
        }
        Ok(table)
    }
}

struct Decoder<'a> {
    file: &'a [u8],
    quant_tables: [Option<[u16; BLOCK_SIZE]>; 4],
    dc_tables: [Option<HuffmanTable>; 4],
    ac_tables: [Option<HuffmanTable>; 4],
    skipped: Vec<String>,
    icc_chunks: BTreeMap<u8, Vec<u8>>,
    components: Vec<Component>,
    width: usize,
    height: usize,
    max_horizontal: usize,
    max_vertical: usize,
    mcus_wide: usize,
    mcus_high: usize,
    frame_seen: bool,
    progressive: bool,
    adobe_seen: bool,
    adobe_transform: i32,
    jfif_seen: bool,
    restart_interval: usize,
    scans: usize,
    orientation: Option<u16>,
    position: usize,
    bit_buffer: u64,
    bit_count: i32,
    padded_bytes: i32,
    at_marker: bool,
    end_of_band_run: i32,
    scan_start: usize,
    block: (u8, usize),
}

impl<'a> Decoder<'a> {
    fn new(file: &'a [u8]) -> Decoder<'a> {
        Decoder {
            file,
            quant_tables: [None; 4],
            dc_tables: [None, None, None, None],
            ac_tables: [None, None, None, None],
            skipped: Vec::new(),
            icc_chunks: BTreeMap::new(),
            components: Vec::new(),
            width: 0,
            height: 0,
            max_horizontal: 0,
            max_vertical: 0,
            mcus_wide: 0,
            mcus_high: 0,
            frame_seen: false,
            progressive: false,
            adobe_seen: false,
            adobe_transform: -1,
            jfif_seen: false,
            restart_interval: 0,
            scans: 0,
            orientation: None,
            position: 0,
            bit_buffer: 0,
            bit_count: 0,
            padded_bytes: 0,
            at_marker: false,
            end_of_band_run: 0,
            scan_start: 0,
            block: (0, 0),
        }
    }

    fn read_markers(&mut self) -> Result<()> {
        if !is_jpeg(self.file) {
            return Err(invalid_data(
                "Not a JPEG file: it does not start with an SOI marker.",
            ));
        }
        self.position = 2;
        loop {
            let marker = self.next_marker();
            if marker == 0 || marker == EOI {
                break;
            }
            match marker {
                0xC0 | 0xC1 => {
                    let segment = self.segment()?;
                    self.read_frame(segment, false)?;
                }
                0xC2 => {
                    let segment = self.segment()?;
                    self.read_frame(segment, true)?;
                }
                0xC3 => {
                    return Err(not_supported(
                        "The file is lossless JPEG (SOF3), which this reader does not decode.",
                    ));
                }
                0xC5 | 0xC6 | 0xC7 | 0xDE | 0xDF => {
                    return Err(not_supported(format!(
                        "The file is hierarchical JPEG (marker {marker:02X}), which this reader does not decode."
                    )));
                }
                0xC9..=0xCB | 0xCD..=0xCF | DAC => {
                    return Err(not_supported(format!(
                        "The file uses arithmetic coding (marker {marker:02X}), which this reader does not decode."
                    )));
                }
                DHT => {
                    let segment = self.segment()?;
                    self.read_huffman_tables(segment)?;
                }
                DQT => {
                    let segment = self.segment()?;
                    self.read_quant_tables(segment)?;
                }
                DRI => {
                    let restart = self.segment()?;
                    if restart.len() != 2 {
                        return Err(invalid_data(format!(
                            "DRI holds {} bytes, not 2.",
                            restart.len()
                        )));
                    }
                    self.restart_interval = read_u16(restart, 0);
                }
                SOS => {
                    let segment = self.segment()?;
                    self.read_scan(segment)?;
                }
                DNL => {
                    return Err(not_supported(
                        "The file sets its height with a DNL marker, which this reader does not support.",
                    ));
                }
                RST0..=RST7 => self.skipped.push(format!("{marker:02X}")),
                _ => {
                    let segment = self.segment()?;
                    self.read_other_segment(marker, segment);
                }
            }
        }
        if !self.frame_seen {
            return Err(invalid_data("The file has no frame header (SOF)."));
        }
        if self.scans == 0 {
            return Err(invalid_data("The file has no scan."));
        }
        Ok(())
    }

    fn read_other_segment(&mut self, marker: u8, segment: &[u8]) {
        if marker == APP0 && segment.starts_with(b"JFIF\0") {
            self.jfif_seen = true;
        } else if marker == APP1 && segment.starts_with(b"Exif\0\0") {
            if self.orientation.is_none() {
                self.orientation = exif_orientation(segment);
            }
        } else if marker == APP2 && segment.starts_with(b"ICC_PROFILE\0") && segment.len() >= 14 {
            self.icc_chunks
                .entry(segment[12])
                .or_insert_with(|| segment[14..].to_vec());
        } else if marker == APP14 && segment.starts_with(b"Adobe") && segment.len() >= 12 {
            self.adobe_seen = true;
            self.adobe_transform = segment[11] as i32;
        } else {
            self.skipped.push(format!("{marker:02X}"));
        }
    }

    // The next marker's code past any fill bytes, or 0 at the end of the file.
    fn next_marker(&mut self) -> u8 {
        let file = self.file;
        while self.position < file.len() && file[self.position] != MARKER_PREFIX {
            self.position += 1;
        }
        while self.position < file.len() && file[self.position] == MARKER_PREFIX {
            self.position += 1;
        }
        if self.position >= file.len() {
            return 0;
        }
        self.position += 1;
        file[self.position - 1]
    }

    fn segment(&mut self) -> Result<&'a [u8]> {
        let file = self.file;
        if self.position + 2 > file.len() {
            return Err(invalid_data(format!(
                "The file ends at byte {} inside a marker segment.",
                file.len()
            )));
        }
        let length = read_u16(file, self.position);
        if length < 2 || self.position + length > file.len() {
            return Err(invalid_data(format!(
                "A marker segment at byte {} claims {length} bytes, past the end of the file.",
                self.position
            )));
        }
        let segment = &file[self.position + 2..self.position + length];
        self.position += length;
        Ok(segment)
    }

    fn read_frame(&mut self, segment: &[u8], progressive: bool) -> Result<()> {
        if self.frame_seen {
            return Err(invalid_data("The file has a second frame header."));
        }
        if segment.len() < 6 {
            return Err(invalid_data(format!(
                "The frame header holds {} bytes.",
                segment.len()
            )));
        }
        let precision = segment[0];
        if precision != 8 {
            return Err(not_supported(format!(
                "The file stores {precision}-bit samples; this reader decodes 8-bit JPEG only."
            )));
        }
        self.height = read_u16(segment, 1);
        self.width = read_u16(segment, 3);
        let count = segment[5] as usize;
        if self.height == 0 {
            return Err(not_supported(
                "The frame height is 0, to be given by a DNL marker, which this reader does not support.",
            ));
        }
        if self.width == 0 {
            return Err(invalid_data("The frame width is 0."));
        }
        if count == 4 {
            return Err(not_supported(
                "The file has four components (CMYK or YCCK), which this reader does not decode.",
            ));
        }
        if count != 1 && count != 3 {
            return Err(not_supported(format!(
                "The file has {count} components; this reader decodes gray (1) and colour (3)."
            )));
        }
        if segment.len() != 6 + count * 3 {
            return Err(invalid_data(format!(
                "The frame header holds {} bytes for {count} components.",
                segment.len()
            )));
        }
        let mut components: Vec<Component> = Vec::with_capacity(count);
        for index in 0..count {
            let offset = 6 + index * 3;
            let id = segment[offset];
            let horizontal = (segment[offset + 1] >> 4) as usize;
            let vertical = (segment[offset + 1] & 15) as usize;
            let table = segment[offset + 2] as usize;
            if !(1..=MAX_SAMPLING_FACTOR).contains(&horizontal)
                || !(1..=MAX_SAMPLING_FACTOR).contains(&vertical)
            {
                return Err(invalid_data(format!(
                    "Component {id} has sampling factors {horizontal}x{vertical}; each is 1 to 4."
                )));
            }
            if table > 3 {
                return Err(invalid_data(format!(
                    "Component {id} uses quantisation table {table}; there are 4."
                )));
            }
            if components.iter().any(|earlier| earlier.id == id) {
                return Err(invalid_data(format!("Two components have the id {id}.")));
            }
            components.push(Component {
                id,
                horizontal,
                vertical,
                quant_table: table,
                blocks_wide: 0,
                blocks_high: 0,
                blocks_per_line: 0,
                sample_width: 0,
                sample_height: 0,
                coefficients: Vec::new(),
                latched_quant: None,
                dc_predictor: 0,
                dc_table: 0,
                ac_table: 0,
            });
        }
        self.max_horizontal = components.iter().map(|c| c.horizontal).max().unwrap_or(1);
        self.max_vertical = components.iter().map(|c| c.vertical).max().unwrap_or(1);
        self.mcus_wide = self.width.div_ceil(8 * self.max_horizontal);
        self.mcus_high = self.height.div_ceil(8 * self.max_vertical);
        for component in &mut components {
            if !self.max_horizontal.is_multiple_of(component.horizontal)
                || !self.max_vertical.is_multiple_of(component.vertical)
            {
                return Err(not_supported(format!(
                    "Component {} has sampling factors {}x{}, which do not divide the largest ({}x{}).",
                    component.id,
                    component.horizontal,
                    component.vertical,
                    self.max_horizontal,
                    self.max_vertical
                )));
            }
            component.sample_width =
                (self.width * component.horizontal).div_ceil(self.max_horizontal);
            component.sample_height =
                (self.height * component.vertical).div_ceil(self.max_vertical);
            component.blocks_wide = component.sample_width.div_ceil(8);
            component.blocks_high = component.sample_height.div_ceil(8);
            component.blocks_per_line = self.mcus_wide * component.horizontal;
            let blocks_per_column = self.mcus_high * component.vertical;
            let coefficients =
                component.blocks_per_line as u64 * blocks_per_column as u64 * BLOCK_SIZE as u64;
            if coefficients > super::MAX_ARRAY_BYTES {
                return Err(invalid_data(format!(
                    "A {}x{} image does not fit in one array.",
                    self.width, self.height
                )));
            }
            component.coefficients = vec![0i16; coefficients as usize];
        }
        self.components = components;
        self.progressive = progressive;
        self.frame_seen = true;
        Ok(())
    }

    fn read_quant_tables(&mut self, segment: &[u8]) -> Result<()> {
        let mut offset = 0;
        while offset < segment.len() {
            let precision = (segment[offset] >> 4) as usize;
            let index = (segment[offset] & 15) as usize;
            if index > 3 {
                return Err(invalid_data(format!(
                    "DQT defines table {index}; there are 4."
                )));
            }
            if precision > 1 {
                return Err(invalid_data(format!(
                    "DQT gives precision {precision}; it is 0 or 1."
                )));
            }
            let size = if precision == 0 {
                BLOCK_SIZE
            } else {
                BLOCK_SIZE * 2
            };
            if offset + 1 + size > segment.len() {
                return Err(invalid_data("DQT ends inside a table."));
            }
            let mut table = [0u16; BLOCK_SIZE];
            for position in 0..BLOCK_SIZE {
                let value = if precision == 0 {
                    segment[offset + 1 + position] as usize
                } else {
                    read_u16(segment, offset + 1 + position * 2)
                };
                if value == 0 {
                    return Err(invalid_data(format!(
                        "Quantisation table {index} has a zero entry."
                    )));
                }
                table[ZIGZAG[position] as usize] = value as u16;
            }
            self.quant_tables[index] = Some(table);
            offset += 1 + size;
        }
        Ok(())
    }

    fn read_huffman_tables(&mut self, segment: &[u8]) -> Result<()> {
        let mut offset = 0;
        while offset < segment.len() {
            if offset + 17 > segment.len() {
                return Err(invalid_data("DHT ends inside a table header."));
            }
            let table_class = (segment[offset] >> 4) as usize;
            let index = (segment[offset] & 15) as usize;
            if table_class > 1 || index > 3 {
                return Err(invalid_data(format!(
                    "DHT defines class {table_class} table {index}."
                )));
            }
            let counts = &segment[offset + 1..offset + 17];
            let total: usize = counts.iter().map(|&count| count as usize).sum();
            if total > 256 || offset + 17 + total > segment.len() {
                return Err(invalid_data(format!(
                    "DHT table {table_class}/{index} claims {total} symbols."
                )));
            }
            let table = HuffmanTable::new(counts, &segment[offset + 17..offset + 17 + total])?;
            if table_class == 0 {
                self.dc_tables[index] = Some(table);
            } else {
                self.ac_tables[index] = Some(table);
            }
            offset += 17 + total;
        }
        Ok(())
    }

    fn finish(&mut self) -> Result<JpegImage> {
        let transform = if self.components.len() == 1 {
            JpegColourTransform::None
        } else {
            self.choose_transform()
        };
        let pixels = self.reconstruct(transform)?;
        let icc_profile = if self.icc_chunks.is_empty() {
            None
        } else {
            Some(self.icc_chunks.values().flatten().copied().collect())
        };
        let info = JpegInfo {
            progressive: self.progressive,
            components: self.components.len(),
            sampling: self
                .components
                .iter()
                .map(|component| format!("{}x{}", component.horizontal, component.vertical))
                .collect::<Vec<_>>()
                .join(","),
            colour_transform: transform,
            restart_interval: self.restart_interval,
            scans: self.scans,
            orientation: self.orientation,
            icc_profile,
            skipped_markers: std::mem::take(&mut self.skipped),
        };
        Ok(JpegImage { pixels, info })
    }

    // libjpeg's order: the Adobe flag, then JFIF means YCbCr, then ids R, G, B mean RGB, else YCbCr.
    fn choose_transform(&self) -> JpegColourTransform {
        if self.adobe_seen {
            return if self.adobe_transform == 0 {
                JpegColourTransform::Rgb
            } else {
                JpegColourTransform::YCbCr
            };
        }
        if self.jfif_seen {
            return JpegColourTransform::YCbCr;
        }
        let named_rgb = self.components[0].id == b'R'
            && self.components[1].id == b'G'
            && self.components[2].id == b'B';
        if named_rgb {
            JpegColourTransform::Rgb
        } else {
            JpegColourTransform::YCbCr
        }
    }

    fn reset_bits(&mut self) {
        self.bit_buffer = 0;
        self.bit_count = 0;
        self.padded_bytes = 0;
        self.at_marker = false;
    }

    // At a marker or the file's end, zero bytes are fed and counted so the data check catches them.
    fn fill(&mut self) {
        let file = self.file;
        while self.bit_count <= 56 {
            let mut value = 0u8;
            if !self.at_marker && self.position < file.len() {
                value = file[self.position];
                if value == MARKER_PREFIX
                    && self.position + 1 < file.len()
                    && file[self.position + 1] == 0
                {
                    self.position += 2;
                } else if value == MARKER_PREFIX {
                    self.at_marker = true;
                    value = 0;
                    self.padded_bytes += 1;
                } else {
                    self.position += 1;
                }
            } else {
                self.at_marker = true;
                self.padded_bytes += 1;
            }
            self.bit_buffer |= (value as u64) << (56 - self.bit_count);
            self.bit_count += 8;
        }
    }

    fn check_not_past_data(&self) -> Result<()> {
        if self.padded_bytes * 8 > self.bit_count {
            return Err(invalid_data(format!(
                "The entropy-coded data ends before the scan does (at byte {}).",
                self.position
            )));
        }
        Ok(())
    }

    fn bits(&mut self, count: i32) -> i32 {
        if count == 0 {
            return 0;
        }
        if self.bit_count < count {
            self.fill();
        }
        let value = (self.bit_buffer >> (64 - count)) as i32;
        self.bit_buffer <<= count;
        self.bit_count -= count;
        value
    }

    fn bit(&mut self) -> i32 {
        self.bits(1)
    }

    fn decode(&mut self, table: &HuffmanTable) -> Result<i32> {
        if self.bit_count < 16 {
            self.fill();
        }
        self.decode_prefilled(table)
    }

    // Needs at least 16 bits in the buffer.
    fn decode_prefilled(&mut self, table: &HuffmanTable) -> Result<i32> {
        let entry = table.fast[(self.bit_buffer >> (64 - FAST_BITS)) as usize] as i32;
        if entry != 0 {
            let length = entry >> 8;
            self.bit_buffer <<= length;
            self.bit_count -= length;
            return Ok(entry & 0xFF);
        }
        let peek = (self.bit_buffer >> 48) as i32;
        for length in FAST_BITS + 1..=16 {
            let code = peek >> (16 - length);
            if code <= table.max_code[length] {
                self.bit_buffer <<= length;
                self.bit_count -= length as i32;
                return Ok(table.symbols[(code + table.value_offset[length]) as usize] as i32);
            }
        }
        Err(invalid_data(format!(
            "The entropy-coded data holds a code its Huffman table does not have (near byte {}).",
            self.position
        )))
    }

    // RECEIVE then EXTEND (T.81 F.2.2.1): count bits read as a signed magnitude.
    fn signed(&mut self, count: i32) -> i32 {
        if count == 0 {
            return 0;
        }
        let value = self.bits(count);
        if value < 1 << (count - 1) {
            value - (1 << count) + 1
        } else {
            value
        }
    }

    fn take_signed(&mut self, count: i32) -> i32 {
        if count == 0 {
            return 0;
        }
        let value = (self.bit_buffer >> (64 - count)) as i32;
        self.bit_buffer <<= count;
        self.bit_count -= count;
        if value < 1 << (count - 1) {
            value - (1 << count) + 1
        } else {
            value
        }
    }

    fn refill(&mut self) {
        if self.bit_count < 32 {
            self.fill();
        }
    }

    fn read_scan(&mut self, segment: &[u8]) -> Result<()> {
        if !self.frame_seen {
            return Err(invalid_data("A scan comes before the frame header."));
        }
        if segment.is_empty() {
            return Err(invalid_data("SOS is empty."));
        }
        let count = segment[0] as usize;
        if !(1..=4).contains(&count) || segment.len() != 4 + count * 2 {
            return Err(invalid_data(format!(
                "SOS holds {} bytes for {count} components.",
                segment.len()
            )));
        }
        let mut scan_components: Vec<usize> = Vec::with_capacity(count);
        for index in 0..count {
            let id = segment[1 + index * 2];
            let tables = segment[2 + index * 2];
            let Some(component_index) = self.components.iter().position(|c| c.id == id) else {
                return Err(invalid_data(format!(
                    "A scan names component {id}, which the frame does not have."
                )));
            };
            if scan_components.contains(&component_index) {
                return Err(invalid_data(format!("A scan names component {id} twice.")));
            }
            let component = &mut self.components[component_index];
            component.dc_table = (tables >> 4) as usize;
            component.ac_table = (tables & 15) as usize;
            if component.dc_table > 3 || component.ac_table > 3 {
                return Err(invalid_data(format!(
                    "A scan gives component {id} Huffman table {tables:02X}."
                )));
            }
            scan_components.push(component_index);
        }
        let start = segment[1 + count * 2] as usize;
        let end = segment[2 + count * 2] as usize;
        let high = (segment[3 + count * 2] >> 4) as i32;
        let low = (segment[3 + count * 2] & 15) as i32;
        if self.progressive {
            let dc_scan = start == 0;
            if (dc_scan && end != 0)
                || (!dc_scan && (end < start || end > 63))
                || (!dc_scan && count != 1)
                || low > 13
                || (high != 0 && high != low + 1)
            {
                return Err(invalid_data(format!(
                    "A progressive scan has spectral selection {start} to {end} and successive approximation {high}/{low}."
                )));
            }
        } else if start != 0 || end != 63 || high != 0 || low != 0 {
            return Err(invalid_data(format!(
                "A sequential scan has spectral selection {start} to {end} and successive approximation {high}/{low}."
            )));
        }
        let blocks_in_mcu = if count == 1 {
            1
        } else {
            scan_components
                .iter()
                .map(|&index| self.components[index].horizontal * self.components[index].vertical)
                .sum()
        };
        if blocks_in_mcu > MAX_BLOCKS_IN_MCU {
            return Err(invalid_data(format!(
                "An MCU holds {blocks_in_mcu} blocks; the limit is 10."
            )));
        }

        for &component_index in &scan_components {
            let (id, quant_table, dc_table, ac_table) = {
                let component = &self.components[component_index];
                (
                    component.id,
                    component.quant_table,
                    component.dc_table,
                    component.ac_table,
                )
            };
            let Some(quant) = self.quant_tables[quant_table] else {
                return Err(invalid_data(format!(
                    "Component {id} uses quantisation table {quant_table}, which is not defined."
                )));
            };
            let component = &mut self.components[component_index];
            component.latched_quant.get_or_insert(quant);
            let needs_dc = !self.progressive || (start == 0 && high == 0);
            let needs_ac = !self.progressive || start > 0;
            if needs_dc && self.dc_tables[dc_table].is_none() {
                return Err(invalid_data(format!(
                    "Component {id} uses DC Huffman table {dc_table}, which is not defined."
                )));
            }
            if needs_ac && self.ac_tables[ac_table].is_none() {
                return Err(invalid_data(format!(
                    "Component {id} uses AC Huffman table {ac_table}, which is not defined."
                )));
            }
            self.components[component_index].dc_predictor = 0;
        }

        self.decode_scan(&scan_components, start, end, high, low)?;
        self.scans += 1;
        Ok(())
    }

    fn decode_scan(
        &mut self,
        scan_components: &[usize],
        start: usize,
        end: usize,
        high: i32,
        low: i32,
    ) -> Result<()> {
        self.scan_start = self.position;
        self.reset_bits();
        self.end_of_band_run = 0;
        let single = scan_components.len() == 1;
        let first = scan_components[0];
        let mcus_wide = if single {
            self.components[first].blocks_wide
        } else {
            self.mcus_wide
        };
        let mcus_high = if single {
            self.components[first].blocks_high
        } else {
            self.mcus_high
        };
        let total = mcus_wide * mcus_high;
        let mut restarts_seen = 0;
        for mcu in 0..total {
            if self.restart_interval > 0 && mcu > 0 && mcu % self.restart_interval == 0 {
                self.expect_restart(restarts_seen)?;
                restarts_seen += 1;
                for &index in scan_components {
                    self.components[index].dc_predictor = 0;
                }
                self.end_of_band_run = 0;
            }
            let mcu_x = mcu % mcus_wide;
            let mcu_y = mcu / mcus_wide;
            if single {
                let block_index = mcu_y * self.components[first].blocks_per_line + mcu_x;
                self.decode_block(first, block_index, start, end, high, low)?;
                continue;
            }
            for &index in scan_components {
                let (vertical, horizontal, per_line) = {
                    let component = &self.components[index];
                    (
                        component.vertical,
                        component.horizontal,
                        component.blocks_per_line,
                    )
                };
                for row in 0..vertical {
                    for column in 0..horizontal {
                        let block_x = mcu_x * horizontal + column;
                        let block_y = mcu_y * vertical + row;
                        self.decode_block(
                            index,
                            block_y * per_line + block_x,
                            start,
                            end,
                            high,
                            low,
                        )?;
                    }
                }
            }
        }
        self.check_not_past_data()?;
        if !self.at_marker {
            self.skip_to_marker();
        }
        Ok(())
    }

    fn expect_restart(&mut self, restarts_seen: usize) -> Result<()> {
        self.check_not_past_data()?;
        if !self.at_marker {
            self.skip_to_marker();
        }
        let at = self.position;
        let expected = RST0 + (restarts_seen % 8) as u8;
        let found = self.next_marker();
        if found != expected {
            let found_text = if found == 0 {
                "the end of the file".to_owned()
            } else {
                format!("marker {found:02X}")
            };
            return Err(invalid_data(format!(
                "Expected restart marker {expected:02X} at byte {at}, found {found_text}."
            )));
        }
        self.reset_bits();
        Ok(())
    }

    // After a scan or interval's last MCU, leaves the position on the next marker's first 0xFF.
    fn skip_to_marker(&mut self) {
        let file = self.file;
        while self.position < file.len() {
            if file[self.position] == MARKER_PREFIX
                && self.position + 1 < file.len()
                && file[self.position + 1] != 0
            {
                return;
            }
            self.position += 1;
        }
    }

    fn decode_block(
        &mut self,
        component_index: usize,
        block_index: usize,
        start: usize,
        end: usize,
        high: i32,
        low: i32,
    ) -> Result<()> {
        self.block = (self.components[component_index].id, block_index);
        let from = block_index * BLOCK_SIZE;
        let mut block = [0i16; BLOCK_SIZE];
        block.copy_from_slice(
            &self.components[component_index].coefficients[from..from + BLOCK_SIZE],
        );
        if !self.progressive {
            self.decode_sequential(component_index, &mut block)?;
        } else if start == 0 {
            if high == 0 {
                self.decode_dc_first(component_index, &mut block, low)?;
            } else if self.bit() != 0 {
                block[0] |= (1i32 << low) as i16;
            }
        } else if high == 0 {
            self.decode_ac_first(component_index, &mut block, start, end, low)?;
        } else {
            self.decode_ac_refine(component_index, &mut block, start, end, low)?;
        }
        self.components[component_index].coefficients[from..from + BLOCK_SIZE]
            .copy_from_slice(&block);
        Ok(())
    }

    fn table_pair(&self, component_index: usize) -> (usize, usize) {
        let component = &self.components[component_index];
        (component.dc_table, component.ac_table)
    }

    // Refilled below 32 bits: the longest code (16) plus its magnitude (15).
    fn decode_sequential(
        &mut self,
        component_index: usize,
        block: &mut [i16; BLOCK_SIZE],
    ) -> Result<()> {
        let (dc_index, ac_index) = self.table_pair(component_index);
        let tables = (
            self.dc_tables[dc_index].take(),
            self.ac_tables[ac_index].take(),
        );
        let outcome = match &tables {
            (Some(dc), Some(ac)) => self.decode_sequential_with(component_index, block, dc, ac),
            _ => Err(invalid_data("A Huffman table is not defined.")),
        };
        self.dc_tables[dc_index] = tables.0;
        self.ac_tables[ac_index] = tables.1;
        outcome
    }

    fn decode_sequential_with(
        &mut self,
        component_index: usize,
        block: &mut [i16; BLOCK_SIZE],
        dc: &HuffmanTable,
        ac: &HuffmanTable,
    ) -> Result<()> {
        self.refill();
        let size = self.decode_prefilled(dc)?;
        if size > 11 {
            return Err(invalid_data(format!(
                "A DC difference of {size} bits is too large for 8-bit samples."
            )));
        }
        let difference = self.take_signed(size);
        let component = &mut self.components[component_index];
        component.dc_predictor += difference;
        let predictor = component.dc_predictor;
        block[0] = self.coefficient(i64::from(predictor))?;
        let mut index = 1usize;
        while index < BLOCK_SIZE {
            self.refill();
            let combined = ac.fast_ac[(self.bit_buffer >> (64 - FAST_BITS)) as usize];
            if combined != 0 {
                let used = combined & 15;
                self.bit_buffer <<= used;
                self.bit_count -= used;
                index += ((combined >> 4) & 15) as usize;
                if index >= BLOCK_SIZE {
                    return Err(invalid_data(
                        "An AC coefficient runs past the end of its block.",
                    ));
                }
                block[ZIGZAG[index] as usize] = (combined >> 8) as i16;
                index += 1;
                continue;
            }
            let symbol = self.decode_prefilled(ac)?;
            let run = (symbol >> 4) as usize;
            let magnitude = symbol & 15;
            if magnitude == 0 {
                if run != 15 {
                    break;
                }
                index += 16;
                continue;
            }
            index += run;
            if index >= BLOCK_SIZE {
                return Err(invalid_data(
                    "An AC coefficient runs past the end of its block.",
                ));
            }
            block[ZIGZAG[index] as usize] = self.take_signed(magnitude) as i16;
            index += 1;
        }
        Ok(())
    }

    fn with_table<T>(
        &mut self,
        is_dc: bool,
        table_index: usize,
        action: impl FnOnce(&mut Self, &HuffmanTable) -> Result<T>,
    ) -> Result<T> {
        let slot = if is_dc {
            self.dc_tables[table_index].take()
        } else {
            self.ac_tables[table_index].take()
        };
        let Some(table) = slot else {
            return Err(invalid_data("A Huffman table is not defined."));
        };
        let outcome = action(self, &table);
        if is_dc {
            self.dc_tables[table_index] = Some(table);
        } else {
            self.ac_tables[table_index] = Some(table);
        }
        outcome
    }

    fn decode_dc_first(
        &mut self,
        component_index: usize,
        block: &mut [i16; BLOCK_SIZE],
        low: i32,
    ) -> Result<()> {
        let (dc_index, _) = self.table_pair(component_index);
        let size = self.with_table(true, dc_index, |decoder, table| decoder.decode(table))?;
        if size > 11 {
            return Err(invalid_data(format!(
                "A DC difference of {size} bits is too large for 8-bit samples."
            )));
        }
        let difference = self.signed(size);
        let component = &mut self.components[component_index];
        component.dc_predictor += difference;
        let predictor = component.dc_predictor;
        block[0] = self.coefficient(i64::from(predictor) << low)?;
        Ok(())
    }

    fn decode_ac_first(
        &mut self,
        component_index: usize,
        block: &mut [i16; BLOCK_SIZE],
        start: usize,
        end: usize,
        low: i32,
    ) -> Result<()> {
        if self.end_of_band_run > 0 {
            self.end_of_band_run -= 1;
            return Ok(());
        }
        let (_, ac_index) = self.table_pair(component_index);
        self.with_table(false, ac_index, |decoder, ac| {
            let mut index = start;
            while index <= end {
                let symbol = decoder.decode(ac)?;
                let run = (symbol >> 4) as usize;
                let magnitude = symbol & 15;
                if magnitude == 0 {
                    if run < 15 {
                        decoder.end_of_band_run = (1 << run) - 1 + decoder.bits(run as i32);
                        break;
                    }
                    index += 16;
                    continue;
                }
                index += run;
                if index > end {
                    return Err(invalid_data(
                        "An AC coefficient runs past the end of its spectral band.",
                    ));
                }
                let value = i64::from(decoder.signed(magnitude)) << low;
                block[ZIGZAG[index] as usize] = decoder.coefficient(value)?;
                index += 1;
            }
            Ok(())
        })
    }

    // T.81 G.1.2.3: one more bit per coefficient already non-zero, and new ones of magnitude 1 << low.
    fn decode_ac_refine(
        &mut self,
        component_index: usize,
        block: &mut [i16; BLOCK_SIZE],
        start: usize,
        end: usize,
        low: i32,
    ) -> Result<()> {
        let (_, ac_index) = self.table_pair(component_index);
        let plus = 1i32 << low;
        let minus = -1i32 << low;
        self.with_table(false, ac_index, |decoder, ac| {
            let mut index = start;
            if decoder.end_of_band_run == 0 {
                while index <= end {
                    let symbol = decoder.decode(ac)?;
                    let mut run = (symbol >> 4) as usize;
                    let magnitude = symbol & 15;
                    let mut new_value = 0i32;
                    if magnitude != 0 {
                        if magnitude != 1 {
                            return Err(invalid_data(
                                "A refinement scan gives a new coefficient a magnitude other than 1.",
                            ));
                        }
                        new_value = if decoder.bit() != 0 { plus } else { minus };
                    } else if run != 15 {
                        decoder.end_of_band_run = (1 << run) + decoder.bits(run as i32);
                        break;
                    }
                    while index <= end {
                        let position = ZIGZAG[index] as usize;
                        if block[position] != 0 {
                            decoder.refine(block, position, plus, minus)?;
                        } else {
                            if run == 0 {
                                break;
                            }
                            run -= 1;
                        }
                        index += 1;
                    }
                    if new_value != 0 {
                        if index > end {
                            return Err(invalid_data(
                                "A refinement scan places a coefficient past the end of its spectral band.",
                            ));
                        }
                        block[ZIGZAG[index] as usize] = new_value as i16;
                    }
                    index += 1;
                }
            }
            if decoder.end_of_band_run > 0 {
                while index <= end {
                    let position = ZIGZAG[index] as usize;
                    if block[position] != 0 {
                        decoder.refine(block, position, plus, minus)?;
                    }
                    index += 1;
                }
                decoder.end_of_band_run -= 1;
            }
            Ok(())
        })
    }

    fn refine(
        &mut self,
        block: &mut [i16; BLOCK_SIZE],
        position: usize,
        plus: i32,
        minus: i32,
    ) -> Result<()> {
        if self.bit() == 0 || (block[position] as i32 & plus) != 0 {
            return Ok(());
        }
        let current = block[position] as i32;
        let refined = current + if current >= 0 { plus } else { minus };
        block[position] = self.coefficient(i64::from(refined))?;
        Ok(())
    }

    fn coefficient(&self, value: i64) -> Result<i16> {
        i16::try_from(value).map_err(|_| {
            let (component, block) = self.block;
            invalid_data(format!(
                "The scan at byte {} gives component {component} block {block} the coefficient {value}, which does not fit 16 bits.",
                self.scan_start
            ))
        })
    }

    fn reconstruct(&self, transform: JpegColourTransform) -> Result<PixelImage> {
        let planes: Vec<Vec<u8>> = self.components.iter().map(inverse_transform).collect();
        let (width, height) = (self.width, self.height);
        if self.components.len() == 1 {
            let mut image = PixelImage::new(width, height, PixelLayout::Gray, 8)?;
            let stride = self.components[0].blocks_wide * 8;
            for y in 0..height {
                image.samples[y * width..(y + 1) * width]
                    .copy_from_slice(&planes[0][y * stride..y * stride + width]);
            }
            return Ok(image);
        }
        let mut image = PixelImage::new(width, height, PixelLayout::Rgb, 8)?;
        let mut rows = [vec![0u8; width], vec![0u8; width], vec![0u8; width]];
        for y in 0..height {
            for (index, row) in rows.iter_mut().enumerate() {
                self.upsample_row(&self.components[index], &planes[index], y, row);
            }
            let output = &mut image.samples[y * width * 3..(y + 1) * width * 3];
            if transform == JpegColourTransform::Rgb {
                for x in 0..width {
                    output[x * 3] = rows[0][x];
                    output[x * 3 + 1] = rows[1][x];
                    output[x * 3 + 2] = rows[2][x];
                }
            } else {
                ycbcr_row_to_rgb(&rows[0], &rows[1], &rows[2], output);
            }
        }
        Ok(image)
    }

    // libjpeg's fancy upsampling for 2x1, 1x2 and 2x2, with other ratios and the edges repeating samples.
    fn upsample_row(&self, component: &Component, plane: &[u8], y: usize, output: &mut [u8]) {
        let stride = component.blocks_wide * 8;
        let ratio_x = self.max_horizontal / component.horizontal;
        let ratio_y = self.max_vertical / component.vertical;
        let last_column = component.sample_width - 1;
        let last_row = component.sample_height - 1;
        let source_row = y / ratio_y;
        let row = source_row * stride;
        let width = self.width;
        if ratio_x == 1 && ratio_y == 1 {
            output[..width].copy_from_slice(&plane[row..row + width]);
        } else if ratio_x == 2 && ratio_y == 1 {
            for (x, slot) in output.iter_mut().enumerate().take(width) {
                let column = x >> 1;
                let here = plane[row + column] as usize * 3;
                *slot = if x & 1 == 0 {
                    ((here + plane[row + column.saturating_sub(1)] as usize + 1) >> 2) as u8
                } else {
                    ((here + plane[row + (column + 1).min(last_column)] as usize + 2) >> 2) as u8
                };
            }
        } else if ratio_x == 1 && ratio_y == 2 {
            let upper = y & 1 == 0;
            let neighbour = if upper {
                source_row.saturating_sub(1)
            } else {
                (source_row + 1).min(last_row)
            } * stride;
            let bias = if upper { 1 } else { 2 };
            for x in 0..width {
                output[x] = ((plane[row + x] as usize * 3 + plane[neighbour + x] as usize + bias)
                    >> 2) as u8;
            }
        } else if ratio_x == 2 && ratio_y == 2 {
            let upper = y & 1 == 0;
            let neighbour = if upper {
                source_row.saturating_sub(1)
            } else {
                (source_row + 1).min(last_row)
            } * stride;
            for (x, slot) in output.iter_mut().enumerate().take(width) {
                let column = x >> 1;
                let here = plane[row + column] as usize * 3 + plane[neighbour + column] as usize;
                *slot = if x & 1 == 0 {
                    let left = column.saturating_sub(1);
                    ((here * 3
                        + plane[row + left] as usize * 3
                        + plane[neighbour + left] as usize
                        + 8)
                        >> 4) as u8
                } else {
                    let right = (column + 1).min(last_column);
                    ((here * 3
                        + plane[row + right] as usize * 3
                        + plane[neighbour + right] as usize
                        + 7)
                        >> 4) as u8
                };
            }
        } else {
            for x in 0..width {
                output[x] = plane[row + x / ratio_x];
            }
        }
    }
}

fn inverse_transform(component: &Component) -> Vec<u8> {
    let stride = component.blocks_wide * 8;
    let mut plane = vec![0u8; stride * component.blocks_high * 8];
    let scaled = scaled_quant(
        component
            .latched_quant
            .as_ref()
            .unwrap_or(&[0u16; BLOCK_SIZE]),
    );
    for block_y in 0..component.blocks_high {
        for block_x in 0..component.blocks_wide {
            let from = (block_y * component.blocks_per_line + block_x) * BLOCK_SIZE;
            let block = &component.coefficients[from..from + BLOCK_SIZE];
            let origin = block_y * 8 * stride + block_x * 8;
            inverse_dct(block, &scaled, &mut plane[origin..], stride);
        }
    }
    plane
}

fn aan_scale() -> [f32; 8] {
    let mut scale = [1f32; 8];
    for (frequency, value) in scale.iter_mut().enumerate().skip(1) {
        *value = ((frequency as f64 * std::f64::consts::PI / 16.0).cos() * 2f64.sqrt()) as f32;
    }
    scale
}

fn scaled_quant(quant: &[u16]) -> [f32; BLOCK_SIZE] {
    let scale = aan_scale();
    let mut scaled = [0f32; BLOCK_SIZE];
    for row in 0..8 {
        for column in 0..8 {
            scaled[row * 8 + column] =
                quant[row * 8 + column] as f32 * scale[row] * scale[column] / 8f32;
        }
    }
    scaled
}

// One block through dequantisation and the inverse DCT, written with the given row stride.
pub fn transform_block(coefficients: &[i16], quant: &[u16], output: &mut [u8], stride: usize) {
    inverse_dct(coefficients, &scaled_quant(quant), output, stride);
}

// libjpeg's jidctflt, with the AAN scale and the 1/8 folded into the table.
fn inverse_dct(coefficients: &[i16], scaled: &[f32; BLOCK_SIZE], output: &mut [u8], stride: usize) {
    let mut workspace = [0f32; BLOCK_SIZE];
    let dequantised = |index: usize| coefficients[index] as f32 * scaled[index];
    for column in 0..8 {
        let in0 = dequantised(column);
        if (1..8).all(|row| coefficients[row * 8 + column] == 0) {
            for row in 0..8 {
                workspace[row * 8 + column] = in0;
            }
            continue;
        }
        let inputs: [f32; 8] = std::array::from_fn(|row| dequantised(row * 8 + column));
        let columns = butterfly(inputs);
        for row in 0..8 {
            workspace[row * 8 + column] = columns[row];
        }
    }
    for row in 0..8 {
        let at = row * 8;
        let inputs: [f32; 8] = std::array::from_fn(|column| workspace[at + column]);
        let values = butterfly(inputs);
        for column in 0..8 {
            let value = values[column] + 128.5f32;
            output[row * stride + column] = if value <= 0f32 {
                0
            } else if value >= 255f32 {
                255
            } else {
                value as i32 as u8
            };
        }
    }
}

// One 8-point inverse DCT on inputs already scaled by the AAN factors.
fn butterfly(input: [f32; 8]) -> [f32; 8] {
    let [in0, in1, in2, in3, in4, in5, in6, in7] = input;
    let even10 = in0 + in4;
    let even11 = in0 - in4;
    let even13 = in2 + in6;
    let even12 = (in2 - in6) * SQUARE_ROOT_OF_TWO - even13;
    let even0 = even10 + even13;
    let even3 = even10 - even13;
    let even1 = even11 + even12;
    let even2 = even11 - even12;

    let z13 = in5 + in3;
    let z10 = in5 - in3;
    let z11 = in1 + in7;
    let z12 = in1 - in7;
    let odd7 = z11 + z13;
    let odd11 = (z11 - z13) * SQUARE_ROOT_OF_TWO;
    let z5 = (z10 + z12) * ODD_ROTATION;
    let odd10 = ODD_ROTATION_LOW * z12 - z5;
    let odd12 = ODD_ROTATION_HIGH * z10 + z5;
    let odd6 = odd12 - odd7;
    let odd5 = odd11 - odd6;
    let odd4 = odd10 + odd5;

    [
        even0 + odd7,
        even1 + odd6,
        even2 + odd5,
        even3 - odd4,
        even3 + odd4,
        even2 - odd5,
        even1 - odd6,
        even0 - odd7,
    ]
}

struct ColourTables {
    red_from_cr: [i32; 256],
    blue_from_cb: [i32; 256],
    green_from_cr: [i32; 256],
    green_from_cb: [i32; 256],
}

fn fixed(value: f64) -> i32 {
    (value * (1 << SCALE_BITS) as f64 + 0.5) as i32
}

fn colour_tables() -> &'static ColourTables {
    static TABLES: OnceLock<ColourTables> = OnceLock::new();
    TABLES.get_or_init(|| {
        let colour = |factor: f64| {
            std::array::from_fn(|value| {
                (fixed(factor) * (value as i32 - 128) + ONE_HALF) >> SCALE_BITS
            })
        };
        ColourTables {
            red_from_cr: colour(1.40200),
            blue_from_cb: colour(1.77200),
            green_from_cr: std::array::from_fn(|value| -fixed(0.71414) * (value as i32 - 128)),
            green_from_cb: std::array::from_fn(|value| {
                -fixed(0.34414) * (value as i32 - 128) + ONE_HALF
            }),
        }
    })
}

fn clamp_byte(value: i32) -> u8 {
    value.clamp(0, 255) as u8
}

// YCbCr to RGB as JFIF defines it, in libjpeg's 16-bit fixed point so each term rounds to nearest.
pub fn ycbcr_to_rgb(luma: u8, blue: u8, red: u8) -> [u8; 3] {
    let mut rgb = [0u8; 3];
    ycbcr_row_to_rgb(&[luma], &[blue], &[red], &mut rgb);
    rgb
}

// One row of the decoder's colour conversion, each slice holding at least the luma row's pixels.
pub fn ycbcr_row_to_rgb(luma: &[u8], blue: &[u8], red: &[u8], rgb: &mut [u8]) {
    let tables = colour_tables();
    for x in 0..luma.len() {
        let y = luma[x] as i32;
        let cb = blue[x] as usize;
        let cr = red[x] as usize;
        rgb[x * 3] = clamp_byte(y + tables.red_from_cr[cr]);
        rgb[x * 3 + 1] =
            clamp_byte(y + ((tables.green_from_cb[cb] + tables.green_from_cr[cr]) >> SCALE_BITS));
        rgb[x * 3 + 2] = clamp_byte(y + tables.blue_from_cb[cb]);
    }
}
