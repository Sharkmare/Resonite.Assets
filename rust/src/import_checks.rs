//! What Resonite's model import does to a glTF, glb or FBX file (catalog/import_findings.json).

use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use crate::error::{invalid_argument, invalid_data, invalid_operation, Result};
use crate::fbx::to_mesh::{
    self as fbx_to_mesh, as_integer, imported_shape_name, integers, kind, number_property,
    object_name, text_of, vector3_property, Scene,
};
use crate::fbx::FbxDocument;
use crate::fbx::{FbxBlendShapeLayout, FbxMeshOptions, FbxNode, FbxProperty};
use crate::gltf::file::{index_at, integer_of};
use crate::gltf::{to_mesh, GltfFile, GltfMeshOptions};
use crate::json::Json;
use crate::meshes::{BlendShape, Mesh};
use crate::values::Float3;

pub const NEGATIVE_TEXCOORD: &str = "negative-texcoord";
pub const TEXCOORD_NOT_UINT: &str = "texcoord-not-uint";
pub const NO_SCENE: &str = "no-scene";
pub const SKIN_WITHOUT_INVERSE_BIND_MATRICES: &str = "skin-without-inverse-bind-matrices";
pub const BONE_INFLUENCES_OVER_4: &str = "bone-influences-over-4";
pub const EMPTY_BLENDSHAPE_STRIPPED: &str = "empty-blendshape-stripped";
pub const DUPLICATE_BLENDSHAPE_NAME: &str = "duplicate-blendshape-name";
pub const MORPH_TARGET_WEIGHTS_IGNORED: &str = "morph-target-weights-ignored";
pub const VERTEX_COLOURS_LINEARISED_TWICE: &str = "vertex-colours-linearised-twice";
pub const NEUTRAL_BONE_VERTICES: &str = "neutral-bone-vertices";
pub const ACCESSOR_WITHOUT_BUFFER_VIEW: &str = "accessor-without-buffer-view";
pub const METALLIC_ROUGHNESS_FACTORS_IGNORED: &str = "metallic-roughness-factors-ignored";
pub const METALLIC_ROUGHNESS_TEXTURE_MISREAD: &str = "metallic-roughness-texture-misread";
pub const OCCLUSION_TEXTURE_IGNORED: &str = "occlusion-texture-ignored";
pub const ALPHA_MODE_IGNORED: &str = "alpha-mode-ignored";
pub const DOUBLE_SIDED_IGNORED: &str = "double-sided-ignored";
pub const UNLIT_IGNORED: &str = "unlit-ignored";
pub const NORMAL_SCALE_IGNORED: &str = "normal-scale-ignored";
pub const TEXTURE_TRANSFORM_IGNORED: &str = "texture-transform-ignored";
pub const TEXTURE_UV_SET_IGNORED: &str = "texture-uv-set-ignored";
pub const EMISSIVE_STRENGTH_IGNORED: &str = "emissive-strength-ignored";
pub const MATERIAL_EXTENSION_IGNORED: &str = "material-extension-ignored";
pub const SAMPLER_WRAP_MODE_LOST: &str = "sampler-wrap-mode-lost";
pub const SAMPLER_FILTER_IGNORED: &str = "sampler-filter-ignored";
pub const TEXTURE_WITHOUT_IMAGE: &str = "texture-without-image";
pub const UNNAMED_BLENDSHAPE: &str = "unnamed-blendshape";
pub const NEGATIVE_SCALE_NODE: &str = "negative-scale-node";
pub const EXPECTED_MATERIAL_MISSING: &str = "expected-material-missing";
pub const EXPECTED_TEXTURE_MISSING: &str = "expected-texture-missing";

const EXTENSION_TEXTURE_SLOTS: [(&str, &[&str]); 6] = [
    (
        "KHR_materials_pbrSpecularGlossiness",
        &["diffuseTexture", "specularGlossinessTexture"],
    ),
    (
        "KHR_materials_specular",
        &["specularTexture", "specularColorTexture"],
    ),
    (
        "KHR_materials_clearcoat",
        &[
            "clearcoatTexture",
            "clearcoatRoughnessTexture",
            "clearcoatNormalTexture",
        ],
    ),
    (
        "KHR_materials_sheen",
        &["sheenColorTexture", "sheenRoughnessTexture"],
    ),
    ("KHR_materials_transmission", &["transmissionTexture"]),
    ("KHR_materials_volume", &["thicknessTexture"]),
];

pub const FINDING_IDS: [&str; 29] = [
    NO_SCENE,
    NEGATIVE_TEXCOORD,
    TEXCOORD_NOT_UINT,
    SKIN_WITHOUT_INVERSE_BIND_MATRICES,
    BONE_INFLUENCES_OVER_4,
    EMPTY_BLENDSHAPE_STRIPPED,
    DUPLICATE_BLENDSHAPE_NAME,
    MORPH_TARGET_WEIGHTS_IGNORED,
    VERTEX_COLOURS_LINEARISED_TWICE,
    NEUTRAL_BONE_VERTICES,
    ACCESSOR_WITHOUT_BUFFER_VIEW,
    METALLIC_ROUGHNESS_FACTORS_IGNORED,
    METALLIC_ROUGHNESS_TEXTURE_MISREAD,
    OCCLUSION_TEXTURE_IGNORED,
    ALPHA_MODE_IGNORED,
    DOUBLE_SIDED_IGNORED,
    UNLIT_IGNORED,
    NORMAL_SCALE_IGNORED,
    TEXTURE_TRANSFORM_IGNORED,
    TEXTURE_UV_SET_IGNORED,
    EMISSIVE_STRENGTH_IGNORED,
    MATERIAL_EXTENSION_IGNORED,
    SAMPLER_WRAP_MODE_LOST,
    SAMPLER_FILTER_IGNORED,
    TEXTURE_WITHOUT_IMAGE,
    UNNAMED_BLENDSHAPE,
    NEGATIVE_SCALE_NODE,
    EXPECTED_MATERIAL_MISSING,
    EXPECTED_TEXTURE_MISSING,
];

// The material textures the engine maps, by the name of their texture info in glTF without "Texture".
pub const TEXTURE_SLOTS: [&str; 5] = [
    "baseColor",
    "metallicRoughness",
    "normal",
    "occlusion",
    "emissive",
];
const PBR_SLOTS: [&str; 2] = ["baseColor", "metallicRoughness"];

pub const BLOCKING: [&str; 5] = [
    NO_SCENE,
    NEGATIVE_TEXCOORD,
    TEXCOORD_NOT_UINT,
    SKIN_WITHOUT_INVERSE_BIND_MATRICES,
    ACCESSOR_WITHOUT_BUFFER_VIEW,
];

// MeshX.IsValidBlendshapeValue keeps a blendshape when some delta component reaches this.
const BLENDSHAPE_KEEP_THRESHOLD: f32 = 0.001;

// The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
const NEUTRAL_BONE_NAME: &str = "neutral_bone";

const SLOT_COUNT: usize = 4;

// PBS_Metallic.OnAwake sets these, and the engine's PBS material mapper never changes them.
const ENGINE_METALLIC: f32 = 0.0;
const ENGINE_ROUGHNESS: f32 = 0.75;

const REPEAT_WRAP: f32 = 10497.0;
const NEAREST_FILTER: f32 = 9728.0;
const UNLIT_EXTENSION: &str = "KHR_materials_unlit";
const EMISSIVE_STRENGTH_EXTENSION: &str = "KHR_materials_emissive_strength";
const TEXTURE_TRANSFORM_EXTENSION: &str = "KHR_texture_transform";

// A loss that follows only from a setting the user chose is not a finding.
#[derive(Clone, Debug, Default)]
pub struct ImportCheckOptions {
    // Off as in ModelImportSettings.PBS, and only with it on are vertex colours linearised twice.
    pub import_vertex_colours: bool,
    // Findings a client no longer has because a mod there fixes them, each a known finding id.
    pub fixed_findings: Vec<String>,
    // Required by the caller rather than the import, each with a texture in each of its slots.
    pub expected_materials: BTreeMap<String, Vec<String>>,
    // Blendshapes the caller agreed to lose to the import's strip, each a shape name or "mesh/shape".
    pub accepted_strips: Vec<String>,
    // A stripped blendshape whose largest delta component is under this is accepted as well.
    pub accept_strips_below: f32,
}

