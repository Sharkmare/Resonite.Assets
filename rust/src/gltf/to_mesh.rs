//! One glTF mesh as the MeshX Resonite's model import makes of it.
use super::file::name_of;
use crate::engine_import::unique_name;
use std::collections::HashMap;
use std::path::Path;
use std::rc::Rc;

use crate::conversion::{ConversionLoss, LossLedger};
use crate::engine_import::{engine_binding, mirrored_column_major, SLOT_COUNT};
use crate::error::{invalid_argument, invalid_data, Result};
use crate::gltf::file::{integer_of, optional_index, optional_integer, required_index, GltfFile};
use crate::json::Json;
use crate::meshes::{
    BlendShape, BlendShapeFrame, BlendShapeStorage, Bone, ColorProfile, Mesh, Submesh,
    SubmeshTopology, UvChannel,
};
use crate::values::{Color, Float3, Float4, Float4x4};

pub const BONE_INFLUENCES_OVER_4: &str = "bone-influences-over-4";
pub const COLOUR_SETS_BEYOND_FIRST: &str = "colour-sets-beyond-first";
pub const CUSTOM_ATTRIBUTES: &str = "custom-attributes";
pub const LINE_PRIMITIVES: &str = "line-primitives";
pub const MORPH_TARGET_ATTRIBUTES: &str = "morph-target-attributes";
pub const TANGENT_HANDEDNESS: &str = "tangent-handedness";
pub const UNSKINNED_JOINTS: &str = "unskinned-joints";
pub const UV_FLIP_ROUNDING: &str = "uv-flip-rounding";
pub const LOSS_NAMES: [&str; 8] = [
    BONE_INFLUENCES_OVER_4,
    COLOUR_SETS_BEYOND_FIRST,
    CUSTOM_ATTRIBUTES,
    LINE_PRIMITIVES,
    MORPH_TARGET_ATTRIBUTES,
    TANGENT_HANDEDNESS,
    UNSKINNED_JOINTS,
    UV_FLIP_ROUNDING,
];

const POINTS_MODE: i64 = 0;
const TRIANGLES_MODE: i64 = 4;
const STRIP_MODE: i64 = 5;
const FAN_MODE: i64 = 6;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum BoneInfluenceTrim {
    // The four largest influences, scaled to sum to one as the engine's BoneBinding.Normalize does.
    #[default]
    Renormalize,
    // The four largest influences with their weights unchanged.
    KeepWeights,
}

#[derive(Clone, Debug, Default)]
pub struct GltfMeshOptions {
    pub mesh_index: Option<usize>,
    pub mesh_name: Option<String>,
    pub allowed_losses: Vec<String>,
    pub influence_trim: BoneInfluenceTrim,
    /// Linear keeps glTF's colours as the author meant, sRGB gives the import's twice-linearised ones.
    pub vertex_colour_profile: ColorProfile,
    /// Leaves out the vertices no point, line or triangle uses and reads only the rest.
    pub leave_out_unused_vertices: bool,
}

#[derive(Clone, Debug)]
pub struct GltfMeshConversion {
    pub mesh: Mesh,
    pub losses: Vec<ConversionLoss>,
    pub warnings: Vec<String>,
    pub unused_vertices_left_out: usize,
}

const SCAN_STRIDE: usize = 1 << 16;

// What one JOINTS_n and WEIGHTS_n pair holds over all its vertices, to refuse damage in unused ones.
#[derive(Clone, Copy)]
pub(crate) struct SkinSetValues {
    highest_joint: Option<usize>,
    first_not_finite: Option<(usize, f32)>,
    huge_weight: bool,
}

pub fn convert_file(
    path: impl AsRef<Path>,
    options: &GltfMeshOptions,
) -> Result<GltfMeshConversion> {
    convert(&GltfFile::read_file(path)?, options)
}

pub fn convert(file: &GltfFile, options: &GltfMeshOptions) -> Result<GltfMeshConversion> {
    if !matches!(
        options.vertex_colour_profile,
        ColorProfile::Linear | ColorProfile::SRgb
    ) {
        return Err(invalid_argument(format!(
            "Vertex colours are stored as Linear or sRGB, not {}.",
            options.vertex_colour_profile.name()
        )));
    }
    let mut ledger = LossLedger::new(&LOSS_NAMES, &options.allowed_losses)?;
    let mesh_index = select_mesh(file, options)?;
    let mesh_element = file.item("meshes", mesh_index)?;
    let placement = file.placement(mesh_index)?;
    let (skin, skins_disagree) = (placement.first_skin()?, placement.skins_disagree);

    let Some(Json::Array(primitives)) = mesh_element.get("primitives") else {
        return Err(invalid_data(format!(
            "Mesh {mesh_index} has no primitives."
        )));
    };
    let mut builder = MeshBuilder::new(file, primitives, skin, options);
    for primitive in primitives {
        builder.add_primitive(primitive, &mut ledger)?;
    }
    let left_out = builder.left_out;
    let mut mesh = builder.build(&target_names(mesh_element), &mut ledger)?;
    if mesh.colors.is_some() {
        mesh.color_profile = options.vertex_colour_profile;
    }
    mesh.validate()?;

    let losses = ledger.require_allowed()?;
    Ok(GltfMeshConversion {
        mesh,
        losses,
        warnings: scene_warnings(file, mesh_index, mesh_element, skins_disagree)?,
        unused_vertices_left_out: left_out,
    })
}

