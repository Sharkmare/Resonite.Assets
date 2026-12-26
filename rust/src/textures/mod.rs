pub mod animated_image;
pub mod animation_atlas;
pub mod dds;
pub mod gif;
pub mod half;
pub mod image_file;
pub mod jpeg;
pub mod metallic_map;
pub mod mip_chain;
pub mod pixel_image;
pub mod png;
pub mod webp;
mod webp_lossless;
mod webp_lossy;
mod webp_tables;

// .NET's Array.MaxLength, the largest image any of the three libraries holds.
pub(crate) const MAX_ARRAY_BYTES: u64 = 0x7FFF_FFC7;

pub(crate) fn read_uint24(bytes: &[u8]) -> usize {
    bytes[0] as usize | (bytes[1] as usize) << 8 | (bytes[2] as usize) << 16
}

pub use dds::{DdsImage, DdsStorage, RgbaImage};
pub use metallic_map::GltfMetallicMapOptions;
pub use mip_chain::{ChainSettings, ColourSpace, EdgeMode, MipFilter};
