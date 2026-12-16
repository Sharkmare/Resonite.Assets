//! The TextureImporter settings of a .meta as written, None where its Unity version lacks one.

use std::path::Path;

use super::documents::UnityFile;
use super::yaml::YamlNode;
use crate::error::{invalid_data, Result};

pub const SECTION_NAME: &str = "TextureImporter";

type Schema = &'static [(&'static str, &'static [&'static str])];

const SETTING_FIELDS: Schema = &[
    ("texture_type", &["textureType"]),
    ("texture_shape", &["textureShape"]),
    ("alpha_usage", &["alphaUsage"]),
    ("alpha_is_transparency", &["alphaIsTransparency"]),
    ("is_readable", &["isReadable"]),
    ("npot_scale", &["nPOTScale"]),
    ("streaming_mipmaps", &["streamingMipmaps"]),
    ("single_channel_component", &["singleChannelComponent"]),
    ("gray_scale_to_alpha", &["grayScaleToAlpha"]),
    ("generate_cubemap", &["generateCubemap"]),
    ("max_texture_size", &["maxTextureSize"]),
    ("texture_format", &["textureFormat"]),
    ("compression_quality", &["compressionQuality"]),
];
const MIPMAP_FIELDS: Schema = &[
    ("enable", &["mipmaps", "enableMipMap"]),
    ("mode", &["mipmaps", "mipMapMode"]),
    ("srgb", &["mipmaps", "sRGBTexture"]),
    ("linear", &["mipmaps", "linearTexture"]),
    ("preserve_coverage", &["mipmaps", "mipMapsPreserveCoverage"]),
    (
        "alpha_test_reference_value",
        &["mipmaps", "alphaTestReferenceValue"],
    ),
    ("fade_out", &["mipmaps", "fadeOut"]),
    ("border", &["mipmaps", "borderMipMap"]),
];
const SAMPLER_FIELDS: Schema = &[
    ("filter_mode", &["textureSettings", "filterMode"]),
    ("aniso", &["textureSettings", "aniso"]),
    ("mip_bias", &["textureSettings", "mipBias"]),
    ("wrap_mode", &["textureSettings", "wrapMode"]),
    ("wrap_u", &["textureSettings", "wrapU"]),
    ("wrap_v", &["textureSettings", "wrapV"]),
    ("wrap_w", &["textureSettings", "wrapW"]),
];
const NORMAL_MAP_FIELDS: Schema = &[
    ("convert_to_normal_map", &["bumpmap", "convertToNormalMap"]),
    ("height_scale", &["bumpmap", "heightScale"]),
    ("normal_map_filter", &["bumpmap", "normalMapFilter"]),
    ("flip_green_channel", &["bumpmap", "flipGreenChannel"]),
];
const SPRITE_FIELDS: Schema = &[
    ("mode", &["spriteMode"]),
    ("pixels_to_units", &["spritePixelsToUnits"]),
    ("mesh_type", &["spriteMeshType"]),
    ("extrude", &["spriteExtrude"]),
    (
        "generate_fallback_physics_shape",
        &["spriteGenerateFallbackPhysicsShape"],
    ),
    ("pivot_x", &["spritePivot", "x"]),
    ("pivot_y", &["spritePivot", "y"]),
    ("border_x", &["spriteBorder", "x"]),
    ("border_y", &["spriteBorder", "y"]),
    ("border_z", &["spriteBorder", "z"]),
    ("border_w", &["spriteBorder", "w"]),
];
const PLATFORM_FIELDS: Schema = &[
    ("build_target", &["buildTarget"]),
    ("max_texture_size", &["maxTextureSize"]),
    ("texture_format", &["textureFormat"]),
    ("texture_compression", &["textureCompression"]),
    ("compression_quality", &["compressionQuality"]),
    ("crunched_compression", &["crunchedCompression"]),
    ("overridden", &["overridden"]),
    ("resize_algorithm", &["resizeAlgorithm"]),
];