fn select_mesh(file: &GltfFile, options: &GltfMeshOptions) -> Result<usize> {
    let count = file.count("meshes");
    if let Some(index) = options.mesh_index {
        return if index < count {
            Ok(index)
        } else {
            Err(invalid_argument(format!(
                "Mesh {index} does not exist; the file has {count}."
            )))
        };
    }
    let meshes = file.items("meshes");
    if let Some(name) = &options.mesh_name {
        let matches: Vec<usize> = (0..count)
            .filter(|&candidate| name_of(&meshes[candidate]) == name)
            .collect();
        return match matches.as_slice() {
            [only] => Ok(*only),
            _ => Err(invalid_argument(format!(
                "{} meshes are named '{name}'.",
                matches.len()
            ))),
        };
    }
    match count {
        1 => Ok(0),
        0 => Err(invalid_data("The file has no meshes.")),
        _ => Err(invalid_argument(format!(
            "The file has {count} meshes ({}); choose one by index or name.",
            (0..count)
                .map(|candidate| format!("{candidate}: '{}'", name_of(&meshes[candidate])))
                .collect::<Vec<_>>()
                .join(", ")
        ))),
    }
}

// The nodes that place one mesh: their first skin, whether skins differ and how many only hold it.
#[derive(Clone, Copy, Default)]
pub(crate) struct MeshPlacement {
    first_node_skin: Option<i64>,
    skin: Option<i64>,
    // Refused only when this mesh is converted, not when another one is.
    negative_skin: Option<i64>,
    skins_disagree: bool,
    bare_holders: usize,
}

impl MeshPlacement {
    pub(crate) fn by_mesh(nodes: &[Json]) -> Result<HashMap<usize, MeshPlacement>> {
        let mut placements = HashMap::new();
        for node in nodes {
            let Some(mesh_index) = optional_index(node, "mesh")? else {
                continue;
            };
            let skin = optional_integer(node, "skin")?;
            let found = placements.entry(mesh_index).or_insert(MeshPlacement {
                first_node_skin: skin,
                ..Default::default()
            });
            found.skin = found.skin.or(skin);
            found.negative_skin = found.negative_skin.or(skin.filter(|&value| value < 0));
            found.skins_disagree |= skin != found.first_node_skin;
            found.bare_holders += usize::from(is_bare(node));
        }
        Ok(placements)
    }

    fn first_skin(&self) -> Result<Option<usize>> {
        match self.negative_skin {
            Some(value) => Err(invalid_data(format!("'skin' is {value}, not an index."))),
            None => Ok(self.skin.map(|value| value as usize)),
        }
    }
}

// A node that only places a mesh at the origin adds nothing a MeshX leaves out.
fn is_bare(node: &Json) -> bool {
    ["children", "matrix", "translation", "rotation", "scale"]
        .iter()
        .all(|key| node.get(key).is_none())
}

pub(crate) fn target_names(mesh: &Json) -> Vec<String> {
    match mesh
        .get("extras")
        .and_then(|extras| extras.get("targetNames"))
    {
        Some(Json::Array(names)) => names
            .iter()
            .map(|name| name.as_str().unwrap_or("").to_owned())
            .collect(),
        _ => Vec::new(),
    }
}

fn array_length(value: Option<&Json>) -> Option<usize> {
    match value {
        Some(Json::Array(items)) => Some(items.len()),
        _ => None,
    }
}

fn scene_warnings(
    file: &GltfFile,
    mesh_index: usize,
    mesh: &Json,
    skins_disagree: bool,
) -> Result<Vec<String>> {
    let mut dropped = Vec::new();
    let mut count = |amount: usize, singular: &str, plural: &str| {
        if amount > 0 {
            dropped.push(format!(
                "{amount} {}",
                if amount == 1 { singular } else { plural }
            ));
        }
    };
    count(file.count("materials"), "material", "materials");
    count(file.count("textures"), "texture", "textures");
    count(file.count("animations"), "animation", "animations");
    count(
        file.count("meshes").saturating_sub(1),
        "other mesh",
        "other meshes",
    );
    count(file.count("cameras"), "camera", "cameras");
    count(
        file.count("nodes") - file.placement(mesh_index)?.bare_holders,
        "node with its transform",
        "nodes with their transforms",
    );
    let lights = file
        .root()
        .get("extensions")
        .and_then(|extensions| extensions.get("KHR_lights_punctual"))
        .and_then(|punctual| punctual.get("lights"));
    if let Some(lights) = array_length(lights) {
        count(lights, "light", "lights");
    }
    if let Some(weights) = array_length(mesh.get("weights")) {
        count(
            weights,
            "default blendshape weight",
            "default blendshape weights",
        );
    }
    let mut warnings = Vec::new();
    if !dropped.is_empty() {
        warnings.push(format!(
            "Mesh {mesh_index} is converted alone; the file's {} are not part of a MeshX. A working Resonite item is a saved object (BRSON) or a ResonitePackage, which carry them.",
            dropped.join(", ")
        ));
    }
    if skins_disagree {
        warnings.push(format!(
            "Mesh {mesh_index} is used by nodes with different skins; the first skin is used."
        ));
    }
    Ok(warnings)
}

