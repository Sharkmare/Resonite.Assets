//! A Material document (class 21) and its saved properties, none interpreted.

use std::path::Path;

use super::documents::{UnityDocument, UnityFile, UnityReference};
use super::yaml::YamlNode;
use crate::error::{invalid_data, Result};

pub const MATERIAL_CLASS_ID: i32 = 21;
pub const NO_CUSTOM_RENDER_QUEUE: i32 = -1;

/// A pair of numbers kept as written, a texture's tiling or offset.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMaterialVector {
    pub x: String,
    pub y: String,
}

/// A texture slot: its texture, a null reference when the slot is empty, and its tiling and offset.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMaterialTexture {
    pub name: String,
    pub texture: UnityReference,
    pub scale: UnityMaterialVector,
    pub offset: UnityMaterialVector,
}

/// A float or int property, its value kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMaterialNumber {
    pub name: String,
    pub value: String,
}

/// A color or vector property, its four components kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMaterialColor {
    pub name: String,
    pub r: String,
    pub g: String,
    pub b: String,
    pub a: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMaterial {
    pub name: String,
    pub shader: Option<UnityReference>,
    pub parent: Option<UnityReference>,
    pub keywords: Vec<String>,
    pub invalid_keywords: Vec<String>,
    pub custom_render_queue: i32,
    pub lightmap_flags: i32,
    pub double_sided_gi: bool,
    pub enable_instancing_variants: bool,
    pub disabled_shader_passes: Vec<String>,
    pub string_tags: Vec<(String, String)>,
    pub textures: Vec<UnityMaterialTexture>,
    pub floats: Vec<UnityMaterialNumber>,
    pub ints: Vec<UnityMaterialNumber>,
    pub colors: Vec<UnityMaterialColor>,
}

impl UnityMaterial {
    pub fn read_file(path: impl AsRef<Path>) -> Result<UnityMaterial> {
        let path = path.as_ref();
        let source = path
            .file_name()
            .map_or_else(String::new, |name| name.to_string_lossy().into_owned());
        UnityMaterial::read(&UnityFile::read_file(path)?, &source)
    }

    /// The one Material document of a file, such as a .mat.
    pub fn read(file: &UnityFile, source: &str) -> Result<UnityMaterial> {
        let mut materials = file
            .documents
            .iter()
            .filter(|document| document.class_id == MATERIAL_CLASS_ID);
        let Some(first) = materials.next() else {
            return Err(invalid_data(format!(
                "{source}: holds no Material document (class 21)."
            )));
        };
        let others = materials.count();
        if others > 0 {
            return Err(invalid_data(format!(
                "{source}: holds {} Material documents, expected one.",
                others + 1
            )));
        }
        UnityMaterial::from_document(first, source)
    }