// A JSON object from material name to the array of texture slots it must have.
pub fn read_expected_materials(path: &Path) -> Result<BTreeMap<String, Vec<String>>> {
    let shape = || {
        invalid_data(format!(
            "{}: expected materials are a JSON object from material name to an array of texture slots.",
            path.display()
        ))
    };
    let Json::Object(materials) = Json::parse(&std::fs::read(path)?)? else {
        return Err(shape());
    };
    let mut expected = BTreeMap::new();
    for (material, slots) in materials {
        let Json::Array(slots) = slots else {
            return Err(invalid_data(format!(
                "{}: material '{material}' needs an array of texture slot names.",
                path.display()
            )));
        };
        let names: Option<Vec<String>> = slots
            .iter()
            .map(|slot| slot.as_str().map(str::to_owned))
            .collect();
        let Some(names) = names else {
            return Err(invalid_data(format!(
                "{}: material '{material}' needs an array of texture slot names.",
                path.display()
            )));
        };
        expected.insert(material, names);
    }
    Ok(expected)
}

// names lists what was counted, for the findings whose items have a name a caller acts on.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportFinding {
    pub id: String,
    pub count: usize,
    pub names: Vec<String>,
}

#[derive(Clone, Debug, Default)]
pub struct ImportCheckReport {
    pub findings: Vec<ImportFinding>,
}

impl ImportCheckReport {
    pub fn imports_at_all(&self) -> bool {
        !self.findings.iter().any(|finding| {
            BLOCKING.contains(&finding.id.as_str())
                || BLEND_FINDING_IDS.contains(&finding.id.as_str())
        })
    }
}

pub fn check_file(
    path: impl AsRef<Path>,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    check(&GltfFile::read_file(path)?, options)
}

pub fn check(file: &GltfFile, options: &ImportCheckOptions) -> Result<ImportCheckReport> {
    validate(options)?;

    let mut counts: BTreeMap<&str, usize> = FINDING_IDS.iter().map(|id| (*id, 0)).collect();
    let mut names: BTreeMap<&str, Vec<String>> =
        FINDING_IDS.iter().map(|id| (*id, Vec::new())).collect();
    *counts.get_mut(NO_SCENE).unwrap() = usize::from(default_scene(file).is_none());
    let imported = imported_nodes(file)?;
    check_texcoords(file, &imported, &mut counts, &mut names)?;
    *counts.get_mut(SKIN_WITHOUT_INVERSE_BIND_MATRICES).unwrap() = file
        .items("skins")
        .iter()
        .filter(|skin| skin.get("inverseBindMatrices").is_none())
        .count();
    check_accessor_data(file, &mut counts, &mut names)?;
    let meshes = drawn_meshes(file, &imported)?;
    let mut neutral = NeutralBones::new(file, &imported)?;
    for &mesh_index in &meshes {
        check_mesh(
            file,
            mesh_index,
            &mut neutral,
            options,
            &mut counts,
            &mut names,
        )?;
    }
    let materials = drawn_materials(file, &meshes)?;
    for &material_index in &materials {
        let material = file.item("materials", material_index)?;
        check_material(file, material_index, &mut counts)?;
        for slot in TEXTURE_SLOTS {
            if let Some(info) = texture_of(material, slot) {
                if !has_image(file, info)? {
                    let label = format!("{}/{slot}", label(material, material_index));
                    name(&mut counts, &mut names, TEXTURE_WITHOUT_IMAGE, label);
                }
            }
        }
    }
    for &node_index in &imported {
        let node = file.item("nodes", node_index)?;
        if mirrors(node, &format!("nodes[{node_index}]"))? {
            name(
                &mut counts,
                &mut names,
                NEGATIVE_SCALE_NODE,
                label(node, node_index),
            );
        }
    }
    check_expected_materials(file, &materials, options, &mut counts, &mut names)?;

    let fixed: HashSet<&str> = options.fixed_findings.iter().map(String::as_str).collect();
    Ok(ImportCheckReport {
        findings: FINDING_IDS
            .iter()
            .filter(|id| counts[*id] > 0 && !fixed.contains(*id))
            .map(|id| ImportFinding {
                id: (*id).to_owned(),
                count: counts[*id],
                names: names[*id].clone(),
            })
            .collect(),
    })
}

// Assimp imports the scene the file names, scene 0 when it names none, and refuses a file without it.
fn default_scene(file: &GltfFile) -> Option<usize> {
    let Some(Json::Array(scenes)) = file.root().get("scenes") else {
        return None;
    };
    let scene = match file.root().get("scene") {
        None => 0,
        Some(Json::Number(text)) if text == "-0" => 0,
        Some(Json::Number(text)) => text.parse::<u32>().ok()? as usize,
        Some(_) => return None,
    };
    (scene < scenes.len()).then_some(scene)
}

fn imported_nodes(file: &GltfFile) -> Result<BTreeSet<usize>> {
    let mut found = BTreeSet::new();
    let Some(scene) = default_scene(file) else {
        return Ok(found);
    };
    let mut pending = indices(file.item("scenes", scene)?.get("nodes"), "nodes")?;
    while let Some(node_index) = pending.pop() {
        if found.insert(node_index) {
            let children = file.item("nodes", node_index)?.get("children");
            pending.extend(indices(children, "children")?);
        }
    }
    Ok(found)
}

fn indices(array: Option<&Json>, key: &str) -> Result<Vec<usize>> {
    match array {
        Some(Json::Array(items)) => items.iter().map(|item| index_of(item, key)).collect(),
        _ => Ok(Vec::new()),
    }
}

// float4x4.Decompose rebuilds X from Y and Z, so a negative-determinant transform loses its mirror.
fn mirrors(node: &Json, at: &str) -> Result<bool> {
    let values = |key: &str| match node.get(key) {
        Some(Json::Array(items)) => items
            .iter()
            .enumerate()
            .map(|(index, item)| {
                Ok(narrowable(item, &format!("{at}.{key}[{index}]"))?.unwrap_or(0.0))
            })
            .collect::<Result<Vec<f64>>>()
            .map(Some),
        _ => Ok(None),
    };
    if let Some(m) = values("matrix")?.filter(|m| m.len() == 16) {
        return Ok(
            m[0] * (m[5] * m[10] - m[6] * m[9]) - m[4] * (m[1] * m[10] - m[2] * m[9])
                + m[8] * (m[1] * m[6] - m[2] * m[5])
                < 0.0,
        );
    }
    Ok(values("scale")?.is_some_and(|scale| scale.iter().product::<f64>() < 0.0))
}

fn narrowable(value: &Json, at: &str) -> Result<Option<f64>> {
    let Json::Number(text) = value else {
        return Ok(None);
    };
    let Ok(wide) = text.parse::<f64>() else {
        return Ok(None);
    };
    if (wide as f32).is_finite() {
        return Ok(Some(wide));
    }
    Err(invalid_data(format!(
        "{at} is {text}, which does not fit a 32-bit float."
    )))
}

fn number(value: &Json) -> Option<f64> {
    match value {
        Json::Number(text) => text.parse::<f64>().ok(),
        _ => None,
    }
}

fn check_accessor_data(
    file: &GltfFile,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) -> Result<()> {
    let mut empty = BTreeSet::new();
    let mut seen = HashSet::new();
    for (accessor, reading) in accessor_uses(file)? {
        let found = file.item("accessors", accessor)?;
        if found.get("bufferView").is_some() || found.get("sparse").is_some() {
            continue;
        }
        empty.insert(accessor);
        if seen.insert(reading.clone()) {
            names
                .get_mut(ACCESSOR_WITHOUT_BUFFER_VIEW)
                .unwrap()
                .push(reading);
        }
    }
    *counts.get_mut(ACCESSOR_WITHOUT_BUFFER_VIEW).unwrap() = empty.len();
    Ok(())
}