// The importer stores V as 1 - V, which loses precision for values below 0.5.
pub(crate) fn flip_reverses(original: f32, flipped: f32) -> bool {
    (1.0 - flipped).to_bits() == original.to_bits()
}

fn attribute_pairs(attributes: &Json) -> Result<String> {
    let Json::Object(entries) = attributes else {
        return Err(invalid_data("A primitive's attributes are not an object."));
    };
    let mut pairs = entries
        .iter()
        .map(|(name, accessor)| integer_of(accessor, name).map(|index| format!("{name}={index}")))
        .collect::<Result<Vec<_>>>()?;
    pairs.sort();
    Ok(pairs.join(","))
}

// Primitives that name the same accessor for every attribute and morph target share their vertices.
fn vertex_key(primitive: &Json, attributes: &Json) -> Result<String> {
    let targets = match primitive.get("targets") {
        Some(Json::Array(targets)) => targets
            .iter()
            .map(attribute_pairs)
            .collect::<Result<Vec<_>>>()?
            .join("|"),
        _ => String::new(),
    };
    Ok(format!("{};{targets}", attribute_pairs(attributes)?))
}

// ASCII digits only, so every language reads the same names: no sign, spaces or other scripts' digits.
fn suffix_below(name: &str, prefix: &str, limit: usize) -> bool {
    name.strip_prefix(prefix)
        .filter(|suffix| !suffix.is_empty() && suffix.bytes().all(|byte| byte.is_ascii_digit()))
        .and_then(|suffix| suffix.parse::<i32>().ok())
        .is_some_and(|number| (number as usize) < limit)
}

fn is_known_attribute(name: &str, texcoord_count: usize, skin_set_count: usize) -> bool {
    matches!(name, "POSITION" | "NORMAL" | "TANGENT" | "COLOR_0")
        || suffix_below(name, "TEXCOORD_", texcoord_count)
        || suffix_below(name, "JOINTS_", skin_set_count)
        || suffix_below(name, "WEIGHTS_", skin_set_count)
        || name.starts_with("COLOR_")
}

fn mirror(values: &[f32], vertex: usize) -> Float3 {
    Float3::new(
        -values[vertex * 3],
        values[vertex * 3 + 1],
        values[vertex * 3 + 2],
    )
}

fn cross(a: Float3, b: Float3) -> Float3 {
    Float3::new(
        a.y * b.z - a.z * b.y,
        a.z * b.x - a.x * b.z,
        a.x * b.y - a.y * b.x,
    )
}

// Assimp stores the bitangent as cross(N, T) * w, and the engine recovers w from the mirrored three.
fn engine_tangent(normal: &[f32], tangent: &[f32], vertex: usize) -> Float4 {
    let n = Float3::new(
        normal[vertex * 3],
        normal[vertex * 3 + 1],
        normal[vertex * 3 + 2],
    );
    let t = Float3::new(
        tangent[vertex * 4],
        tangent[vertex * 4 + 1],
        tangent[vertex * 4 + 2],
    );
    let handedness = tangent[vertex * 4 + 3];
    let cross_nt = cross(n, t);
    let bitangent = Float3::new(
        cross_nt.x * handedness,
        cross_nt.y * handedness,
        cross_nt.z * handedness,
    );
    let mirrored_tangent = Float3::new(-t.x, t.y, t.z);
    let engine_cross = cross(Float3::new(-n.x, n.y, n.z), mirrored_tangent);
    let dot =
        engine_cross.x * -bitangent.x + engine_cross.y * bitangent.y + engine_cross.z * bitangent.z;
    Float4::new(
        mirrored_tangent.x,
        mirrored_tangent.y,
        mirrored_tangent.z,
        if dot <= 0.0 { 1.0 } else { -1.0 },
    )
}

fn triangles(indices: &[u32], mode: i64) -> Result<Vec<[u32; 3]>> {
    Ok(match mode {
        TRIANGLES_MODE => {
            if !indices.len().is_multiple_of(3) {
                return Err(invalid_data(format!(
                    "A triangle primitive has {} indices.",
                    indices.len()
                )));
            }
            indices.as_chunks::<3>().0.to_vec()
        }
        STRIP_MODE => (0..indices.len().saturating_sub(2))
            .map(|start| {
                if start % 2 == 0 {
                    [indices[start], indices[start + 1], indices[start + 2]]
                } else {
                    [indices[start], indices[start + 2], indices[start + 1]]
                }
            })
            .collect(),
        _ => (1..indices.len().saturating_sub(1))
            .map(|start| [indices[start], indices[start + 1], indices[0]])
            .collect(),
    })
}

