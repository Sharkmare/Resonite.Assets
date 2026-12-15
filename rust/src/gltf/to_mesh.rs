// One glTF mesh as the MeshX Resonite's model importer makes of it (FrooxEngine.ModelImporter with Assimp):
// X is negated to reach the engine's left-handed space, triangles are reversed, V becomes 1 - V, and the
// inverse bind matrices are mirrored the same way. Vertex order and triangle order are kept as the file has them,
// and so are values the importer would round or drop: blendshape deltas, weights of up to four influences, tiny weights.
// Vertex colours keep the profile glTF gives them unless the options ask for the importer's double conversion.
use std::collections::{BTreeSet, HashMap};
use std::path::Path;

use crate::conversion::{ConversionLoss, LossLedger};
use crate::error::{invalid_argument, invalid_data, Result};
use crate::gltf::file::{integer_of, optional_index, optional_integer, required_index, GltfFile};
use crate::json::Json;
use crate::meshes::{
    BlendShape, BlendShapeFrame, BlendShapeStorage, Bone, BoneBinding, ColorProfile, Mesh, Submesh,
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
const SLOT_COUNT: usize = 4;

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
    // COLOR_0 is linear in glTF. Linear stores it as it is, so the package shows the colours the author meant. sRGB stores
    // the same values under the sRGB profile, which the renderer linearises again: the colours the model importer gives
    // (vertex-colours-linearised-twice). sRGBAlpha is refused.
    pub vertex_colour_profile: ColorProfile,
}

#[derive(Clone, Debug)]
pub struct GltfMeshConversion {
    pub mesh: Mesh,
    pub losses: Vec<ConversionLoss>,
    pub warnings: Vec<String>,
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
    let (skin, skins_disagree) = find_skin(file, mesh_index)?;

    let mut builder = MeshBuilder::new(file, skin, options.influence_trim);
    let Some(Json::Array(primitives)) = mesh_element.get("primitives") else {
        return Err(invalid_data(format!(
            "Mesh {mesh_index} has no primitives."
        )));
    };
    for primitive in primitives {
        builder.add_primitive(primitive, &mut ledger)?;
    }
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
    })
}