fn accessor_uses(file: &GltfFile) -> Result<Vec<(usize, String)>> {
    let mut uses = Vec::new();
    for (mesh_index, mesh) in file.items("meshes").iter().enumerate() {
        let Some(Json::Array(primitives)) = mesh.get("primitives") else {
            continue;
        };
        let shape_names = to_mesh::target_names(mesh);
        for primitive in primitives {
            let material = match primitive.get("material") {
                Some(value) => {
                    let index = index_of(value, "material")?;
                    label(file.item("materials", index)?, index)
                }
                None => "no material".to_owned(),
            };
            let owner = format!("{}/{material}", label(mesh, mesh_index));
            if let Some(Json::Object(attributes)) = primitive.get("attributes") {
                for (name, value) in attributes {
                    uses.push((index_of(value, name)?, format!("{owner}/{name}")));
                }
            }
            if let Some(indices) = primitive.get("indices") {
                uses.push((index_of(indices, "indices")?, format!("{owner}/indices")));
            }
            let Some(Json::Array(targets)) = primitive.get("targets") else {
                continue;
            };
            for (shape, target) in targets.iter().enumerate() {
                let shape_name = shape_names
                    .get(shape)
                    .filter(|name| !name.is_empty())
                    .cloned()
                    .unwrap_or_else(|| shape.to_string());
                if let Json::Object(attributes) = target {
                    for (name, value) in attributes {
                        uses.push((
                            index_of(value, name)?,
                            format!("{owner}/{shape_name}/{name}"),
                        ));
                    }
                }
            }
        }
    }
    Ok(uses)
}

// Assimp reads texCoord only in these places, and refuses the file for anything but a uint there.
fn check_texcoords<'a>(
    file: &GltfFile,
    imported: &BTreeSet<usize>,
    counts: &mut BTreeMap<&'a str, usize>,
    names: &mut BTreeMap<&'a str, Vec<String>>,
) -> Result<()> {
    for material_index in materials_assimp_reads(file, imported)? {
        let material = file.item("materials", material_index)?;
        for (slot, info) in read_texture_infos(file, material) {
            let Some(coordinate) = info.get("texCoord") else {
                continue;
            };
            if is_uint(coordinate) {
                continue;
            }
            let finding = if number(coordinate).is_some_and(|value| value < 0.0) {
                NEGATIVE_TEXCOORD
            } else {
                TEXCOORD_NOT_UINT
            };
            let label = format!("{}/{slot}", label(material, material_index));
            name(counts, names, finding, label);
        }
    }
    Ok(())
}

// Spelling counts: 0 and -0 are uints to the reader, 0.0 and 1e0 are not.
fn is_uint(value: &Json) -> bool {
    matches!(value, Json::Number(text) if text == "-0" || text.parse::<u32>().is_ok())
}

fn read_texture_infos<'a>(file: &GltfFile, material: &'a Json) -> Vec<(String, &'a Json)> {
    let mut infos: Vec<(String, &Json)> = TEXTURE_SLOTS
        .iter()
        .filter_map(|slot| texture_of(material, slot).map(|info| (slot.to_string(), info)))
        .collect();
    let used = |extension: &str| {
        matches!(file.root().get("extensionsUsed"), Some(Json::Array(names))
            if names.iter().any(|name| matches!(name, Json::String(text) if text == extension)))
    };
    for (extension, slots) in EXTENSION_TEXTURE_SLOTS {
        let owner = material
            .get("extensions")
            .and_then(|extensions| extensions.get(extension));
        let Some(owner) = owner.filter(|_| used(extension)) else {
            continue;
        };
        for slot in slots {
            if let Some(info @ Json::Object(_)) = owner.get(slot) {
                infos.push((format!("{extension}.{slot}"), info));
            }
        }
    }
    infos
}

// Assimp reads the default scene, every skin's joints and every animated node, with their children.
fn materials_assimp_reads(file: &GltfFile, imported: &BTreeSet<usize>) -> Result<BTreeSet<usize>> {
    let mut pending: Vec<usize> = imported.iter().copied().collect();
    for skin in file.items("skins") {
        pending.extend(indices(skin.get("joints"), "joints")?);
    }
    for animation in file.items("animations") {
        let Some(Json::Array(channels)) = animation.get("channels") else {
            continue;
        };
        for channel in channels {
            let target = channel.get("target").and_then(|target| target.get("node"));
            if let Some(target) = target {
                pending.push(index_of(target, "node")?);
            }
        }
    }
    let mut reached = BTreeSet::new();
    let mut materials = BTreeSet::new();
    while let Some(node_index) = pending.pop() {
        if !reached.insert(node_index) {
            continue;
        }
        let node = file.item("nodes", node_index)?;
        pending.extend(indices(node.get("children"), "children")?);
        let Some(mesh) = node.get("mesh") else {
            continue;
        };
        let mesh = file.item("meshes", index_of(mesh, "mesh")?)?;
        if let Some(Json::Array(primitives)) = mesh.get("primitives") {
            for primitive in primitives {
                if let Some(material) = primitive.get("material") {
                    materials.insert(index_of(material, "material")?);
                }
            }
        }
    }
    Ok(materials)
}

fn validate(options: &ImportCheckOptions) -> Result<()> {
    let unknown: Vec<&str> = options
        .fixed_findings
        .iter()
        .map(String::as_str)
        .filter(|id| !FINDING_IDS.contains(id))
        .collect();
    if !unknown.is_empty() {
        return Err(invalid_argument(format!(
            "Unknown finding ids: {}.",
            unknown.join(", ")
        )));
    }
    refuse_unknown_slots(options)?;
    if !options.accept_strips_below.is_finite() || options.accept_strips_below < 0.0 {
        return Err(invalid_argument(
            "accept_strips_below is a distance in mesh units, zero or more.",
        ));
    }
    Ok(())
}

fn name(
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
    id: &str,
    item: String,
) {
    *counts.get_mut(id).unwrap() += 1;
    names.get_mut(id).unwrap().push(item);
}

fn refuse_unknown_slots(options: &ImportCheckOptions) -> Result<()> {
    let unknown_slots: BTreeSet<&str> = options
        .expected_materials
        .values()
        .flatten()
        .map(String::as_str)
        .filter(|slot| !TEXTURE_SLOTS.contains(slot))
        .collect();
    if !unknown_slots.is_empty() {
        return Err(invalid_argument(format!(
            "Unknown texture slots: {}; known are {}.",
            unknown_slots.into_iter().collect::<Vec<_>>().join(", "),
            TEXTURE_SLOTS.join(", ")
        )));
    }
    Ok(())
}

// Texture connections the import carries to a material map, by slot.
const FBX_SLOT_OF_PROPERTY: [(&str, &str); 22] = [
    ("DiffuseColor", "baseColor"),
    ("Maya|TEX_color_map", "baseColor"),
    ("Maya|baseColor", "baseColor"),
    ("3dsMax|Parameters|base_color_map", "baseColor"),
    ("Maya|TEX_roughness_map", "metallicRoughness"),
    ("Maya|diffuseRoughness", "metallicRoughness"),
    ("3dsMax|Parameters|roughness_map", "metallicRoughness"),
    ("NormalMap", "normal"),
    ("Bump", "normal"),
    ("Maya|TEX_normal_map", "normal"),
    ("Maya|normalCamera", "normal"),
    ("3dsMax|Parameters|bump_map", "normal"),
    ("AmbientColor", "occlusion"),
    ("Maya|TEX_ao_map", "occlusion"),
    ("EmissiveColor", "emissive"),
    ("EmissiveFactor", "emissive"),
    ("Maya|TEX_emissive_map", "emissive"),
    ("Maya|emissionColor", "emissive"),
    ("ReflectionFactor", "metallicRoughness"),
    ("Maya|TEX_metallic_map", "metallicRoughness"),
    ("Maya|metalness", "metallicRoughness"),
    ("3dsMax|Parameters|metalness_map", "metallicRoughness"),
];
const FBX_METALLIC_PROPERTIES: [&str; 4] = [
    "ReflectionFactor",
    "Maya|TEX_metallic_map",
    "Maya|metalness",
    "3dsMax|Parameters|metalness_map",
];