// One skinned vertex set and the number it starts at when nothing is left out.
struct SkinnedVertices {
    start: usize,
    count: usize,
    accessors: Vec<(usize, usize)>,
}

#[derive(Default)]
struct TargetData {
    positions: Vec<Float3>,
    normals: Vec<Option<Float3>>,
    tangents: Vec<Option<Float3>>,
    has_normals: bool,
    has_tangents: bool,
}

struct MeshBuilder<'file> {
    file: &'file GltfFile,
    skin: Option<usize>,
    influence_trim: BoneInfluenceTrim,
    positions: Vec<Float3>,
    normals: Vec<Option<Float3>>,
    tangents: Vec<Option<Float4>>,
    colors: Vec<Option<Color>>,
    uv_channels: Vec<Vec<Option<[f32; 2]>>>,
    influences: Vec<Vec<(usize, f32)>>,
    submeshes: Vec<Submesh>,
    targets: Vec<TargetData>,
    shared_vertex_base: HashMap<String, usize>,
    any_joints: bool,
    primitives: &'file [Json],
    primitives_by_key: Option<HashMap<String, Vec<&'file Json>>>,
    leave_out: bool,
    // Set from what the attributes declare, as a vertex set may have no vertex left to show it.
    any_normals: bool,
    any_tangents: bool,
    any_colors: bool,
    // The vertices of the set being read that are used, or None for all of them.
    picked: Option<Rc<[usize]>>,
    picked_by_key: HashMap<String, Option<Rc<[usize]>>>,
    index_reads: HashMap<usize, Rc<[u32]>>,
    skinned: Vec<SkinnedVertices>,
    full_vertex_count: usize,
    left_out: usize,
}

impl<'file> MeshBuilder<'file> {
    fn new(
        file: &'file GltfFile,
        primitives: &'file [Json],
        skin: Option<usize>,
        options: &GltfMeshOptions,
    ) -> Self {
        Self {
            file,
            skin,
            influence_trim: options.influence_trim,
            primitives,
            primitives_by_key: None,
            leave_out: options.leave_out_unused_vertices,
            any_normals: false,
            any_tangents: false,
            any_colors: false,
            picked: None,
            picked_by_key: HashMap::new(),
            index_reads: HashMap::new(),
            skinned: Vec::new(),
            full_vertex_count: 0,
            left_out: 0,
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uv_channels: Vec::new(),
            influences: Vec::new(),
            submeshes: Vec::new(),
            targets: Vec::new(),
            shared_vertex_base: HashMap::new(),
            any_joints: false,
        }
    }

    // A shorter or wider accessor is refused rather than read past.
    fn read(
        &self,
        attributes: &Json,
        name: &str,
        vertex_count: usize,
        components: &[usize],
    ) -> Result<Option<Vec<f32>>> {
        let Some(accessor) = optional_index(attributes, name)? else {
            return Ok(None);
        };
        self.require_shape(accessor, name, vertex_count, components)?;
        self.file
            .read_floats_at(accessor, self.picked.as_deref())
            .map(Some)
    }

    fn indices(&mut self, accessor: usize) -> Result<Rc<[u32]>> {
        if let Some(indices) = self.index_reads.get(&accessor) {
            return Ok(Rc::clone(indices));
        }
        let indices: Rc<[u32]> = self.file.read_unsigned(accessor)?.into();
        if self.leave_out {
            self.index_reads.insert(accessor, Rc::clone(&indices));
        }
        Ok(indices)
    }

    // Every primitive sharing the vertices counts, lines too, though MeshX leaves lines out.
    fn used_by(&mut self, key: &str, vertex_count: usize) -> Result<Option<Rc<[usize]>>> {
        let mut used = Vec::new();
        if self.primitives_by_key.is_none() {
            let mut grouped: HashMap<String, Vec<&'file Json>> = HashMap::new();
            for primitive in self.primitives {
                if let Some(attributes) = primitive.get("attributes") {
                    let shared = vertex_key(primitive, attributes)?;
                    grouped.entry(shared).or_default().push(primitive);
                }
            }
            self.primitives_by_key = Some(grouped);
        }
        // Each key is asked for once, as its vertex set is read once.
        let primitives = self
            .primitives_by_key
            .as_mut()
            .and_then(|grouped| grouped.remove(key))
            .unwrap_or_default();
        for primitive in primitives {
            let Some(accessor) = optional_index(primitive, "indices")? else {
                return Ok(None);
            };
            let mode = optional_integer(primitive, "mode")?.unwrap_or(TRIANGLES_MODE);
            match self.indices(accessor) {
                Ok(indices) => used.extend(
                    indices
                        .iter()
                        .map(|&index| index as usize)
                        .filter(|&index| index < vertex_count),
                ),
                // A line primitive's indices were never read before, so damage in them refuses nothing.
                Err(_) if !matches!(mode, POINTS_MODE | TRIANGLES_MODE | STRIP_MODE | FAN_MODE) => {
                }
                Err(error) => return Err(error),
            }
        }
        used.sort_unstable();
        used.dedup();
        Ok((used.len() != vertex_count).then(|| used.into()))
    }