fn name_of(element: &Json) -> &str {
    element.get("name").and_then(Json::as_str).unwrap_or("")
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

fn find_skin(file: &GltfFile, mesh_index: usize) -> Result<(Option<usize>, bool)> {
    let mut skins = Vec::new();
    for node in file.items("nodes") {
        if optional_index(node, "mesh")? == Some(mesh_index) {
            skins.push(optional_index(node, "skin")?);
        }
    }
    let distinct: BTreeSet<Option<usize>> = skins.iter().copied().collect();
    Ok((skins.into_iter().flatten().next(), distinct.len() > 1))
}

// ModelImporter.ImportMesh appends "_" to a blendshape name until the mesh has no shape of that name, and the engine's MeshX refuses to load two shapes of one name.
fn unique_name(mut name: String, taken: &mut std::collections::HashSet<String>) -> String {
    while taken.contains(&name) {
        name.push('_');
    }
    taken.insert(name.clone());
    name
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

// A node that only places this mesh at the origin adds nothing a MeshX leaves out.
fn is_bare_holder(node: &Json, mesh_index: usize) -> Result<bool> {
    Ok(optional_index(node, "mesh")? == Some(mesh_index)
        && ["children", "matrix", "translation", "rotation", "scale"]
            .iter()
            .all(|key| node.get(key).is_none()))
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
    let mut placed = 0;
    for node in file.items("nodes") {
        if !is_bare_holder(node, mesh_index)? {
            placed += 1;
        }
    }
    count(
        placed,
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

// The importer stores V as 1 - V. Below 0.5 a float is finer than it is near 1, so some values do not come back.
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

// Assimp stores the bitangent as cross(N, T) * w; the engine mirrors all three and recovers w from them.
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

// glTF stores matrices column by column; the mirror is conjugation by diag(-1, 1, 1, 1), which negates
// every element in row 0 or column 0 except the corner.
#[rustfmt::skip]
fn mirrored_matrix(column_major: &[f32], index: usize) -> Float4x4 {
    let element = |row: usize, column: usize| {
        let value = column_major[index * 16 + column * 4 + row];
        if (row == 0) != (column == 0) { -value } else { value }
    };
    Float4x4::new(
        element(0, 0), element(0, 1), element(0, 2), element(0, 3),
        element(1, 0), element(1, 1), element(1, 2), element(1, 3),
        element(2, 0), element(2, 1), element(2, 2), element(2, 3),
        element(3, 0), element(3, 1), element(3, 2), element(3, 3),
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
            indices
                .chunks_exact(3)
                .map(|corner| [corner[0], corner[1], corner[2]])
                .collect()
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

// BoneBinding.AddBone, Sort and FillInEmpty(0), as ModelImporter.ImportMesh leaves every vertex. The engine also
// normalizes every vertex and drops influences under 0.0001; here only a vertex that lost influences is rescaled.
fn engine_binding(influences: &[(usize, f32)], normalize: bool) -> BoneBinding {
    let mut bones = [-1i32; SLOT_COUNT];
    let mut weights = [0f32; SLOT_COUNT];
    for &(joint, weight) in influences {
        let mut smallest = 0;
        let mut smallest_weight = f32::MAX;
        for (slot, &slot_weight) in weights.iter().enumerate() {
            if slot_weight < smallest_weight {
                smallest_weight = slot_weight;
                smallest = slot;
            }
        }
        if weight > smallest_weight {
            bones[smallest] = joint as i32;
            weights[smallest] = weight;
        }
    }
    let mut swapped = true;
    while swapped {
        swapped = false;
        for slot in 0..SLOT_COUNT - 1 {
            if weights[slot] < weights[slot + 1] {
                bones.swap(slot, slot + 1);
                weights.swap(slot, slot + 1);
                swapped = true;
            }
        }
    }
    let mut binding = BoneBinding {
        bone_indices: bones,
        weights,
    };
    if normalize {
        binding = binding.normalized();
    }
    if bones.iter().all(|&bone| bone < 0) {
        binding.bone_indices[0] = 0;
        binding.weights[0] = 1.0;
    }
    binding
}

#[derive(Default)]
struct TargetData {
    positions: Vec<Float3>,
    normals: Vec<Option<Float3>>,
    tangents: Vec<Option<Float3>>,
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
}

impl<'file> MeshBuilder<'file> {
    fn new(file: &'file GltfFile, skin: Option<usize>, influence_trim: BoneInfluenceTrim) -> Self {
        Self {
            file,
            skin,
            influence_trim,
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

    // Every attribute is read for each of the primitive's vertices, so a shorter or wider accessor is refused rather than read past.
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
        self.file.read_floats(accessor).map(Some)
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
                self.shared_vertex_base.insert(key, base);
                self.add_vertices(attributes, ledger)?;
                self.add_targets(primitive, base, ledger)?;
                base
            }
        };
        let vertex_count = self
            .file
            .accessor_count(required_index(attributes, "POSITION")?)?;
        let indices = match optional_index(primitive, "indices")? {
            Some(accessor) => self.file.read_unsigned(accessor)?,
            None => (0..vertex_count as u32).collect(),
        };
        if indices.iter().any(|&index| index as usize >= vertex_count) {
            return Err(invalid_data(format!(
                "A primitive index is outside its {vertex_count} vertices."
            )));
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
        while let (Some(joints), Some(_)) = (
            optional_index(attributes, &format!("JOINTS_{}", skin_sets.len()))?,
            optional_index(attributes, &format!("WEIGHTS_{}", skin_sets.len()))?,
        ) {
            let set = skin_sets.len();
            self.require_shape(joints, &format!("JOINTS_{set}"), count, &[SLOT_COUNT])?;
            let weights = self
                .read(attributes, &format!("WEIGHTS_{set}"), count, &[SLOT_COUNT])?
                .expect("WEIGHTS was found above");
            if let Some(position) = weights.iter().position(|weight| !weight.is_finite()) {
                return Err(invalid_data(format!(
                    "Vertex {} has a weight of {}; weights must be finite.",
                    position / SLOT_COUNT,
                    weights[position]
                )));
            }
            skin_sets.push((self.file.read_unsigned(joints)?, weights));
        }
        count_unsupported_attributes(attributes, texcoords.len(), skin_sets.len(), ledger)?;
        if !skin_sets.is_empty() && self.skin.is_none() {
            ledger.add(UNSKINNED_JOINTS, 1)?;
            skin_sets.clear();
        }
        self.any_joints |= !skin_sets.is_empty();
        while self.uv_channels.len() < texcoords.len() {
            self.uv_channels.push(vec![None; self.positions.len()]);
        }

        for vertex in 0..count {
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
            let target = &mut self.targets[index];
            for vertex in 0..count {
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
        if self.normals.iter().any(Option::is_some) {
            mesh.normals = Some(
                self.normals
                    .iter()
                    .map(|normal| normal.unwrap_or_default())
                    .collect(),
            );
        }
        if self.tangents.iter().any(Option::is_some) {
            mesh.tangents = Some(
                self.tangents
                    .iter()
                    .map(|tangent| tangent.unwrap_or_default())
                    .collect(),
            );
        }
        if self.colors.iter().any(Option::is_some) {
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
                Some(matrices) => mirrored_matrix(matrices, joint),
                None => Float4x4::IDENTITY,
            };
            mesh.bones.push(Bone {
                name: self.bone_name(node)?,
                bind_pose,
            });
        }
        let mut bindings = Vec::with_capacity(self.influences.len());
        for (vertex, vertex_influences) in self.influences.iter().enumerate() {
            if let Some(highest) = vertex_influences
                .iter()
                .map(|&(joint, _)| joint)
                .filter(|&joint| joint >= joints.len())
                .max()
            {
                return Err(invalid_data(format!(
                    "Vertex {vertex} names joint {highest}; the skin has {}.",
                    joints.len()
                )));
            }
            let trimmed = vertex_influences.len() > SLOT_COUNT;
            if trimmed {
                ledger.add(BONE_INFLUENCES_OVER_4, 1)?;
            }
            bindings.push(engine_binding(
                vertex_influences,
                trimmed && self.influence_trim == BoneInfluenceTrim::Renormalize,
            ));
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

// Assimp adds every positive influence bone by bone, in joint order, and the engine keeps four by BoneBinding.AddBone.
fn influences(skin_sets: &[(Vec<u32>, Vec<f32>)], vertex: usize) -> Vec<(usize, f32)> {
    let mut found = Vec::new();
    for (joints, weights) in skin_sets {
        for slot in 0..SLOT_COUNT {
            let weight = weights[vertex * SLOT_COUNT + slot];
            // A joint past i32::MAX becomes i32::MAX, as in .NET, which add_skin then refuses as a joint the skin lacks.
            if weight > 0.0 {
                let joint = joints[vertex * SLOT_COUNT + slot].min(i32::MAX as u32);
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
    let has_normals = target.normals.iter().any(Option::is_some);
    let has_tangents = target.tangents.iter().any(Option::is_some);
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
