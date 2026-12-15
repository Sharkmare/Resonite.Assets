//! A glTF metallicRoughnessTexture as PBS_Metallic reads it: metallic in RGB, smoothness in alpha.
use crate::error::{invalid_argument, Result};
use crate::textures::dds::{RgbaImage, CHANNELS};

const RED: usize = 0;
const GREEN: usize = 1;
const BLUE: usize = 2;
const ALPHA: usize = 3;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct GltfMetallicMapOptions {
    // glTF's factors scale the texture's channels, both 1 when the material leaves them out.
    pub metallic_factor: f32,
    pub roughness_factor: f32,
    /// What the import makes of it instead (metallic-roughness-texture-misread).
    pub match_import: bool,
}

impl Default for GltfMetallicMapOptions {
    fn default() -> Self {
        Self {
            metallic_factor: 1.0,
            roughness_factor: 1.0,
            match_import: false,
        }
    }
}

fn require_factor(factor: f32, name: &str) -> Result<()> {
    if (0.0..=1.0).contains(&factor) {
        Ok(())
    } else {
        Err(invalid_argument(format!(
            "{name} is {factor}; glTF factors are between 0 and 1."
        )))
    }
}

pub fn from_gltf_metallic_roughness(
    metallic_roughness: &RgbaImage,
    options: &GltfMetallicMapOptions,
) -> Result<RgbaImage> {
    require_factor(options.metallic_factor, "metallic_factor")?;
    require_factor(options.roughness_factor, "roughness_factor")?;
    let pixels = metallic_roughness
        .pixels
        .as_chunks::<CHANNELS>()
        .0
        .iter()
        .flat_map(|texel| {
            let (metallic, roughness) = if options.match_import {
                (0.0, texel[RED])
            } else {
                (
                    texel[BLUE] * options.metallic_factor,
                    texel[GREEN] * options.roughness_factor,
                )
            };
            let mut mapped = [metallic; CHANNELS];
            mapped[ALPHA] = 1.0 - roughness;
            mapped
        })
        .collect();
    RgbaImage::from_pixels(metallic_roughness.width, metallic_roughness.height, pixels)
}