    // Every vertex of one skin set, read in pieces small enough to hold one at a time.
    fn values_of(&self, set: (usize, usize), count: usize) -> Result<SkinSetValues> {
        if let Some(values) = self.file.skin_sets.lock().unwrap().get(&set) {
            return Ok(*values);
        }
        let mut values = SkinSetValues {
            highest_joint: None,
            first_not_finite: None,
            huge_weight: false,
        };
        for elements in stretches(count) {
            let joints = self.file.read_unsigned_at(set.0, Some(&elements))?;
            let weights = self.file.read_floats_at(set.1, Some(&elements))?;
            for (slot, &weight) in weights.iter().enumerate() {
                if !weight.is_finite() {
                    let vertex = elements[slot / SLOT_COUNT];
                    values.first_not_finite.get_or_insert((vertex, weight));
                } else if weight > 0.0 {
                    values.highest_joint = values.highest_joint.max(Some(joints[slot] as usize));
                    values.huge_weight |= weight > f32::MAX / 16.0;
                }
            }
        }
        self.file.skin_sets.lock().unwrap().insert(set, values);
        Ok(values)
    }

    // Refuses in vertex order what a vertex left out would have been refused for.
    fn require_bindable(&self, joint_count: usize) -> Result<()> {
        let renormalize = self.influence_trim == BoneInfluenceTrim::Renormalize;
        for SkinnedVertices {
            start,
            count,
            accessors: sets,
        } in &self.skinned
        {
            let mut suspect = false;
            for &set in sets {
                let values = self.values_of(set, *count)?;
                suspect |= values
                    .highest_joint
                    .is_some_and(|joint| joint >= joint_count)
                    || (renormalize && values.huge_weight);
            }
            if !suspect {
                continue;
            }
            for elements in stretches(*count) {
                let read = sets
                    .iter()
                    .map(|&(joints, weights)| {
                        Ok((
                            self.file.read_unsigned_at(joints, Some(&elements))?,
                            self.file.read_floats_at(weights, Some(&elements))?,
                        ))
                    })
                    .collect::<Result<Vec<_>>>()?;
                for (row, &element) in elements.iter().enumerate() {
                    let found = influences(&read, row);
                    require_joints(&found, start + element, joint_count)?;
                    if renormalize && found.len() > SLOT_COUNT {
                        engine_binding(&found, true, start + element)?;
                    }
                }
            }
        }
        Ok(())
    }

    fn require_shape(
        &self,
        accessor: usize,
        name: &str,
        vertex_count: usize,
        components: &[usize],
    ) -> Result<()> {
        let count = self.file.accessor_count(accessor)?;
        if count != vertex_count {
            return Err(invalid_data(format!(
                "{name} has {count} elements; POSITION has {vertex_count}."
            )));
        }
        let found = self.file.accessor_components(accessor)?;
        if !components.contains(&found) {
            let expected: Vec<String> = components.iter().map(usize::to_string).collect();
            return Err(invalid_data(format!(
                "{name} has {found} components; expected {}.",
                expected.join(" or ")
            )));
        }
        Ok(())
    }

    fn add_primitive(&mut self, primitive: &Json, ledger: &mut LossLedger) -> Result<()> {
        let mode = optional_integer(primitive, "mode")?.unwrap_or(TRIANGLES_MODE);
        if !matches!(mode, POINTS_MODE | TRIANGLES_MODE | STRIP_MODE | FAN_MODE) {
            return ledger.add(LINE_PRIMITIVES, 1);
        }
        let attributes = primitive
            .get("attributes")
            .ok_or_else(|| invalid_data("A primitive has no attributes."))?;
        let key = vertex_key(primitive, attributes)?;
        let vertex_base = match self.shared_vertex_base.get(&key) {
            Some(&base) => base,
            None => {
                let base = self.positions.len();
                self.shared_vertex_base.insert(key.clone(), base);
                self.picked = if self.leave_out {
                    let position = required_index(attributes, "POSITION")?;
                    self.used_by(&key, self.file.accessor_count(position)?)?
                } else {
                    None
                };
                self.picked_by_key.insert(key.clone(), self.picked.clone());
                self.add_vertices(attributes, ledger)?;
                self.add_targets(primitive, base, ledger)?;
                base
            }
        };
        let vertex_count = self
            .file
            .accessor_count(required_index(attributes, "POSITION")?)?;
        let mut indices: Rc<[u32]> = match optional_index(primitive, "indices")? {
            Some(accessor) => self.indices(accessor)?,
            None => (0..vertex_count as u32).collect(),
        };
        if indices.iter().any(|&index| index as usize >= vertex_count) {
            return Err(invalid_data(format!(
                "A primitive index is outside its {vertex_count} vertices."
            )));
        }
        if let Some(picked) = &self.picked_by_key[&key] {
            indices = indices
                .iter()
                .map(|&index| picked.partition_point(|&used| used < index as usize) as u32)
                .collect();
        }
        let shifted = |index: u32| (vertex_base + index as usize) as i32;
        self.submeshes.push(if mode == POINTS_MODE {
            Submesh {
                topology: SubmeshTopology::Points,
                indices: indices.iter().map(|&index| shifted(index)).collect(),
            }
        } else {
            // Assimp's FlipWindingOrder reverses every face, so (a, b, c) becomes (c, b, a).
            Submesh {
                topology: SubmeshTopology::Triangles,
                indices: triangles(&indices, mode)?
                    .into_iter()
                    .flat_map(|[a, b, c]| [shifted(c), shifted(b), shifted(a)])
                    .collect(),
            }
        });
        Ok(())
    }