// The import makes a material only for a mesh part, so one that no polygon uses never arrives.
fn fbx_drawn_materials<'document>(scene: &Scene<'document>) -> Result<Vec<&'document FbxNode>> {
    let mut drawn: Vec<&FbxNode> = Vec::new();
    for model in imported_models(scene) {
        let geometry = scene
            .children(model)
            .into_iter()
            .find(|child| child.name == "Geometry" && kind(child) == "Mesh");
        let Some(layer) = geometry.and_then(|geometry| geometry.child("LayerElementMaterial"))
        else {
            continue;
        };
        let mut indices = integers(layer.child("Materials"), "Materials")?.unwrap_or_default();
        if fbx_to_mesh::text(layer.child("MappingInformationType")) == Some("AllSame") {
            indices.truncate(1);
        } else {
            indices.sort_unstable();
            indices.dedup();
        }
        let materials: Vec<&FbxNode> = scene
            .children(model)
            .into_iter()
            .filter(|child| child.name == "Material")
            .collect();
        for index in indices {
            let found = usize::try_from(index)
                .ok()
                .and_then(|index| materials.get(index));
            if let Some(material) = found {
                if !drawn.iter().any(|seen| std::ptr::eq(*seen, *material)) {
                    drawn.push(material);
                }
            }
        }
    }
    Ok(drawn)
}

fn fbx_texture_properties<'document>(
    scene: &Scene<'document>,
    material: &FbxNode,
) -> Vec<&'document str> {
    scene
        .property_children(material)
        .into_iter()
        .filter(|(child, _)| child.name == "Texture")
        .map(|(_, property)| property)
        .collect()
}

fn check_fbx_material(
    scene: &Scene,
    material: &FbxNode,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) {
    let label = object_name(material);
    for property in fbx_texture_properties(scene, material) {
        let item = format!("{label}/{property}");
        if FBX_METALLIC_PROPERTIES.contains(&property) {
            name(counts, names, FBX_METALLIC_TEXTURE_IGNORED, item);
        } else if !FBX_SLOT_OF_PROPERTY
            .iter()
            .any(|(known, _)| *known == property)
        {
            name(counts, names, FBX_TEXTURE_IGNORED, item);
        }
    }
    if number_property(material, "Opacity").is_some_and(|opacity| opacity < 1.0) {
        name(counts, names, FBX_OPACITY_IGNORED, label);
    }
}

fn check_fbx_expected_materials(
    scene: &Scene,
    options: &ImportCheckOptions,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) -> Result<()> {
    let drawn = fbx_drawn_materials(scene)?;
    for (expected, slots) in &options.expected_materials {
        let found = drawn.iter().find(|node| object_name(node) == *expected);
        let Some(material) = found else {
            name(counts, names, EXPECTED_MATERIAL_MISSING, expected.clone());
            continue;
        };
        let connected = fbx_texture_properties(scene, material);
        for slot in TEXTURE_SLOTS {
            let filled = FBX_SLOT_OF_PROPERTY
                .iter()
                .any(|(property, filled)| *filled == slot && connected.contains(property));
            if slots.iter().any(|wanted| wanted == slot) && !filled {
                name(
                    counts,
                    names,
                    EXPECTED_TEXTURE_MISSING,
                    format!("{expected}/{slot}"),
                );
            }
        }
    }
    Ok(())
}

fn check_expected_materials(
    file: &GltfFile,
    materials: &BTreeSet<usize>,
    options: &ImportCheckOptions,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) -> Result<()> {
    let drawn = materials
        .iter()
        .map(|&index| file.item("materials", index))
        .collect::<Result<Vec<_>>>()?;
    for (expected, slots) in &options.expected_materials {
        let found = drawn.iter().find(|material| {
            material.get("name").and_then(Json::as_str) == Some(expected.as_str())
        });
        let Some(material) = found else {
            name(counts, names, EXPECTED_MATERIAL_MISSING, expected.clone());
            continue;
        };
        for slot in TEXTURE_SLOTS {
            if slots.iter().any(|wanted| wanted == slot) && texture_of(material, slot).is_none() {
                name(
                    counts,
                    names,
                    EXPECTED_TEXTURE_MISSING,
                    format!("{expected}/{slot}"),
                );
            }
        }
    }
    Ok(())
}

fn texture_of<'a>(material: &'a Json, slot: &str) -> Option<&'a Json> {
    let owner = if PBR_SLOTS.contains(&slot) {
        material.get("pbrMetallicRoughness")?
    } else {
        material
    };
    owner
        .get(&format!("{slot}Texture"))
        .filter(|info| matches!(info, Json::Object(_)))
}

// A texture with no source leaves the import nothing to load.
fn has_image(file: &GltfFile, info: &Json) -> Result<bool> {
    let Some(index) = info.get("index") else {
        return Ok(false);
    };
    Ok(file
        .item("textures", index_of(index, "index")?)?
        .get("source")
        .is_some())
}

fn label(element: &Json, index: usize) -> String {
    match element.get("name").and_then(Json::as_str) {
        Some(name) if !name.is_empty() => name.to_owned(),
        _ => index.to_string(),
    }
}

// ModelImporter.ImportNode builds only what an imported node places.
fn drawn_meshes(file: &GltfFile, imported: &BTreeSet<usize>) -> Result<BTreeSet<usize>> {
    let mut meshes = BTreeSet::new();
    for &node_index in imported {
        if let Some(mesh) = file.item("nodes", node_index)?.get("mesh") {
            meshes.insert(index_of(mesh, "mesh")?);
        }
    }
    Ok(meshes)
}

fn drawn_materials(file: &GltfFile, meshes: &BTreeSet<usize>) -> Result<BTreeSet<usize>> {
    let mut materials = BTreeSet::new();
    for &mesh_index in meshes {
        let mesh = file.item("meshes", mesh_index)?;
        if let Some(Json::Array(primitives)) = mesh.get("primitives") {
            for primitive in primitives {
                if let Some(material) = primitive.get("material") {
                    materials.insert(index_of(material, "material")?);
                }
            }
        }
    }
    Ok(materials)
}

