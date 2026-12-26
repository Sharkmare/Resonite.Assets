use crate::binary::u32_at;
use std::path::Path;

use super::half;
use crate::error::{invalid_argument, invalid_data, not_supported, Result};

pub const CHANNELS: usize = 4;
const MAGIC: &[u8; 4] = b"DDS ";
const HEADER_SIZE: u32 = 124;
const PIXEL_FORMAT_SIZE: u32 = 32;
const FILE_HEADER_LENGTH: usize = 4 + HEADER_SIZE as usize;
const PIXEL_FORMAT_OFFSET: usize = 4 + 72;
const DDSD_DEPTH: u32 = 0x80_0000;
const DDS_CAPS2_CUBEMAP: u32 = 0x200;
const DDS_CAPS2_VOLUME: u32 = 0x20_0000;
const DEPTH_OFFSET: usize = 24;
const MIP_COUNT_OFFSET: usize = 28;
const CAPS2_OFFSET: usize = 112;
const DDSD_CAPS: u32 = 0x1;
const DDSD_HEIGHT: u32 = 0x2;
const DDSD_WIDTH: u32 = 0x4;
const DDSD_PITCH: u32 = 0x8;
const DDSD_PIXEL_FORMAT: u32 = 0x1000;
const DDSD_MIP_MAP_COUNT: u32 = 0x20000;
const DDS_CAPS_COMPLEX: u32 = 0x8;
const DDS_CAPS_TEXTURE: u32 = 0x1000;
const DDS_CAPS_MIP_MAP: u32 = 0x40_0000;
const DDPF_ALPHA_PIXELS: u32 = 0x1;
const DDPF_FOUR_CC: u32 = 0x4;
const DDPF_RGB: u32 = 0x40;
const BGRA8_MASKS: [u32; 4] = [0x00FF_0000, 0x0000_FF00, 0x0000_00FF, 0xFF00_0000];
const FOUR_CC_RGBA16F: u32 = 113;
const FOUR_CC_RGBA32F: u32 = 116;
const BGRA8_BIT_COUNT: u32 = 32;

// Top row first, four floats a texel in the stored encoding (sRGB-encoded 0 to 1 for 8-bit colour).
#[derive(Clone, Debug, PartialEq)]
pub struct RgbaImage {
    pub width: usize,
    pub height: usize,
    pub pixels: Vec<f32>,
}

impl RgbaImage {
    pub fn new(width: usize, height: usize) -> Result<RgbaImage> {
        RgbaImage::from_pixels(width, height, vec![0.0; width * height * CHANNELS])
    }

    pub fn from_pixels(width: usize, height: usize, pixels: Vec<f32>) -> Result<RgbaImage> {
        if width == 0 || height == 0 {
            return Err(invalid_argument(format!(
                "Size must be positive, got {width}x{height}."
            )));
        }
        if pixels.len() != width * height * CHANNELS {
            return Err(invalid_argument(format!(
                "{width}x{height} RGBA needs {} values, got {}.",
                width * height * CHANNELS,
                pixels.len()
            )));
        }
        Ok(RgbaImage {
            width,
            height,
            pixels,
        })
    }

    // Bit for bit, so NaN payloads and signed zeros count.
    pub fn same_values(&self, other: &RgbaImage) -> bool {
        self.width == other.width
            && self.height == other.height
            && self
                .pixels
                .iter()
                .zip(&other.pixels)
                .all(|(left, right)| left.to_bits() == right.to_bits())
    }
}

// All with the legacy header, because the engine's Pfim refuses the DX10 header for half floats.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum DdsStorage {
    Bgra8,
    Rgba16F,
    Rgba32F,
}

pub const SMALLEST_FIRST: [DdsStorage; 3] =
    [DdsStorage::Bgra8, DdsStorage::Rgba16F, DdsStorage::Rgba32F];