    fn add_vertices(&mut self, attributes: &Json, ledger: &mut LossLedger) -> Result<()> {
        let count = self
            .file
            .accessor_count(required_index(attributes, "POSITION")?)?;
        let position = self
            .read(attributes, "POSITION", count, &[3])?
            .expect("POSITION was found above");
        let normal = self.read(attributes, "NORMAL", count, &[3])?;
        let tangent = match normal {
            Some(_) => self.read(attributes, "TANGENT", count, &[4])?,
            None => None,
        };
        let color = self.read(attributes, "COLOR_0", count, &[3, 4])?;
        let color_components = match optional_index(attributes, "COLOR_0")? {
            Some(accessor) => self.file.accessor_components(accessor)?,
            None => 0,
        };
        let mut texcoords = Vec::new();
        while let Some(values) = self.read(
            attributes,
            &format!("TEXCOORD_{}", texcoords.len()),
            count,
            &[2],
        )? {
            texcoords.push(values);
        }
        let mut skin_sets = Vec::new();
        let mut skin_accessors = Vec::new();
        while let (Some(joints), Some(weight_accessor)) = (
            optional_index(attributes, &format!("JOINTS_{}", skin_sets.len()))?,
            optional_index(attributes, &format!("WEIGHTS_{}", skin_sets.len()))?,
        ) {
            let set = skin_sets.len();
            self.require_shape(joints, &format!("JOINTS_{set}"), count, &[SLOT_COUNT])?;
            let weights = self
                .read(attributes, &format!("WEIGHTS_{set}"), count, &[SLOT_COUNT])?
                .expect("WEIGHTS was found above");
            let not_finite = if self.leave_out {
                self.values_of((joints, weight_accessor), count)?
                    .first_not_finite
            } else {
                weights
                    .iter()
                    .position(|weight| !weight.is_finite())
                    .map(|position| (position / SLOT_COUNT, weights[position]))
            };
            if let Some((vertex, weight)) = not_finite {
                return Err(invalid_data(format!(
                    "Vertex {vertex} has a weight of {weight}; weights must be finite."
                )));
            }
            skin_sets.push((
                self.file.read_unsigned_at(joints, self.picked.as_deref())?,
                weights,
            ));
            skin_accessors.push((joints, weight_accessor));
        }
        count_unsupported_attributes(attributes, texcoords.len(), skin_sets.len(), ledger)?;
        if !skin_sets.is_empty() && self.skin.is_none() {
            ledger.add(UNSKINNED_JOINTS, 1)?;
            skin_sets.clear();
            skin_accessors.clear();
        }
        self.any_joints |= !skin_sets.is_empty();
        self.any_normals |= normal.is_some() && count > 0;
        self.any_tangents |= tangent.is_some() && count > 0;
        self.any_colors |= color.is_some() && count > 0;
        let rows = self.picked.as_deref().map_or(count, <[usize]>::len);
        self.left_out += count - rows;
        if self.leave_out && !skin_accessors.is_empty() {
            self.skinned.push(SkinnedVertices {
                start: self.full_vertex_count,
                count,
                accessors: skin_accessors,
            });
        }
        self.full_vertex_count += count;
        while self.uv_channels.len() < texcoords.len() {
            self.uv_channels.push(vec![None; self.positions.len()]);
        }

        for vertex in 0..rows {
            self.positions.push(mirror(&position, vertex));
            self.normals
                .push(normal.as_deref().map(|values| mirror(values, vertex)));
            let engine = match (&normal, &tangent) {
                (Some(normal), Some(tangent)) => Some(engine_tangent(normal, tangent, vertex)),
                _ => None,
            };
            if let (Some(engine), Some(tangent)) = (engine, &tangent) {
                if engine.w != tangent[vertex * 4 + 3] {
                    ledger.add(TANGENT_HANDEDNESS, 1)?;
                }
            }
            self.tangents.push(engine);
            self.colors.push(color.as_deref().map(|values| {
                if color_components == 4 {
                    Color::new(
                        values[vertex * 4],
                        values[vertex * 4 + 1],
                        values[vertex * 4 + 2],
                        values[vertex * 4 + 3],
                    )
                } else {
                    Color::new(
                        values[vertex * 3],
                        values[vertex * 3 + 1],
                        values[vertex * 3 + 2],
                        1.0,
                    )
                }
            }));
            for (channel, uvs) in self.uv_channels.iter_mut().enumerate() {
                uvs.push(match texcoords.get(channel) {
                    Some(values) => {
                        let v = values[vertex * 2 + 1];
                        let flipped = 1.0 - v;
                        if !flip_reverses(v, flipped) {
                            ledger.add(UV_FLIP_ROUNDING, 1)?;
                        }
                        Some([values[vertex * 2], flipped])
                    }
                    None => None,
                });
            }
            self.influences.push(influences(&skin_sets, vertex));
        }
        Ok(())
    }