// ModelImportSettings.PBS reads only the base and emissive colours and the typed texture slots.
fn check_material(file: &GltfFile, index: usize, counts: &mut BTreeMap<&str, usize>) -> Result<()> {
    let material = file.item("materials", index)?;
    let pbr = material.get("pbrMetallicRoughness");
    let extensions = material.get("extensions");
    let unlit = extensions
        .and_then(|found| found.get(UNLIT_EXTENSION))
        .is_some();
    let mut textures = Vec::new();
    let at = format!("materials[{index}]");
    texture_infos(material, &at, &mut textures);
    let mut samplers = Vec::new();
    for (path, info) in &textures {
        let texture_index = index_at(
            info.get("index").unwrap_or(&Json::Null),
            &format!("{path}.index"),
        )?;
        let texture = file.item("textures", texture_index)?;
        if let Some(sampler) = texture.get("sampler") {
            let chosen = index_at(sampler, &format!("textures[{texture_index}].sampler"))?;
            samplers.push((
                file.item("samplers", chosen)?,
                format!("samplers[{chosen}]"),
            ));
        }
    }
    let other_extension = match extensions {
        Some(Json::Object(properties)) => properties
            .iter()
            .any(|(name, _)| name != UNLIT_EXTENSION && name != EMISSIVE_STRENGTH_EXTENSION),
        _ => false,
    };
    let pbr_at = format!("{at}.pbrMetallicRoughness");
    let factors_ignored = !unlit
        && ((single(pbr, "metallicFactor", 1.0, &pbr_at)? != ENGINE_METALLIC)
            | (single(pbr, "roughnessFactor", 1.0, &pbr_at)? != ENGINE_ROUGHNESS));
    let normal_scaled = single(
        material.get("normalTexture"),
        "scale",
        1.0,
        &format!("{at}.normalTexture"),
    )? != 1.0;
    let mut second_uv_set = false;
    for (path, info) in &textures {
        second_uv_set |= single(Some(info), "texCoord", 0.0, path)? > 0.0;
    }
    let strengthened = single(
        extensions.and_then(|found| found.get(EMISSIVE_STRENGTH_EXTENSION)),
        "emissiveStrength",
        1.0,
        &format!("{at}.extensions.{EMISSIVE_STRENGTH_EXTENSION}"),
    )? != 1.0;
    let (mut wrap_lost, mut filter_ignored) = (false, false);
    for (sampler, sampler_at) in &samplers {
        let wrap_s = single(Some(sampler), "wrapS", REPEAT_WRAP, sampler_at)?;
        let wrap_t = single(Some(sampler), "wrapT", REPEAT_WRAP, sampler_at)?;
        wrap_lost |= wrap_s != REPEAT_WRAP || wrap_t != REPEAT_WRAP;
        filter_ignored |= single(Some(sampler), "magFilter", 0.0, sampler_at)? == NEAREST_FILTER;
    }
    let findings = [
        (METALLIC_ROUGHNESS_FACTORS_IGNORED, factors_ignored),
        (
            METALLIC_ROUGHNESS_TEXTURE_MISREAD,
            pbr.and_then(|found| found.get("metallicRoughnessTexture"))
                .is_some(),
        ),
        (
            OCCLUSION_TEXTURE_IGNORED,
            material.get("occlusionTexture").is_some(),
        ),
        (
            ALPHA_MODE_IGNORED,
            matches!(
                material.get("alphaMode").and_then(Json::as_str),
                Some("BLEND" | "MASK")
            ),
        ),
        (
            DOUBLE_SIDED_IGNORED,
            matches!(material.get("doubleSided"), Some(Json::Bool(true))),
        ),
        (UNLIT_IGNORED, unlit),
        (NORMAL_SCALE_IGNORED, normal_scaled),
        (
            TEXTURE_TRANSFORM_IGNORED,
            textures.iter().any(|(_, info)| {
                info.get("extensions")
                    .and_then(|found| found.get(TEXTURE_TRANSFORM_EXTENSION))
                    .is_some()
            }),
        ),
        (TEXTURE_UV_SET_IGNORED, second_uv_set),
        (EMISSIVE_STRENGTH_IGNORED, strengthened),
        (MATERIAL_EXTENSION_IGNORED, other_extension),
        (SAMPLER_WRAP_MODE_LOST, wrap_lost),
        (SAMPLER_FILTER_IGNORED, filter_ignored),
    ];
    for (id, found) in findings {
        if found {
            *counts.get_mut(id).unwrap() += 1;
        }
    }
    Ok(())
}

// Compared in single precision, as Assimp hands the engine a float.
fn single(parent: Option<&Json>, name: &str, fallback: f32, at: &str) -> Result<f32> {
    let Some(value) = parent.and_then(|found| found.get(name)) else {
        return Ok(fallback);
    };
    Ok(narrowable(value, &format!("{at}.{name}"))?.map_or(fallback, |wide| wide as f32))
}

// Searches every depth for "...Texture" keys, so the textures of material extensions count too.
fn texture_infos<'a>(element: &'a Json, at: &str, found: &mut Vec<(String, &'a Json)>) {
    if let Json::Object(properties) = element {
        for (name, value) in properties {
            if name.ends_with("Texture")
                && matches!(value, Json::Object(_))
                && value.get("index").is_some()
            {
                found.push((format!("{at}.{name}"), value));
            }
            texture_infos(value, &format!("{at}.{name}"), found);
        }
    }
}

fn index_of(value: &Json, key: &str) -> Result<usize> {
    usize::try_from(integer_of(value, key)?)
        .map_err(|_| invalid_data(format!("'{key}' is negative.")))
}

fn check_mesh(
    file: &GltfFile,
    mesh_index: usize,
    neutral: &mut NeutralBones,
    options: &ImportCheckOptions,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) -> Result<()> {
    let mesh_element = file.item("meshes", mesh_index)?;
    let Some(Json::Array(primitives)) = mesh_element.get("primitives") else {
        return Err(invalid_data(format!(
            "Mesh {mesh_index} has no primitives."
        )));
    };
    for primitive in primitives {
        let Some(attributes) = primitive.get("attributes") else {
            return Err(invalid_data(format!(
                "A primitive of mesh {mesh_index} has no attributes."
            )));
        };
        let position = attributes.get("POSITION").ok_or_else(|| {
            invalid_data(format!("A primitive of mesh {mesh_index} has no POSITION."))
        })?;
        let vertices = file.accessor_count(index_of(position, "POSITION")?)?;
        if options.import_vertex_colours && attributes.get("COLOR_0").is_some() {
            *counts.get_mut(VERTEX_COLOURS_LINEARISED_TWICE).unwrap() += vertices;
        }
        *counts.get_mut(NEUTRAL_BONE_VERTICES).unwrap() +=
            neutral_bone_weighted_vertices(file, neutral.joints_of(mesh_index)?, attributes)?;
    }
    if let Some(Json::Array(weights)) = mesh_element.get("weights") {
        for (at, weight) in weights.iter().enumerate() {
            let value = narrowable(weight, &format!("meshes[{mesh_index}].weights[{at}]"))?;
            *counts.get_mut(MORPH_TARGET_WEIGHTS_IGNORED).unwrap() +=
                usize::from(value.is_some_and(|value| value != 0.0));
        }
    }

    let conversion = to_mesh::convert(
        file,
        &GltfMeshOptions {
            mesh_index: Some(mesh_index),
            allowed_losses: to_mesh::LOSS_NAMES
                .iter()
                .map(|name| (*name).to_owned())
                .collect(),
            ..GltfMeshOptions::default()
        },
    )?;
    *counts.get_mut(BONE_INFLUENCES_OVER_4).unwrap() += conversion
        .losses
        .iter()
        .find(|loss| loss.name == to_mesh::BONE_INFLUENCES_OVER_4)
        .map_or(0, |loss| loss.count);
    let mesh = &conversion.mesh;
    let mesh_label = label(mesh_element, mesh_index);
    for shape in &mesh.blend_shapes {
        let largest = largest_delta(mesh, shape);
        let in_mesh = format!("{mesh_label}/{}", shape.name);
        let accepted = largest < options.accept_strips_below
            || options
                .accepted_strips
                .iter()
                .any(|accepted| *accepted == shape.name || *accepted == in_mesh);
        if largest < BLENDSHAPE_KEEP_THRESHOLD && !accepted {
            name(counts, names, EMPTY_BLENDSHAPE_STRIPPED, in_mesh);
        }
    }
    *counts.get_mut(UNNAMED_BLENDSHAPE).unwrap() += mesh
        .blend_shapes
        .iter()
        .filter(|shape| shape.name.is_empty())
        .count();
    // The conversion renames a duplicate as the import does, so a renamed shape was a duplicate.
    let file_names = to_mesh::target_names(mesh_element);
    *counts.get_mut(DUPLICATE_BLENDSHAPE_NAME).unwrap() += mesh
        .blend_shapes
        .iter()
        .enumerate()
        .filter(|(index, shape)| shape.name != file_names.get(*index).map_or("", String::as_str))
        .count();
    Ok(())
}

fn neutral_bone_weighted_vertices(
    file: &GltfFile,
    neutral: &BTreeSet<usize>,
    attributes: &Json,
) -> Result<usize> {
    let (Some(joints), Some(weights)) = (attributes.get("JOINTS_0"), attributes.get("WEIGHTS_0"))
    else {
        return Ok(0);
    };
    if neutral.is_empty() {
        return Ok(0);
    }
    let joints = file.read_unsigned(index_of(joints, "JOINTS_0")?)?;
    let weights = file.read_floats(index_of(weights, "WEIGHTS_0")?)?;
    Ok(joints
        .as_chunks::<SLOT_COUNT>()
        .0
        .iter()
        .zip(weights.as_chunks::<SLOT_COUNT>().0)
        .filter(|(joints, weights)| {
            joints
                .iter()
                .zip(weights.iter())
                .any(|(joint, weight)| neutral.contains(&(*joint as usize)) && *weight > 0.0)
        })
        .count())
}

// Assimp makes bones only from a node's skin, so a mesh no skinned node places imports rigid.
struct NeutralBones<'file> {
    file: &'file GltfFile,
    skins_of_mesh: HashMap<usize, Vec<&'file Json>>,
    joints_of_mesh: HashMap<usize, BTreeSet<usize>>,
    joints_of_skin: HashMap<usize, Vec<usize>>,
}