    pub fn from_document(document: &UnityDocument, source: &str) -> Result<UnityMaterial> {
        if document.stripped {
            return Err(invalid_data(format!(
                "{source}: the Material document is stripped, a stand-in for an object from a prefab source."
            )));
        }
        let fields = &document.fields;
        let saved = fields.get("m_SavedProperties");
        let keywords = match fields.get("m_ValidKeywords") {
            Some(node) => scalars(Some(node), "m_ValidKeywords", source)?,
            None => match fields.get("m_ShaderKeywords") {
                Some(list @ YamlNode::Sequence(_)) => {
                    scalars(Some(list), "m_ShaderKeywords", source)?
                }
                other => text(other, "m_ShaderKeywords", source)?
                    .unwrap_or_default()
                    .split(' ')
                    .filter(|word| !word.is_empty())
                    .map(str::to_owned)
                    .collect(),
            },
        };
        let mut textures = Vec::new();
        for (name, value) in section(saved, "m_TexEnvs", source)? {
            textures.push(texture(name, value, source)?);
        }
        let mut floats = Vec::new();
        for (name, value) in section(saved, "m_Floats", source)? {
            floats.push(number(name, value, source)?);
        }
        let mut ints = Vec::new();
        for (name, value) in section(saved, "m_Ints", source)? {
            ints.push(number(name, value, source)?);
        }
        let mut colors = Vec::new();
        for (name, value) in section(saved, "m_Colors", source)? {
            colors.push(color(name, value, source)?);
        }
        Ok(UnityMaterial {
            name: text(fields.get("m_Name"), "m_Name", source)?.unwrap_or_default(),
            shader: reference(fields.get("m_Shader"), "m_Shader", source)?,
            parent: reference(fields.get("m_Parent"), "m_Parent", source)?,
            keywords,
            invalid_keywords: scalars(
                fields.get("m_InvalidKeywords"),
                "m_InvalidKeywords",
                source,
            )?,
            custom_render_queue: integer(
                fields.get("m_CustomRenderQueue"),
                "m_CustomRenderQueue",
                NO_CUSTOM_RENDER_QUEUE,
                source,
            )?,
            lightmap_flags: integer(fields.get("m_LightmapFlags"), "m_LightmapFlags", 0, source)?,
            double_sided_gi: flag(fields.get("m_DoubleSidedGI"), "m_DoubleSidedGI", source)?,
            enable_instancing_variants: flag(
                fields.get("m_EnableInstancingVariants"),
                "m_EnableInstancingVariants",
                source,
            )?,
            disabled_shader_passes: scalars(
                fields.get("disabledShaderPasses"),
                "disabledShaderPasses",
                source,
            )?,
            string_tags: string_tag_map(fields.get("stringTagMap"), source)?,
            textures,
            floats,
            ints,
            colors,
        })
    }
}

/// One-key mappings, first and second pairs, or Unity 4 data entries.
fn section<'a>(
    saved: Option<&'a YamlNode>,
    section: &str,
    source: &str,
) -> Result<Vec<(&'a str, &'a YamlNode)>> {
    let refusal = || {
        invalid_data(format!(
            "{source}: m_SavedProperties.{section} is neither a list of one-key mappings or first and second pairs, nor Unity 4's repeated data entries."
        ))
    };
    let mut entries = Vec::new();
    match saved.and_then(|node| node.get(section)) {
        None => {}
        Some(YamlNode::Scalar(text)) if text.is_empty() => {}
        Some(YamlNode::Sequence(items)) => {
            for item in items {
                match item {
                    YamlNode::Mapping(pairs) if pairs.len() == 1 => {
                        entries.push((pairs[0].0.as_str(), &pairs[0].1));
                    }
                    YamlNode::Mapping(pairs) if pairs.len() == 2 => {
                        let name = item
                            .get("first")
                            .and_then(|first| first.get("name"))
                            .and_then(YamlNode::text);
                        match (name, item.get("second")) {
                            (Some(name), Some(second)) => entries.push((name, second)),
                            _ => return Err(refusal()),
                        }
                    }
                    _ => return Err(refusal()),
                }
            }
        }
        Some(YamlNode::Mapping(pairs)) => {
            for (key, value) in pairs {
                let name = value
                    .get("first")
                    .and_then(|first| first.get("name"))
                    .and_then(YamlNode::text);
                match (key.as_str(), name, value.get("second")) {
                    ("data", Some(name), Some(second)) => entries.push((name, second)),
                    _ => return Err(refusal()),
                }
            }
        }
        Some(_) => return Err(refusal()),
    }
    Ok(entries)
}

fn texture(name: &str, value: &YamlNode, source: &str) -> Result<UnityMaterialTexture> {
    let refusal = || {
        invalid_data(format!(
            "{source}: the texture slot '{name}' lacks m_Texture as a reference, or m_Scale or m_Offset as two numbers."
        ))
    };
    let slot = UnityReference::of(value.get("m_Texture")).ok_or_else(refusal)?;
    Ok(UnityMaterialTexture {
        name: name.to_owned(),
        texture: slot,
        scale: vector(value.get("m_Scale")).ok_or_else(refusal)?,
        offset: vector(value.get("m_Offset")).ok_or_else(refusal)?,
    })
}