    fn add_targets(
        &mut self,
        primitive: &Json,
        vertex_base: usize,
        ledger: &mut LossLedger,
    ) -> Result<()> {
        let attributes = primitive
            .get("attributes")
            .expect("checked by add_primitive");
        let count = self
            .file
            .accessor_count(required_index(attributes, "POSITION")?)?;
        let primitive_targets: &[Json] = match primitive.get("targets") {
            Some(Json::Array(targets)) => targets,
            _ => &[],
        };
        while self.targets.len() < primitive_targets.len() {
            self.targets.push(TargetData {
                positions: vec![Float3::default(); vertex_base],
                normals: vec![None; vertex_base],
                tangents: vec![None; vertex_base],
                has_normals: false,
                has_tangents: false,
            });
        }
        for index in 0..self.targets.len() {
            let target_attributes = primitive_targets.get(index);
            let (position, normal, tangent) = match target_attributes {
                Some(target) => (
                    self.read(target, "POSITION", count, &[3])?,
                    self.read(target, "NORMAL", count, &[3])?,
                    self.read(target, "TANGENT", count, &[3])?,
                ),
                None => (None, None, None),
            };
            if let Some(Json::Object(entries)) = target_attributes {
                for (name, _) in entries {
                    if !matches!(name.as_str(), "POSITION" | "NORMAL" | "TANGENT") {
                        ledger.add(MORPH_TARGET_ATTRIBUTES, 1)?;
                    }
                }
            }
            let rows = self.picked.as_deref().map_or(count, <[usize]>::len);
            let target = &mut self.targets[index];
            target.has_normals |= normal.is_some() && count > 0;
            target.has_tangents |= tangent.is_some() && count > 0;
            for vertex in 0..rows {
                target.positions.push(
                    position
                        .as_deref()
                        .map_or_else(Float3::default, |values| mirror(values, vertex)),
                );
                target
                    .normals
                    .push(normal.as_deref().map(|values| mirror(values, vertex)));
                target
                    .tangents
                    .push(tangent.as_deref().map(|values| mirror(values, vertex)));
            }
        }
        Ok(())
    }

    fn build(mut self, target_names: &[String], ledger: &mut LossLedger) -> Result<Mesh> {
        let vertex_count = self.positions.len();
        let mut mesh = Mesh {
            positions: std::mem::take(&mut self.positions),
            ..Mesh::default()
        };
        if self.any_normals {
            mesh.normals = Some(
                self.normals
                    .iter()
                    .map(|normal| normal.unwrap_or_default())
                    .collect(),
            );
        }
        if self.any_tangents {
            mesh.tangents = Some(
                self.tangents
                    .iter()
                    .map(|tangent| tangent.unwrap_or_default())
                    .collect(),
            );
        }
        if self.any_colors {
            mesh.colors = Some(
                self.colors
                    .iter()
                    .map(|color| color.unwrap_or(Color::new(1.0, 1.0, 1.0, 1.0)))
                    .collect(),
            );
        }
        for channel in &mut self.uv_channels {
            channel.resize(vertex_count, None);
            mesh.uv_channels.push(UvChannel {
                dimension: 2,
                values: channel
                    .iter()
                    .flat_map(|uv| uv.unwrap_or([0.0, 0.0]))
                    .collect(),
            });
        }
        mesh.submeshes = std::mem::take(&mut self.submeshes)
            .into_iter()
            .map(Some)
            .collect();
        if let (Some(skin), true) = (self.skin, self.any_joints) {
            self.add_skin(&mut mesh, skin, ledger)?;
        }
        let mut taken = std::collections::HashSet::new();
        for (index, target) in self.targets.iter_mut().enumerate() {
            let name = unique_name(
                target_names.get(index).cloned().unwrap_or_default(),
                &mut taken,
            );
            mesh.blend_shapes
                .push(blend_shape(target, name, vertex_count));
        }
        Ok(mesh)
    }

