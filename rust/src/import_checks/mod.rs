//! What Resonite's model import does to a glTF, glb or FBX file (catalog/import_findings.json).

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

use crate::error::{invalid_argument, invalid_data, Result};
use crate::json::Json;
use crate::meshes::{BlendShape, Mesh};
use crate::values::Float3;

mod blend;
mod fbx;
mod gltf;

pub use blend::{
    check_blend, engine_search_locations, export_script, export_to_glb, find_blender,
    BlendCheckOptions, BlendImportReport, BLEND_EXPORT_FAILED, BLEND_FINDING_IDS,
    BLEND_WITHOUT_BLENDER, ENGINE_SEARCH_LOCATIONS,
};
pub use fbx::{
    check_fbx, check_fbx_file, FBX_ANIMATION_TIME_SCALED, FBX_BLENDSHAPE_RENAMED,
    FBX_CHECK_FINDING_IDS, FBX_FINDING_IDS, FBX_IN_BETWEEN_SHAPES_SPLIT,
    FBX_METALLIC_TEXTURE_IGNORED, FBX_OPACITY_IGNORED, FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
    FBX_TEXTURE_IGNORED, FBX_UNNAMED_BLENDSHAPE,
};
pub use gltf::{check, check_file};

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

pub const BLOCKING: [&str; 5] = [
    NO_SCENE,
    NEGATIVE_TEXCOORD,
    TEXCOORD_NOT_UINT,
    SKIN_WITHOUT_INVERSE_BIND_MATRICES,
    ACCESSOR_WITHOUT_BUFFER_VIEW,
];

// MeshX.IsValidBlendshapeValue keeps a blendshape when some delta component reaches this.
const BLENDSHAPE_KEEP_THRESHOLD: f32 = 0.001;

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

// The count and named items of each finding, reported in the order of the ids.
struct Tally {
    ids: &'static [&'static str],
    counts: BTreeMap<&'static str, usize>,
    names: BTreeMap<&'static str, Vec<String>>,
}

impl Tally {
    fn new(ids: &'static [&'static str]) -> Self {
        Tally {
            ids,
            counts: ids.iter().map(|id| (*id, 0)).collect(),
            names: ids.iter().map(|id| (*id, Vec::new())).collect(),
        }
    }

    fn add(&mut self, id: &str, count: usize) {
        *self.counts.get_mut(id).unwrap() += count;
    }

    fn list(&mut self, id: &str, item: String) {
        self.names.get_mut(id).unwrap().push(item);
    }

    fn name(&mut self, id: &str, item: String) {
        self.add(id, 1);
        self.list(id, item);
    }

    fn report(mut self, fixed: &[String]) -> ImportCheckReport {
        ImportCheckReport {
            findings: self
                .ids
                .iter()
                .filter(|id| self.counts[*id] > 0 && !fixed.iter().any(|fixed| fixed == **id))
                .map(|id| ImportFinding {
                    id: (*id).to_owned(),
                    count: self.counts[*id],
                    names: self.names.remove(*id).unwrap_or_default(),
                })
                .collect(),
        }
    }
}

fn unknown_findings<'a>(fixed: &'a [String], known: &[&str]) -> Vec<&'a str> {
    fixed
        .iter()
        .map(String::as_str)
        .filter(|id| !known.contains(id))
        .collect()
}

fn refuse_unknown_findings(unknown: &[&str]) -> Result<()> {
    if !unknown.is_empty() {
        return Err(invalid_argument(format!(
            "Unknown finding ids: {}.",
            unknown.join(", ")
        )));
    }
    Ok(())
}

fn validate_materials_and_strips(options: &ImportCheckOptions) -> Result<()> {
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
    if !options.accept_strips_below.is_finite() || options.accept_strips_below < 0.0 {
        return Err(invalid_argument(
            "accept_strips_below is a distance in mesh units, zero or more.",
        ));
    }
    Ok(())
}

// Whether the import strips the shape and the caller has not agreed to lose it.
fn strips_unaccepted(
    options: &ImportCheckOptions,
    largest: f32,
    name: &str,
    qualified_name: &str,
) -> bool {
    largest < BLENDSHAPE_KEEP_THRESHOLD
        && largest >= options.accept_strips_below
        && !options
            .accepted_strips
            .iter()
            .any(|accepted| accepted == name || accepted == qualified_name)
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

pub fn all_finding_ids() -> Vec<&'static str> {
    BLEND_FINDING_IDS
        .iter()
        .chain(FINDING_IDS.iter())
        .chain(FBX_FINDING_IDS.iter())
        .copied()
        .collect()
}