fn vector(node: Option<&YamlNode>) -> Option<UnityMaterialVector> {
    let node = node?;
    Some(UnityMaterialVector {
        x: node.get("x")?.text()?.to_owned(),
        y: node.get("y")?.text()?.to_owned(),
    })
}

fn number(name: &str, value: &YamlNode, source: &str) -> Result<UnityMaterialNumber> {
    match value.text() {
        Some(text) => Ok(UnityMaterialNumber {
            name: name.to_owned(),
            value: text.to_owned(),
        }),
        None => Err(invalid_data(format!(
            "{source}: the value of '{name}' is not a scalar."
        ))),
    }
}

fn color(name: &str, value: &YamlNode, source: &str) -> Result<UnityMaterialColor> {
    let channel = |key: &str| value.get(key).and_then(YamlNode::text).map(str::to_owned);
    match (channel("r"), channel("g"), channel("b"), channel("a")) {
        (Some(r), Some(g), Some(b), Some(a)) => Ok(UnityMaterialColor {
            name: name.to_owned(),
            r,
            g,
            b,
            a,
        }),
        _ => Err(invalid_data(format!(
            "{source}: the color '{name}' lacks r, g, b or a."
        ))),
    }
}

fn text(node: Option<&YamlNode>, field: &str, source: &str) -> Result<Option<String>> {
    match node {
        None => Ok(None),
        Some(node) => node
            .text()
            .map(|text| Some(text.to_owned()))
            .ok_or_else(|| invalid_data(format!("{source}: {field} is not text."))),
    }
}

fn reference(node: Option<&YamlNode>, field: &str, source: &str) -> Result<Option<UnityReference>> {
    match node {
        None => Ok(None),
        Some(node) => UnityReference::of(Some(node))
            .map(Some)
            .ok_or_else(|| invalid_data(format!("{source}: {field} is not a reference."))),
    }
}

fn integer(node: Option<&YamlNode>, field: &str, absent: i32, source: &str) -> Result<i32> {
    let Some(node) = node else {
        return Ok(absent);
    };
    let digits = node
        .text()
        .map(|text| text.strip_prefix(['+', '-']).unwrap_or(text));
    match (node.text(), digits) {
        (Some(text), Some(digits))
            if !digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit()) =>
        {
            text.parse::<i32>()
                .map_err(|_| invalid_data(format!("{source}: {field} is not an integer.")))
        }
        _ => Err(invalid_data(format!(
            "{source}: {field} is not an integer."
        ))),
    }
}

fn flag(node: Option<&YamlNode>, field: &str, source: &str) -> Result<bool> {
    match integer(node, field, 0, source)? {
        0 => Ok(false),
        1 => Ok(true),
        _ => Err(invalid_data(format!("{source}: {field} is not 0 or 1."))),
    }
}

fn scalars(node: Option<&YamlNode>, field: &str, source: &str) -> Result<Vec<String>> {
    match node {
        None => Ok(Vec::new()),
        Some(YamlNode::Scalar(text)) if text.is_empty() => Ok(Vec::new()),
        Some(YamlNode::Sequence(items)) => items
            .iter()
            .map(|item| item.text().map(str::to_owned))
            .collect::<Option<Vec<_>>>()
            .ok_or_else(|| invalid_data(format!("{source}: {field} is not a list of text."))),
        Some(_) => Err(invalid_data(format!(
            "{source}: {field} is not a list of text."
        ))),
    }
}

fn string_tag_map(node: Option<&YamlNode>, source: &str) -> Result<Vec<(String, String)>> {
    match node {
        None => Ok(Vec::new()),
        Some(YamlNode::Scalar(text)) if text.is_empty() => Ok(Vec::new()),
        Some(YamlNode::Mapping(pairs)) => pairs
            .iter()
            .map(|(key, value)| value.text().map(|text| (key.clone(), text.to_owned())))
            .collect::<Option<Vec<_>>>()
            .ok_or_else(|| {
                invalid_data(format!("{source}: stringTagMap is not a mapping of text."))
            }),
        Some(_) => Err(invalid_data(format!(
            "{source}: stringTagMap is not a mapping of text."
        ))),
    }
}