impl DdsStorage {
    pub fn name(self) -> &'static str {
        match self {
            DdsStorage::Bgra8 => "bgra8",
            DdsStorage::Rgba16F => "rgba16f",
            DdsStorage::Rgba32F => "rgba32f",
        }
    }

    pub fn parse(name: &str) -> Result<DdsStorage> {
        SMALLEST_FIRST
            .into_iter()
            .find(|storage| storage.name() == name.to_ascii_lowercase())
            .ok_or_else(|| {
                invalid_argument(format!(
                    "Unknown DDS storage '{name}': choose from bgra8, rgba16f, rgba32f."
                ))
            })
    }

    // The TextureFormat the engine's Bitmap2D reports for a file of this storage.
    pub fn engine_format(self) -> &'static str {
        match self {
            DdsStorage::Bgra8 => "BGRA32",
            DdsStorage::Rgba16F => "RGBAHalf",
            DdsStorage::Rgba32F => "RGBAFloat",
        }
    }

    pub fn bytes_per_channel(self) -> usize {
        match self {
            DdsStorage::Bgra8 => 1,
            DdsStorage::Rgba16F => 2,
            DdsStorage::Rgba32F => 4,
        }
    }

    pub fn quantize(self, value: f32) -> f32 {
        match self {
            DdsStorage::Bgra8 => f32::from(to_byte(value)) / 255.0,
            DdsStorage::Rgba16F => half::to_f32(half::from_f32(value)),
            DdsStorage::Rgba32F => value,
        }
    }

    pub fn quantize_image(self, image: &RgbaImage) -> RgbaImage {
        RgbaImage {
            width: image.width,
            height: image.height,
            pixels: image
                .pixels
                .iter()
                .map(|value| self.quantize(*value))
                .collect(),
        }
    }

    // Bit for bit, so bgra8 does not hold a NaN or a -0, nor half a NaN payload it changes.
    pub fn holds_exactly(self, image: &RgbaImage) -> bool {
        self == DdsStorage::Rgba32F
            || image
                .pixels
                .iter()
                .all(|value| self.quantize(*value).to_bits() == value.to_bits())
    }

    // The smallest storage that holds every image exactly, or a larger requested one but never a smaller.
    pub fn choose(images: &[&RgbaImage], requested: Option<DdsStorage>) -> Result<DdsStorage> {
        let exact = SMALLEST_FIRST
            .into_iter()
            .find(|storage| images.iter().all(|image| storage.holds_exactly(image)))
            .unwrap_or(DdsStorage::Rgba32F);
        match requested {
            Some(requested) if requested < exact => Err(invalid_argument(format!(
                "Storage {} cannot hold these images exactly; the smallest that can is {}.",
                requested.name(),
                exact.name()
            ))),
            Some(requested) => Ok(requested),
            None => Ok(exact),
        }
    }
}

// Math.Clamp, which passes NaN and a signed zero through unchanged.
pub(crate) fn clamp(value: f32, low: f32, high: f32) -> f32 {
    if value < low {
        low
    } else if value > high {
        high
    } else {
        value
    }
}

#[derive(Clone, Debug)]
pub struct DdsLevelPayload<'a> {
    pub width: usize,
    pub height: usize,
    pub bytes: &'a [u8],
}

#[derive(Clone, Debug)]
pub struct DdsPayloads<'a> {
    pub storage: DdsStorage,
    pub levels: Vec<DdsLevelPayload<'a>>,
}

#[derive(Clone, Debug)]
pub struct DdsImage {
    pub storage: DdsStorage,
    pub levels: Vec<RgbaImage>,
}

// The engine's chain (Bitmap2DBase.MipmapLevels): halve with floor, clamp each axis at 1, stop at 1x1.
pub fn is_dds(file: &[u8]) -> bool {
    file.starts_with(MAGIC)
}

pub fn mip_sizes(width: usize, height: usize) -> Result<Vec<(usize, usize)>> {
    if width == 0 || height == 0 {
        return Err(invalid_argument(format!(
            "Size must be positive, got {width}x{height}."
        )));
    }
    let mut sizes = vec![(width, height)];
    let (mut width, mut height) = (width, height);
    while width > 1 || height > 1 {
        width = (width / 2).max(1);
        height = (height / 2).max(1);
        sizes.push((width, height));
    }
    Ok(sizes)
}

// A partial chain makes the engine fall back to FreeImage, which keeps only the first level.
pub fn validate_chain(levels: &[RgbaImage]) -> Result<()> {
    let Some(first) = levels.first() else {
        return Err(invalid_argument("A DDS needs at least one level."));
    };
    let expected = mip_sizes(first.width, first.height)?;
    if levels.len() != expected.len() {
        return Err(invalid_argument(format!(
            "{}x{} needs {} levels down to 1x1, got {}.",
            first.width,
            first.height,
            expected.len(),
            levels.len()
        )));
    }
    for (index, (level, (width, height))) in levels.iter().zip(expected).enumerate() {
        if level.width != width || level.height != height {
            return Err(invalid_argument(format!(
                "Level {index} is {}x{}, expected {width}x{height}.",
                level.width, level.height
            )));
        }
    }
    Ok(())
}

