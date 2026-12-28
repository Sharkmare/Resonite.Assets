use std::collections::{BTreeSet, HashMap, HashSet};
use std::path::Path;

use super::*;
use crate::error::{invalid_data, Result};
use crate::gltf::file::{index_at, integer_of};
use crate::gltf::{to_mesh, GltfFile, GltfMeshOptions};
use crate::json::Json;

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
const PBR_SLOTS: [&str; 2] = ["baseColor", "metallicRoughness"];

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

pub fn check_file(
    path: impl AsRef<Path>,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    check(&GltfFile::read_file(path)?, options)
}

pub fn check(file: &GltfFile, options: &ImportCheckOptions) -> Result<ImportCheckReport> {
    validate(options)?;

    let mut tally = Tally::new(&FINDING_IDS);
    tally.add(NO_SCENE, usize::from(default_scene(file).is_none()));
    let imported = imported_nodes(file)?;
    check_texcoords(file, &imported, &mut tally)?;
    let unbound_skins = file
        .items("skins")
        .iter()
        .filter(|skin| skin.get("inverseBindMatrices").is_none())
        .count();
    tally.add(SKIN_WITHOUT_INVERSE_BIND_MATRICES, unbound_skins);
    check_accessor_data(file, &mut tally)?;
    let meshes = drawn_meshes(file, &imported)?;
    let mut neutral = NeutralBones::new(file, &imported)?;
    for &mesh_index in &meshes {
        check_mesh(file, mesh_index, &mut neutral, options, &mut tally)?;
    }
    let materials = drawn_materials(file, &meshes)?;
    for &material_index in &materials {
        let material = file.item("materials", material_index)?;
        check_material(file, material_index, &mut tally)?;
        for slot in TEXTURE_SLOTS {
            if let Some(info) = texture_of(material, slot) {
                if !has_image(file, info)? {
                    let label = format!("{}/{slot}", label(material, material_index));
                    tally.name(TEXTURE_WITHOUT_IMAGE, label);
                }
            }
        }
    }
    for &node_index in &imported {
        let node = file.item("nodes", node_index)?;
        if mirrors(node, &format!("nodes[{node_index}]"))? {
            tally.name(NEGATIVE_SCALE_NODE, label(node, node_index));
        }
    }
    check_expected_materials(file, &materials, options, &mut tally)?;
    Ok(tally.report(&options.fixed_findings))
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

fn check_accessor_data(file: &GltfFile, tally: &mut Tally) -> Result<()> {
    let mut empty = BTreeSet::new();
    let mut seen = HashSet::new();
    for (accessor, reading) in accessor_uses(file)? {
        let found = file.item("accessors", accessor)?;
        if found.get("bufferView").is_some() || found.get("sparse").is_some() {
            continue;
        }
        empty.insert(accessor);
        if seen.insert(reading.clone()) {
            tally.list(ACCESSOR_WITHOUT_BUFFER_VIEW, reading);
        }
    }
    tally.add(ACCESSOR_WITHOUT_BUFFER_VIEW, empty.len());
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
fn check_texcoords(file: &GltfFile, imported: &BTreeSet<usize>, tally: &mut Tally) -> Result<()> {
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
            tally.name(finding, label);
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
    refuse_unknown_findings(&unknown_findings(&options.fixed_findings, &FINDING_IDS))?;
    validate_materials_and_strips(options)
}

fn check_expected_materials(
    file: &GltfFile,
    materials: &BTreeSet<usize>,
    options: &ImportCheckOptions,
    tally: &mut Tally,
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
            tally.name(EXPECTED_MATERIAL_MISSING, expected.clone());
            continue;
        };
        for slot in TEXTURE_SLOTS {
            if slots.iter().any(|wanted| wanted == slot) && texture_of(material, slot).is_none() {
                tally.name(EXPECTED_TEXTURE_MISSING, format!("{expected}/{slot}"));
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
fn check_material(file: &GltfFile, index: usize, tally: &mut Tally) -> Result<()> {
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
            tally.add(id, 1);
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
    tally: &mut Tally,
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
            tally.add(VERTEX_COLOURS_LINEARISED_TWICE, vertices);
        }
        let weighted =
            neutral_bone_weighted_vertices(file, neutral.joints_of(mesh_index)?, attributes)?;
        tally.add(NEUTRAL_BONE_VERTICES, weighted);
    }
    if let Some(Json::Array(weights)) = mesh_element.get("weights") {
        for (at, weight) in weights.iter().enumerate() {
            let value = narrowable(weight, &format!("meshes[{mesh_index}].weights[{at}]"))?;
            tally.add(
                MORPH_TARGET_WEIGHTS_IGNORED,
                usize::from(value.is_some_and(|value| value != 0.0)),
            );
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
    let trimmed = conversion
        .losses
        .iter()
        .find(|loss| loss.name == to_mesh::BONE_INFLUENCES_OVER_4)
        .map_or(0, |loss| loss.count);
    tally.add(BONE_INFLUENCES_OVER_4, trimmed);
    let mesh = &conversion.mesh;
    let mesh_label = label(mesh_element, mesh_index);
    for shape in &mesh.blend_shapes {
        let largest = largest_delta(mesh, shape);
        let in_mesh = format!("{mesh_label}/{}", shape.name);
        if strips_unaccepted(options, largest, &shape.name, &in_mesh) {
            tally.name(EMPTY_BLENDSHAPE_STRIPPED, in_mesh);
        }
    }
    let unnamed = mesh
        .blend_shapes
        .iter()
        .filter(|shape| shape.name.is_empty())
        .count();
    tally.add(UNNAMED_BLENDSHAPE, unnamed);
    // The conversion renames a duplicate as the import does, so a renamed shape was a duplicate.
    let file_names = to_mesh::target_names(mesh_element);
    let renamed = mesh
        .blend_shapes
        .iter()
        .enumerate()
        .filter(|(index, shape)| shape.name != file_names.get(*index).map_or("", String::as_str))
        .count();
    tally.add(DUPLICATE_BLENDSHAPE_NAME, renamed);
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