    fn add_skin(&self, mesh: &mut Mesh, skin_index: usize, ledger: &mut LossLedger) -> Result<()> {
        let skin = self.file.item("skins", skin_index)?;
        let joints: Vec<usize> = match skin.get("joints") {
            Some(Json::Array(joints)) => joints
                .iter()
                .map(|joint| match joint {
                    Json::Number(text) => text
                        .parse::<usize>()
                        .map_err(|_| invalid_data(format!("Joint {text} is not a node index."))),
                    other => Err(invalid_data(format!("A joint is a {}.", other.kind_name()))),
                })
                .collect::<Result<_>>()?,
            _ => return Err(invalid_data(format!("Skin {skin_index} has no joints."))),
        };
        let inverse_bind_matrices = match optional_index(skin, "inverseBindMatrices")? {
            Some(accessor) => {
                let matrices = self.file.accessor_count(accessor)?;
                if self.file.accessor_components(accessor)? != 16 || matrices < joints.len() {
                    return Err(invalid_data(format!(
                        "The skin has {} joints and {matrices} inverse bind matrices.",
                        joints.len()
                    )));
                }
                Some(self.file.read_floats(accessor)?)
            }
            None => None,
        };
        for (joint, &node) in joints.iter().enumerate() {
            let bind_pose = match &inverse_bind_matrices {
                Some(matrices) => mirrored_column_major(matrices, joint),
                None => Float4x4::IDENTITY,
            };
            mesh.bones.push(Bone {
                name: self.bone_name(node)?,
                bind_pose,
            });
        }
        self.require_bindable(joints.len())?;
        let mut bindings = Vec::with_capacity(self.influences.len());
        for (vertex, vertex_influences) in self.influences.iter().enumerate() {
            require_joints(vertex_influences, vertex, joints.len())?;
            let trimmed = vertex_influences.len() > SLOT_COUNT;
            if trimmed {
                ledger.add(BONE_INFLUENCES_OVER_4, 1)?;
            }
            bindings.push(engine_binding(
                vertex_influences,
                trimmed && self.influence_trim == BoneInfluenceTrim::Renormalize,
                vertex,
            )?);
        }
        mesh.bone_bindings = Some(bindings);
        Ok(())
    }

    fn bone_name(&self, node: usize) -> Result<String> {
        let name = name_of(self.file.item("nodes", node)?);
        // Assimp names an unnamed node after its place in the file.
        Ok(if name.is_empty() {
            format!("nodes[{node}]")
        } else {
            name.to_owned()
        })
    }
}

fn stretches(count: usize) -> impl Iterator<Item = Vec<usize>> {
    (0..count)
        .step_by(SCAN_STRIDE)
        .map(move |start| (start..count.min(start + SCAN_STRIDE)).collect())
}

fn require_joints(influences: &[(usize, f32)], vertex: usize, joint_count: usize) -> Result<()> {
    let highest = influences.iter().map(|&(joint, _)| joint).max();
    match highest.filter(|&joint| joint >= joint_count) {
        Some(highest) => Err(invalid_data(format!(
            "Vertex {vertex} names joint {highest}; the skin has {joint_count}."
        ))),
        None => Ok(()),
    }
}

fn count_unsupported_attributes(
    attributes: &Json,
    texcoord_count: usize,
    skin_set_count: usize,
    ledger: &mut LossLedger,
) -> Result<()> {
    let Json::Object(entries) = attributes else {
        return Ok(());
    };
    for (name, _) in entries {
        if name.starts_with("COLOR_") && name != "COLOR_0" {
            ledger.add(COLOUR_SETS_BEYOND_FIRST, 1)?;
        } else if name.starts_with('_') || !is_known_attribute(name, texcoord_count, skin_set_count)
        {
            ledger.add(CUSTOM_ATTRIBUTES, 1)?;
        }
    }
    Ok(())
}

// Assimp adds every positive influence in joint order, and BoneBinding.AddBone keeps four.
fn influences(skin_sets: &[(Vec<u32>, Vec<f32>)], vertex: usize) -> Vec<(usize, f32)> {
    let mut found = Vec::new();
    for (joints, weights) in skin_sets {
        for slot in 0..SLOT_COUNT {
            let weight = weights[vertex * SLOT_COUNT + slot];
            if weight > 0.0 {
                let joint = joints[vertex * SLOT_COUNT + slot];
                found.push((joint as usize, weight));
            }
        }
    }
    found.sort_by_key(|&(joint, _)| joint);
    found
}

fn blend_shape(target: &mut TargetData, name: String, vertex_count: usize) -> BlendShape {
    target.positions.resize(vertex_count, Float3::default());
    target.normals.resize(vertex_count, None);
    target.tangents.resize(vertex_count, None);
    let has_normals = target.has_normals;
    let has_tangents = target.has_tangents;
    let dense = |deltas: &[Option<Float3>]| {
        deltas
            .iter()
            .map(|delta| delta.unwrap_or_default())
            .collect()
    };
    BlendShape {
        name,
        storage: BlendShapeStorage::DENSE,
        has_normals,
        has_tangents,
        frames: vec![BlendShapeFrame {
            weight: 1.0,
            position_deltas: std::mem::take(&mut target.positions),
            normal_deltas: has_normals.then(|| dense(&target.normals)),
            tangent_deltas: has_tangents.then(|| dense(&target.tangents)),
            ranges: None,
        }],
    }
}