pub fn encode(storage: DdsStorage, levels: &[RgbaImage]) -> Result<Vec<u8>> {
    validate_chain(levels)?;
    let (width, height) = (levels[0].width, levels[0].height);
    let bytes_per_texel = CHANNELS * storage.bytes_per_channel();
    let mut file = vec![0u8; FILE_HEADER_LENGTH];
    file[..4].copy_from_slice(MAGIC);
    let mut flags = DDSD_CAPS | DDSD_HEIGHT | DDSD_WIDTH | DDSD_PIXEL_FORMAT | DDSD_PITCH;
    let mut caps = DDS_CAPS_TEXTURE;
    if levels.len() > 1 {
        flags |= DDSD_MIP_MAP_COUNT;
        caps |= DDS_CAPS_COMPLEX | DDS_CAPS_MIP_MAP;
    }
    let mut put =
        |offset: usize, value: u32| file[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    put(4, HEADER_SIZE);
    put(8, flags);
    put(12, height as u32);
    put(16, width as u32);
    put(20, (width * bytes_per_texel) as u32);
    put(28, levels.len() as u32);
    put(PIXEL_FORMAT_OFFSET, PIXEL_FORMAT_SIZE);
    if storage == DdsStorage::Bgra8 {
        put(PIXEL_FORMAT_OFFSET + 4, DDPF_RGB | DDPF_ALPHA_PIXELS);
        put(PIXEL_FORMAT_OFFSET + 12, BGRA8_BIT_COUNT);
        for (index, mask) in BGRA8_MASKS.iter().enumerate() {
            put(PIXEL_FORMAT_OFFSET + 16 + index * 4, *mask);
        }
    } else {
        put(PIXEL_FORMAT_OFFSET + 4, DDPF_FOUR_CC);
        put(
            PIXEL_FORMAT_OFFSET + 8,
            if storage == DdsStorage::Rgba16F {
                FOUR_CC_RGBA16F
            } else {
                FOUR_CC_RGBA32F
            },
        );
    }
    put(PIXEL_FORMAT_OFFSET + PIXEL_FORMAT_SIZE as usize, caps);
    for level in levels {
        match storage {
            DdsStorage::Bgra8 => {
                for texel in level.pixels.as_chunks::<CHANNELS>().0 {
                    file.extend([texel[2], texel[1], texel[0], texel[3]].map(to_byte));
                }
            }
            DdsStorage::Rgba16F => {
                for value in &level.pixels {
                    file.extend(half::from_f32(*value).to_le_bytes());
                }
            }
            DdsStorage::Rgba32F => {
                for value in &level.pixels {
                    file.extend(value.to_le_bytes());
                }
            }
        }
    }
    Ok(file)
}

// (byte)MathF.Round: a NaN converts to 0, as .NET's saturating cast does.
fn to_byte(value: f32) -> u8 {
    (clamp(value, 0.0, 1.0) * 255.0).round_ties_even() as u8
}

fn read_storage(file: &[u8]) -> Result<DdsStorage> {
    let pixel_flags = u32_at(file, PIXEL_FORMAT_OFFSET + 4);
    let four_cc = u32_at(file, PIXEL_FORMAT_OFFSET + 8);
    let bit_count = u32_at(file, PIXEL_FORMAT_OFFSET + 12);
    if pixel_flags & DDPF_FOUR_CC != 0 {
        return match four_cc {
            FOUR_CC_RGBA16F => Ok(DdsStorage::Rgba16F),
            FOUR_CC_RGBA32F => Ok(DdsStorage::Rgba32F),
            _ => Err(not_supported(format!(
                "DDS fourCC 0x{four_cc:08x} is not one of the uncompressed layouts this library reads."
            ))),
        };
    }
    let bgra_masks = (0..4)
        .all(|index| u32_at(file, PIXEL_FORMAT_OFFSET + 16 + index * 4) == BGRA8_MASKS[index]);
    if pixel_flags & DDPF_RGB != 0 && bit_count == BGRA8_BIT_COUNT && bgra_masks {
        return Ok(DdsStorage::Bgra8);
    }
    Err(not_supported(format!(
        "DDS pixel format flags 0x{pixel_flags:x} with {bit_count} bits is not one of the uncompressed layouts this library reads."
    )))
}

pub fn level_payloads(file: &[u8]) -> Result<DdsPayloads<'_>> {
    if file.len() < FILE_HEADER_LENGTH || &file[..4] != MAGIC {
        return Err(invalid_data("Not a DDS file."));
    }
    let size = u32_at(file, 4);
    if size != HEADER_SIZE {
        return Err(invalid_data(format!(
            "DDS header size {size}, expected {HEADER_SIZE}."
        )));
    }
    let (height, width, mip_count) = (u32_at(file, 12), u32_at(file, 16), u32_at(file, 28));
    if width == 0 || width > i32::MAX as u32 || height == 0 || height > i32::MAX as u32 {
        return Err(invalid_data(format!("DDS size {width}x{height}.")));
    }
    let (depth, caps2) = (u32_at(file, DEPTH_OFFSET), u32_at(file, CAPS2_OFFSET));
    if caps2 & (DDS_CAPS2_CUBEMAP | DDS_CAPS2_VOLUME) != 0 {
        return Err(not_supported(format!(
            "DDS caps2 at byte {CAPS2_OFFSET} is 0x{caps2:x}: cubemaps and volume textures are not supported."
        )));
    }
    if u32_at(file, 8) & DDSD_DEPTH != 0 && depth > 1 {
        return Err(not_supported(format!(
            "DDS depth at byte {DEPTH_OFFSET} is {depth}: volume textures are not supported."
        )));
    }
    let full_chain = mip_sizes(width as usize, height as usize)?.len();
    if mip_count as usize > full_chain {
        return Err(invalid_data(format!(
            "DDS mipmap count at byte {MIP_COUNT_OFFSET} is {mip_count}, but a {width}x{height} image has at most {full_chain} levels."
        )));
    }
    let storage = read_storage(file)?;
    let bytes_per_texel = CHANNELS * storage.bytes_per_channel();
    let mut offset = FILE_HEADER_LENGTH;
    let mut levels = Vec::new();
    for (level_width, level_height) in mip_sizes(width as usize, height as usize)?
        .into_iter()
        .take(mip_count.max(1) as usize)
    {
        let length = level_width
            .checked_mul(level_height)
            .and_then(|texels| texels.checked_mul(bytes_per_texel))
            .filter(|&length| length <= file.len() - offset)
            .ok_or_else(|| invalid_data("The DDS file ends inside its mip chain."))?;
        levels.push(DdsLevelPayload {
            width: level_width,
            height: level_height,
            bytes: &file[offset..offset + length],
        });
        offset += length;
    }
    Ok(DdsPayloads { storage, levels })
}