/// Named settings in the schema's order, a name's value None where the importer lacks the setting.
pub type UnityTextureFields = Vec<(String, Option<String>)>;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityTextureImporter {
    pub guid: String,
    pub serialized_version: Option<String>,
    pub settings: UnityTextureFields,
    pub mipmaps: UnityTextureFields,
    pub sampler: UnityTextureFields,
    pub normal_map: UnityTextureFields,
    pub sprite: UnityTextureFields,
    pub platforms: Vec<UnityTextureFields>,
}

impl UnityTextureImporter {
    pub fn read_file(path: impl AsRef<Path>) -> Result<UnityTextureImporter> {
        let path = path.as_ref();
        let source = path
            .file_name()
            .map_or_else(String::new, |name| name.to_string_lossy().into_owned());
        let meta = UnityFile::read_meta(&std::fs::read(path)?, &source)?;
        UnityTextureImporter::read(&meta, &source)
    }

    /// The importer of a .meta tree as `UnityFile::read_meta` returns it.
    pub fn read(meta: &YamlNode, source: &str) -> Result<UnityTextureImporter> {
        let Some(importer @ YamlNode::Mapping(_)) = meta.get(SECTION_NAME) else {
            return Err(invalid_data(format!(
                "{source}: holds no {SECTION_NAME} section."
            )));
        };
        let guid = meta
            .get("guid")
            .and_then(YamlNode::text)
            .filter(|guid| !guid.is_empty())
            .ok_or_else(|| invalid_data(format!("{source}: holds no guid.")))?;
        Ok(UnityTextureImporter {
            guid: guid.to_owned(),
            serialized_version: value(importer, &["serializedVersion"], source)?,
            settings: fields(importer, SETTING_FIELDS, source)?,
            mipmaps: fields(importer, MIPMAP_FIELDS, source)?,
            sampler: fields(importer, SAMPLER_FIELDS, source)?,
            normal_map: fields(importer, NORMAL_MAP_FIELDS, source)?,
            sprite: fields(importer, SPRITE_FIELDS, source)?,
            platforms: platforms(importer.get("platformSettings"), source)?,
        })
    }
}

fn fields(scope: &YamlNode, schema: Schema, source: &str) -> Result<UnityTextureFields> {
    schema
        .iter()
        .map(|(name, path)| Ok(((*name).to_owned(), value(scope, path, source)?)))
        .collect()
}

fn value(scope: &YamlNode, path: &[&str], source: &str) -> Result<Option<String>> {
    let mut node = scope;
    for (index, key) in path.iter().enumerate() {
        match node.get(key) {
            None => return Ok(None),
            Some(next) => node = next,
        }
        if index + 1 < path.len() && !matches!(node, YamlNode::Mapping(_)) {
            return Err(invalid_data(format!(
                "{source}: {SECTION_NAME}.{} is not a mapping.",
                path[..=index].join(".")
            )));
        }
    }
    node.text()
        .map(|text| Some(text.to_owned()))
        .ok_or_else(|| {
            invalid_data(format!(
                "{source}: {SECTION_NAME}.{} is not a scalar.",
                path.join(".")
            ))
        })
}

fn platforms(node: Option<&YamlNode>, source: &str) -> Result<Vec<UnityTextureFields>> {
    match node {
        None => Ok(Vec::new()),
        Some(YamlNode::Scalar(text)) if text.is_empty() => Ok(Vec::new()),
        Some(YamlNode::Sequence(items))
            if items
                .iter()
                .all(|item| matches!(item, YamlNode::Mapping(_))) =>
        {
            items
                .iter()
                .map(|item| fields(item, PLATFORM_FIELDS, source))
                .collect()
        }
        Some(_) => Err(invalid_data(format!(
            "{source}: {SECTION_NAME}.platformSettings is not a list of mappings."
        ))),
    }
}