impl<'file> NeutralBones<'file> {
    fn new(file: &'file GltfFile, imported: &BTreeSet<usize>) -> Result<Self> {
        let mut skins_of_mesh: HashMap<usize, Vec<&Json>> = HashMap::new();
        for &node_index in imported {
            let node = file.item("nodes", node_index)?;
            if let (Some(mesh), Some(skin)) = (node.get("mesh"), node.get("skin")) {
                skins_of_mesh
                    .entry(index_of(mesh, "mesh")?)
                    .or_default()
                    .push(skin);
            }
        }
        Ok(Self {
            file,
            skins_of_mesh,
            joints_of_mesh: HashMap::new(),
            joints_of_skin: HashMap::new(),
        })
    }

    fn joints_of(&mut self, mesh_index: usize) -> Result<&BTreeSet<usize>> {
        if !self.joints_of_mesh.contains_key(&mesh_index) {
            let mut found = BTreeSet::new();
            for skin in self.skins_of_mesh.get(&mesh_index).into_iter().flatten() {
                let skin_index = index_of(skin, "skin")?;
                if !self.joints_of_skin.contains_key(&skin_index) {
                    let named = named_joints(self.file, skin_index)?;
                    self.joints_of_skin.insert(skin_index, named);
                }
                found.extend(&self.joints_of_skin[&skin_index]);
            }
            self.joints_of_mesh.insert(mesh_index, found);
        }
        Ok(&self.joints_of_mesh[&mesh_index])
    }
}

fn named_joints(file: &GltfFile, skin_index: usize) -> Result<Vec<usize>> {
    let mut named = Vec::new();
    if let Some(Json::Array(joints)) = file.item("skins", skin_index)?.get("joints") {
        for (joint, joint_node) in joints.iter().enumerate() {
            let joint_node = file.item("nodes", index_of(joint_node, "joints")?)?;
            if joint_node.get("name").and_then(Json::as_str) == Some(NEUTRAL_BONE_NAME) {
                named.push(joint);
            }
        }
    }
    Ok(named)
}

// The largest delta component MeshX.StripEmptyBlendshapes measures (docs/formats/gltf.md).
fn largest_delta(mesh: &Mesh, shape: &BlendShape) -> f32 {
    let count = mesh.vertex_count();
    let mut largest = 0.0f32;
    for frame in &shape.frames {
        let positions = frame.dense_positions(count);
        let normals = if shape.has_normals {
            frame.dense_normals(count)
        } else {
            None
        };
        for vertex in 0..count {
            let base = mesh.positions[vertex];
            largest = larger(
                largest,
                largest_component(subtract(add(base, positions[vertex]), base)),
            );
            if let (Some(normals), Some(base_normals)) = (&normals, &mesh.normals) {
                let base_normal = base_normals[vertex];
                largest = larger(
                    largest,
                    largest_component(subtract(
                        normalized(add(base_normal, normals[vertex])),
                        normalized(base_normal),
                    )),
                );
            }
        }
    }
    largest
}

// A NaN never reaches the engine's threshold, so it never becomes the largest.
fn larger(largest: f32, value: f32) -> f32 {
    if value > largest {
        value
    } else {
        largest
    }
}

// MathX.Max of three values, whose answer for a NaN depends on which axis holds it.
fn largest_component(delta: Float3) -> f32 {
    let (x, y, z) = (delta.x.abs(), delta.y.abs(), delta.z.abs());
    if y > x {
        if y > z {
            y
        } else {
            z
        }
    } else if x > z {
        x
    } else {
        z
    }
}

fn add(left: Float3, right: Float3) -> Float3 {
    Float3::new(left.x + right.x, left.y + right.y, left.z + right.z)
}

fn subtract(left: Float3, right: Float3) -> Float3 {
    Float3::new(left.x - right.x, left.y - right.y, left.z - right.z)
}

// float3.Normalized: zero stays zero, anything else is scaled by 1 / sqrt(x*x + y*y + z*z).
fn normalized(value: Float3) -> Float3 {
    if value.x == 0.0 && value.y == 0.0 && value.z == 0.0 {
        return value;
    }
    let scale = 1.0 / (value.x * value.x + value.y * value.y + value.z * value.z).sqrt();
    Float3::new(value.x * scale, value.y * scale, value.z * scale)
}

pub const BLEND_WITHOUT_BLENDER: &str = "blend-without-blender";
pub const BLEND_EXPORT_FAILED: &str = "blend-export-failed";
pub const BLEND_FINDING_IDS: [&str; 2] = [BLEND_WITHOUT_BLENDER, BLEND_EXPORT_FAILED];

// Where Elements.Assets.BlenderInterface looks for Blender after the client's Tools\Blender.
pub const ENGINE_SEARCH_LOCATIONS: [&str; 3] = [
    r"C:\Program Files",
    r"C:\Program Files (x86)",
    r"C:\Program Files (x86)\Steam\steamapps\common\Blender",
];
const BLENDER_EXECUTABLE: &str = "blender.exe";
const FOUNDATION_FOLDER: &str = "blender foundation";
const DEFAULT_CLIENT_DIRECTORY: &str = r"C:\Program Files (x86)\Steam\steamapps\common\Resonite";
const DEFAULT_EXPORT_TIMEOUT: Duration = Duration::from_secs(600);
const EXPORT_POLL_INTERVAL: Duration = Duration::from_millis(50);

pub fn all_finding_ids() -> Vec<&'static str> {
    BLEND_FINDING_IDS
        .iter()
        .chain(FINDING_IDS.iter())
        .chain(FBX_FINDING_IDS.iter())
        .copied()
        .collect()
}

// Finds Blender where BlenderInterface does, in the file system's unsorted directory order.
pub fn find_blender(client_directory: &Path, search_locations: &[PathBuf]) -> Option<PathBuf> {
    let local = client_directory
        .join("Tools")
        .join("Blender")
        .join(BLENDER_EXECUTABLE);
    if local.is_file() {
        return Some(local);
    }
    for location in search_locations {
        if !location.is_dir() {
            continue;
        }
        if !location
            .to_string_lossy()
            .to_lowercase()
            .contains("blender")
        {
            if let Some(found) = in_foundation_folder(location) {
                return Some(found);
            }
        }
        let direct = location.join(BLENDER_EXECUTABLE);
        if direct.is_file() {
            return Some(direct);
        }
    }
    None
}