pub fn decode(file: &[u8]) -> Result<DdsImage> {
    let payloads = level_payloads(file)?;
    let levels = payloads
        .levels
        .iter()
        .map(|payload| {
            let pixels: Vec<f32> = match payloads.storage {
                DdsStorage::Bgra8 => payload
                    .bytes
                    .as_chunks::<CHANNELS>()
                    .0
                    .iter()
                    .flat_map(|texel| {
                        [texel[2], texel[1], texel[0], texel[3]].map(|byte| f32::from(byte) / 255.0)
                    })
                    .collect(),
                DdsStorage::Rgba16F => payload
                    .bytes
                    .as_chunks::<2>()
                    .0
                    .iter()
                    .map(|bytes| half::to_f32(u16::from_le_bytes(*bytes)))
                    .collect(),
                DdsStorage::Rgba32F => payload
                    .bytes
                    .as_chunks::<4>()
                    .0
                    .iter()
                    .map(|bytes| f32::from_le_bytes(*bytes))
                    .collect(),
            };
            RgbaImage {
                width: payload.width,
                height: payload.height,
                pixels,
            }
        })
        .collect();
    Ok(DdsImage {
        storage: payloads.storage,
        levels,
    })
}

pub fn read_file(path: impl AsRef<Path>) -> Result<DdsImage> {
    decode(&std::fs::read(path)?)
}

pub fn write_file(path: impl AsRef<Path>, storage: DdsStorage, levels: &[RgbaImage]) -> Result<()> {
    std::fs::write(path, encode(storage, levels)?)?;
    Ok(())
}