fn in_foundation_folder(location: &Path) -> Option<PathBuf> {
    for foundation in std::fs::read_dir(location).ok()?.flatten() {
        let is_foundation = foundation
            .file_name()
            .to_string_lossy()
            .to_lowercase()
            .contains(FOUNDATION_FOLDER);
        if !is_foundation || !foundation.path().is_dir() {
            continue;
        }
        for version in std::fs::read_dir(foundation.path()).ok()?.flatten() {
            let candidate = version.path().join(BLENDER_EXECUTABLE);
            if version.path().is_dir() && candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

pub fn engine_search_locations() -> Vec<PathBuf> {
    ENGINE_SEARCH_LOCATIONS.iter().map(PathBuf::from).collect()
}

#[derive(Clone, Debug)]
pub struct BlendCheckOptions {
    pub import: ImportCheckOptions,
    // The Blender to export with, found the way the engine finds it when left out.
    pub blender: Option<PathBuf>,
    // The folder the client runs from, whose Tools\Blender the engine looks in first.
    pub client_directory: PathBuf,
    pub search_locations: Vec<PathBuf>,
    // The engine waits for Blender without a limit, but a check gives up after this and fails.
    pub export_timeout: Duration,
}

impl Default for BlendCheckOptions {
    fn default() -> Self {
        BlendCheckOptions {
            import: ImportCheckOptions::default(),
            blender: None,
            client_directory: PathBuf::from(
                std::env::var("RESONITE_DIR")
                    .unwrap_or_else(|_| DEFAULT_CLIENT_DIRECTORY.to_owned()),
            ),
            search_locations: engine_search_locations(),
            export_timeout: DEFAULT_EXPORT_TIMEOUT,
        }
    }
}

#[derive(Clone, Debug)]
pub struct BlendImportReport {
    pub blender: Option<PathBuf>,
    pub export_exit_code: Option<i32>,
    pub report: ImportCheckReport,
}

// The two-line script of BlenderInterface.ExportToGLTF, with its path escaping.
pub fn export_script(output: &str) -> String {
    let escaped = output.replace('/', "\\").replace('\\', "\\\\");
    let text: String = escaped
        .encode_utf16()
        .map(|unit| match char::from_u32(u32::from(unit)) {
            Some(character) if unit <= 0x7F => character.to_string(),
            _ => format!("\\u{unit:04x}"),
        })
        .collect();
    format!("import bpy\nbpy.ops.export_scene.gltf(filepath=u\"{text}\")")
}

// Returns Blender's exit code, and the glb exists only if the export worked.
pub fn export_to_glb(
    blender: &Path,
    blend_path: &Path,
    glb_path: &Path,
    timeout: Duration,
) -> Result<i32> {
    let input = std::path::absolute(blend_path)?;
    let output = std::path::absolute(glb_path)?;
    let script = output.with_extension("export.py");
    std::fs::write(&script, export_script(&output.to_string_lossy()))?;
    let exit_code = run_blender(blender, &input, &script, timeout);
    let _ = std::fs::remove_file(&script);
    exit_code
}

fn run_blender(blender: &Path, input: &Path, script: &Path, timeout: Duration) -> Result<i32> {
    let mut child = Command::new(blender)
        .arg("--disable-autoexec")
        .arg(input)
        .arg("--background")
        .arg("--python")
        .arg(script)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let started = Instant::now();
    loop {
        if let Some(status) = child.try_wait()? {
            return Ok(status.code().unwrap_or(-1));
        }
        if started.elapsed() > timeout {
            let _ = child.kill();
            let _ = child.wait();
            return Err(invalid_operation(format!(
                "Blender did not finish exporting {} within {timeout:?}.",
                input.display()
            )));
        }
        std::thread::sleep(EXPORT_POLL_INTERVAL);
    }
}

pub fn check_blend(blend_path: &Path, options: &BlendCheckOptions) -> Result<BlendImportReport> {
    if !blend_path.is_file() {
        return Err(std::io::Error::new(
            std::io::ErrorKind::NotFound,
            format!("No such .blend file: {}", blend_path.display()),
        )
        .into());
    }
    let known = all_finding_ids();
    let fixed = &options.import.fixed_findings;
    let unknown: Vec<&str> = fixed
        .iter()
        .map(String::as_str)
        .filter(|id| !known.contains(id))
        .collect();
    if !unknown.is_empty() {
        return Err(invalid_argument(format!(
            "Unknown finding ids: {}.",
            unknown.join(", ")
        )));
    }
    let gltf_options = ImportCheckOptions {
        fixed_findings: fixed
            .iter()
            .filter(|id| FINDING_IDS.contains(&id.as_str()))
            .cloned()
            .collect(),
        ..options.import.clone()
    };

    let blender = options
        .blender
        .clone()
        .or_else(|| find_blender(&options.client_directory, &options.search_locations));
    let Some(blender) = blender else {
        return Ok(BlendImportReport {
            blender: None,
            export_exit_code: None,
            report: only(BLEND_WITHOUT_BLENDER, fixed),
        });
    };
    let folder = scratch_folder()?;
    let glb = folder.join("export.glb");
    let outcome =
        export_to_glb(&blender, blend_path, &glb, options.export_timeout).and_then(|exit_code| {
            let report = if glb.is_file() {
                check_file(&glb, &gltf_options)?
            } else {
                only(BLEND_EXPORT_FAILED, fixed)
            };
            Ok((exit_code, report))
        });
    let _ = std::fs::remove_dir_all(&folder);
    let (exit_code, report) = outcome?;
    Ok(BlendImportReport {
        blender: Some(blender),
        export_exit_code: Some(exit_code),
        report,
    })
}

fn only(id: &str, fixed: &[String]) -> ImportCheckReport {
    ImportCheckReport {
        findings: if fixed.iter().any(|fixed_id| fixed_id == id) {
            Vec::new()
        } else {
            vec![ImportFinding {
                id: id.to_owned(),
                count: 1,
                names: Vec::new(),
            }]
        },
    }
}

fn scratch_folder() -> Result<PathBuf> {
    static NEXT: AtomicU64 = AtomicU64::new(0);
    let folder = std::env::temp_dir().join(format!(
        "resonite-assets-blend-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, Ordering::Relaxed)
    ));
    std::fs::create_dir_all(&folder)?;
    Ok(folder)
}

pub const FBX_IN_BETWEEN_SHAPES_SPLIT: &str = "fbx-in-between-shapes-split";
pub const FBX_SHAPE_WITHOUT_NORMALS_DROPPED: &str = "fbx-shape-without-normals-dropped";
pub const FBX_BLENDSHAPE_RENAMED: &str = "fbx-blendshape-renamed";
pub const FBX_UNNAMED_BLENDSHAPE: &str = "fbx-unnamed-blendshape";
pub const FBX_ANIMATION_TIME_SCALED: &str = "fbx-animation-time-scaled";
pub const FBX_TEXTURE_IGNORED: &str = "fbx-texture-ignored";
pub const FBX_METALLIC_TEXTURE_IGNORED: &str = "fbx-metallic-texture-ignored";
pub const FBX_OPACITY_IGNORED: &str = "fbx-opacity-ignored";
pub const FBX_FINDING_IDS: [&str; 8] = [
    FBX_IN_BETWEEN_SHAPES_SPLIT,
    FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
    FBX_BLENDSHAPE_RENAMED,
    FBX_UNNAMED_BLENDSHAPE,
    FBX_TEXTURE_IGNORED,
    FBX_METALLIC_TEXTURE_IGNORED,
    FBX_OPACITY_IGNORED,
    FBX_ANIMATION_TIME_SCALED,
];
/// Every finding the FBX check reports, the glTF ones it shares included, in the catalog's order.
pub const FBX_CHECK_FINDING_IDS: [&str; 14] = [
    BONE_INFLUENCES_OVER_4,
    EMPTY_BLENDSHAPE_STRIPPED,
    DUPLICATE_BLENDSHAPE_NAME,
    FBX_IN_BETWEEN_SHAPES_SPLIT,
    FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
    FBX_BLENDSHAPE_RENAMED,
    FBX_UNNAMED_BLENDSHAPE,
    FBX_TEXTURE_IGNORED,
    FBX_METALLIC_TEXTURE_IGNORED,
    FBX_OPACITY_IGNORED,
    FBX_ANIMATION_TIME_SCALED,
    NEGATIVE_SCALE_NODE,
    EXPECTED_MATERIAL_MISSING,
    EXPECTED_TEXTURE_MISSING,
];

// What the model import does to the blendshapes, skins and node transforms of an FBX file.
pub fn check_fbx_file(
    path: impl AsRef<Path>,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    check_fbx(&FbxDocument::read_file(path)?, options)
}

pub fn check_fbx(
    document: &FbxDocument,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    validate_fbx(options)?;
    let scene = Scene::new(document);
    let mut counts: BTreeMap<&str, usize> =
        FBX_CHECK_FINDING_IDS.iter().map(|id| (*id, 0)).collect();
    let mut names: BTreeMap<&str, Vec<String>> = FBX_CHECK_FINDING_IDS
        .iter()
        .map(|id| (*id, Vec::new()))
        .collect();
    for model in scene
        .objects
        .iter()
        .filter(|node| node.name == "Model" && kind(node) == "Mesh")
    {
        if let Some(geometry) = scene
            .children(model)
            .into_iter()
            .find(|child| child.name == "Geometry" && kind(child) == "Mesh")
        {
            check_fbx_geometry(&scene, model, geometry, options, &mut counts, &mut names)?;
        }
    }
    for stack in scene.objects.iter().filter(|node| {
        node.name == "AnimationStack" && fbx_stack_holds_transform_keys(document, &scene, node)
    }) {
        name(
            &mut counts,
            &mut names,
            FBX_ANIMATION_TIME_SCALED,
            object_name(stack),
        );
    }
    for model in imported_models(&scene) {
        if fbx_mirrors(model)? {
            name(
                &mut counts,
                &mut names,
                NEGATIVE_SCALE_NODE,
                object_name(model),
            );
        }
    }
    for material in fbx_drawn_materials(&scene)? {
        check_fbx_material(&scene, material, &mut counts, &mut names);
    }
    check_fbx_expected_materials(&scene, options, &mut counts, &mut names)?;
    Ok(ImportCheckReport {
        findings: FBX_CHECK_FINDING_IDS
            .iter()
            .filter(|id| {
                counts[**id] > 0 && !options.fixed_findings.iter().any(|fixed| fixed == **id)
            })
            .map(|id| ImportFinding {
                id: (*id).to_owned(),
                count: counts[*id],
                names: names[*id].clone(),
            })
            .collect(),
    })
}

fn validate_fbx(options: &ImportCheckOptions) -> Result<()> {
    let known = all_finding_ids();
    let unknown: BTreeSet<&str> = options
        .fixed_findings
        .iter()
        .map(String::as_str)
        .filter(|id| !known.contains(id))
        .collect();
    if !unknown.is_empty() {
        return Err(invalid_argument(format!(
            "Unknown finding ids: {}.",
            unknown.into_iter().collect::<Vec<_>>().join(", ")
        )));
    }
    refuse_unknown_slots(options)?;
    if !options.accept_strips_below.is_finite() || options.accept_strips_below < 0.0 {
        return Err(invalid_argument(
            "accept_strips_below is a distance in mesh units, zero or more.",
        ));
    }
    Ok(())
}

struct ImportedShape<'document> {
    channel: &'document FbxNode,
    shape: &'document FbxNode,
    shapes_in_channel: usize,
}

fn check_fbx_geometry(
    scene: &Scene,
    model: &FbxNode,
    geometry: &FbxNode,
    options: &ImportCheckOptions,
    counts: &mut BTreeMap<&str, usize>,
    names: &mut BTreeMap<&str, Vec<String>>,
) -> Result<()> {
    let geometry_label = object_name(geometry);
    let mut shapes = Vec::new();
    for deformer in scene.children_of_kind(geometry, "Deformer", "BlendShape") {
        for channel in scene.children_of_kind(deformer, "Deformer", "BlendShapeChannel") {
            let in_channel = scene.children_of_kind(channel, "Geometry", "Shape");
            if in_channel.len() > 1 {
                name(
                    counts,
                    names,
                    FBX_IN_BETWEEN_SHAPES_SPLIT,
                    format!("{geometry_label}/{}", object_name(channel)),
                );
            }
            let shapes_in_channel = in_channel.len();
            shapes.extend(in_channel.into_iter().map(|shape| ImportedShape {
                channel,
                shape,
                shapes_in_channel,
            }));
        }
    }
    for imported in shapes
        .iter()
        .filter(|imported| !fbx_shape_arrives(imported.shape))
    {
        name(
            counts,
            names,
            FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
            format!(
                "{geometry_label}/{}.{}",
                object_name(imported.channel),
                object_name(imported.shape)
            ),
        );
    }

    let conversion = fbx_to_mesh::convert_model(
        scene,
        model,
        &FbxMeshOptions {
            allowed_losses: fbx_to_mesh::LOSS_NAMES
                .iter()
                .map(|name| (*name).to_owned())
                .collect(),
            blend_shape_layout: FbxBlendShapeLayout::PerShapeAsImported,
            ..FbxMeshOptions::default()
        },
    )?;
    *counts.get_mut(BONE_INFLUENCES_OVER_4).unwrap() += conversion
        .losses
        .iter()
        .find(|loss| loss.name == fbx_to_mesh::BONE_INFLUENCES_OVER_4)
        .map_or(0, |loss| loss.count);

    // The import drops a shape without normals before renaming duplicates.
    let mut taken = HashSet::new();
    for (index, imported) in shapes.iter().enumerate() {
        if !fbx_shape_arrives(imported.shape) {
            continue;
        }
        let written = format!(
            "{}.{}",
            imported_shape_name(imported.channel),
            imported_shape_name(imported.shape)
        );
        let mut imported_name = written.clone();
        while !taken.insert(imported_name.clone()) {
            imported_name.push('_');
        }
        if imported_name != written {
            *counts.get_mut(DUPLICATE_BLENDSHAPE_NAME).unwrap() += 1;
        }
        if object_name(imported.channel).is_empty() || object_name(imported.shape).is_empty() {
            name(
                counts,
                names,
                FBX_UNNAMED_BLENDSHAPE,
                format!("{geometry_label}/{imported_name}"),
            );
        }
        if imported.shapes_in_channel == 1 {
            name(
                counts,
                names,
                FBX_BLENDSHAPE_RENAMED,
                format!("{geometry_label}/{}", object_name(imported.channel)),
            );
        }
        let largest = largest_delta(&conversion.mesh, &conversion.mesh.blend_shapes[index]);
        let in_geometry = format!("{geometry_label}/{imported_name}");
        let accepted = largest < options.accept_strips_below
            || options
                .accepted_strips
                .iter()
                .any(|accepted| *accepted == imported_name || *accepted == in_geometry);
        if largest < BLENDSHAPE_KEEP_THRESHOLD && !accepted {
            name(counts, names, EMPTY_BLENDSHAPE_STRIPPED, in_geometry);
        }
    }
    Ok(())
}

// Assimp's ShapeGeometry skips a shape that lacks Indexes, Vertices or Normals.
fn fbx_shape_arrives(shape: &FbxNode) -> bool {
    shape.child("Normals").is_some()
}

const FBX_TRANSFORM_PROPERTIES: [&str; 3] = ["Lcl Translation", "Lcl Rotation", "Lcl Scaling"];

fn fbx_stack_holds_transform_keys(document: &FbxDocument, scene: &Scene, stack: &FbxNode) -> bool {
    let transform_curve_nodes: HashSet<i64> = document
        .node("Connections")
        .map_or(&[][..], |node| node.children.as_slice())
        .iter()
        .filter(|connection| {
            connection.name == "C"
                && connection.properties.len() >= 4
                && text_of(&connection.properties[0]) == Some("OP")
                && text_of(&connection.properties[3])
                    .is_some_and(|property| FBX_TRANSFORM_PROPERTIES.contains(&property))
        })
        .filter_map(|connection| as_integer(&connection.properties[1]))
        .collect();
    scene
        .children(stack)
        .into_iter()
        .filter(|layer| layer.name == "AnimationLayer")
        .any(|layer| {
            scene.children(layer).into_iter().any(|curve_node| {
                curve_node.name == "AnimationCurveNode"
                    && curve_node
                        .properties
                        .first()
                        .and_then(as_integer)
                        .is_some_and(|id| transform_curve_nodes.contains(&id))
                    && scene.children(curve_node).into_iter().any(|curve| {
                        curve.name == "AnimationCurve"
                            && match curve
                                .child("KeyTime")
                                .and_then(|child| child.properties.first())
                            {
                                Some(FbxProperty::LongArray(listed)) => !listed.is_empty(),
                                Some(FbxProperty::IntArray(listed)) => !listed.is_empty(),
                                _ => false,
                            }
                    })
            })
        })
}

fn imported_models<'document>(scene: &Scene<'document>) -> Vec<&'document FbxNode> {
    let mut seen = HashSet::new();
    let mut models = Vec::new();
    let mut pending: Vec<&FbxNode> = scene
        .root_children()
        .into_iter()
        .filter(|node| node.name == "Model")
        .rev()
        .collect();
    while let Some(model) = pending.pop() {
        if !seen.insert(std::ptr::from_ref(model)) {
            continue;
        }
        models.push(model);
        pending.extend(
            scene
                .children(model)
                .into_iter()
                .filter(|node| node.name == "Model")
                .rev(),
        );
    }
    models
}

// Only Lcl Scaling can mirror a node: rotations keep the handedness.
fn fbx_mirrors(model: &FbxNode) -> Result<bool> {
    Ok(vector3_property(model, "Lcl Scaling")?
        .is_some_and(|scale| scale[0] * scale[1] * scale[2] < 0.0))
}
