//! One FBX mesh as the MeshX Resonite's model import builds of it through the engine's Assimp.
use crate::engine_import::unique_name;
use std::collections::{BTreeSet, HashMap, HashSet};
use std::path::Path;

use crate::conversion::{ConversionLoss, LossLedger};
use crate::engine_import::{engine_binding, mirrored_column_major, SLOT_COUNT};
use crate::error::{invalid_argument, invalid_data, number_words, Result};
use crate::fbx::document::{FbxDocument, FbxNode, FbxProperty};
use crate::gltf::BoneInfluenceTrim;
use crate::meshes::{
    BlendShape, BlendShapeFrame, BlendShapeStorage, Bone, ColorProfile, Mesh, Submesh,
    SubmeshTopology, UvChannel,
};
use crate::values::{Color, Float3, Float4};

pub const BONE_INFLUENCES_OVER_4: &str = "bone-influences-over-4";
pub const COLOUR_SETS_BEYOND_FIRST: &str = "colour-sets-beyond-first";
pub const LINE_POLYGONS: &str = "line-polygons";
pub const LOSS_NAMES: [&str; 3] = [
    BONE_INFLUENCES_OVER_4,
    COLOUR_SETS_BEYOND_FIRST,
    LINE_POLYGONS,
];

const MAXIMUM_UV_SETS: usize = 8;
const HUNDRED: f64 = 100.0;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum FbxBlendShapeLayout {
    /// One blendshape per channel, its in-between shapes as frames at their full weights.
    #[default]
    PerChannel,
    /// One single-frame blendshape per shape, named "channel.shape" to match an imported model's drivers.
    PerShapeAsImported,
}

#[derive(Clone, Debug)]
pub struct FbxMeshOptions {
    // The model node name the import gives the slot, needed when the file has more than one mesh.
    pub mesh_name: Option<String>,
    pub allowed_losses: Vec<String>,
    pub influence_trim: BoneInfluenceTrim,
    // Blender's FBX exporter writes vertex colours as sRGB unless told otherwise.
    pub vertex_colour_profile: ColorProfile,
    pub blend_shape_layout: FbxBlendShapeLayout,
}

impl Default for FbxMeshOptions {
    fn default() -> Self {
        FbxMeshOptions {
            mesh_name: None,
            allowed_losses: Vec::new(),
            influence_trim: BoneInfluenceTrim::Renormalize,
            vertex_colour_profile: ColorProfile::SRgb,
            blend_shape_layout: FbxBlendShapeLayout::PerChannel,
        }
    }
}

#[derive(Clone, Debug)]
pub struct FbxMeshConversion {
    pub mesh: Mesh,
    pub losses: Vec<ConversionLoss>,
    pub warnings: Vec<String>,
}

pub fn convert_file(path: impl AsRef<Path>, options: &FbxMeshOptions) -> Result<FbxMeshConversion> {
    convert(&FbxDocument::read_file(path)?, options)
}

pub fn convert(document: &FbxDocument, options: &FbxMeshOptions) -> Result<FbxMeshConversion> {
    let scene = Scene::new(document);
    convert_model(&scene, select_model(&scene, options)?, options)
}

pub(crate) fn convert_model(
    scene: &Scene,
    model: &FbxNode,
    options: &FbxMeshOptions,
) -> Result<FbxMeshConversion> {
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
    let geometries: Vec<&FbxNode> = scene
        .children(model)
        .into_iter()
        .filter(|child| child.name == "Geometry" && kind(child) == "Mesh")
        .collect();
    if geometries.len() != 1 {
        return Err(invalid_data(format!(
            "Model '{}' has {} mesh geometries.",
            object_name(model),
            geometries.len()
        )));
    }
    let mut warnings = Vec::new();
    let mut mesh = MeshBuilder::new(
        scene,
        geometries[0],
        options.influence_trim,
        options.blend_shape_layout,
    )
    .build(&mut ledger, &mut warnings)?;
    if mesh.colors.is_some() {
        mesh.color_profile = options.vertex_colour_profile;
    }
    mesh.validate()?;
    Ok(FbxMeshConversion {
        mesh,
        losses: ledger.require_allowed()?,
        warnings,
    })
}

fn select_model<'document>(
    scene: &Scene<'document>,
    options: &FbxMeshOptions,
) -> Result<&'document FbxNode> {
    let models: Vec<&FbxNode> = scene
        .objects
        .iter()
        .filter(|node| node.name == "Model" && kind(node) == "Mesh")
        .collect();
    if let Some(name) = &options.mesh_name {
        let matches: Vec<&FbxNode> = models
            .iter()
            .copied()
            .filter(|model| object_name(model) == *name)
            .collect();
        return match matches.as_slice() {
            [only] => Ok(only),
            _ => Err(invalid_argument(format!(
                "{} meshes are named '{name}'.",
                matches.len()
            ))),
        };
    }
    match models.as_slice() {
        [only] => Ok(only),
        [] => Err(invalid_data("The file has no meshes.")),
        _ => Err(invalid_argument(format!(
            "The file has {} meshes ({}); choose one by name.",
            models.len(),
            models
                .iter()
                .map(|model| format!("'{}'", object_name(model)))
                .collect::<Vec<_>>()
                .join(", ")
        ))),
    }
}

pub(crate) fn text_of(property: &FbxProperty) -> Option<&str> {
    match property {
        FbxProperty::String(text) => Some(text),
        _ => None,
    }
}

// Binary files write "Name\0\x01Class" and ASCII files "Class::Name", and the import uses Name.
pub fn object_name(node: &FbxNode) -> String {
    let full = node.properties.get(1).and_then(text_of).unwrap_or("");
    if let Some(at) = full.find("\0\u{1}") {
        return full[..at].to_owned();
    }
    match full.find("::") {
        Some(at) => full[at + 2..].to_owned(),
        None => full.to_owned(),
    }
}

// Assimp keeps the class prefix of an empty name and calls a nameless channel or shape AnimMesh.
pub(crate) fn imported_shape_name(node: &FbxNode) -> String {
    let stored = node.properties.get(1).and_then(text_of).unwrap_or("");
    let full = match stored.split_once("\0\u{1}") {
        Some((name, class_name)) => format!("{class_name}::{name}"),
        None => stored.to_owned(),
    };
    if full.is_empty() {
        return "AnimMesh".to_owned();
    }
    let name = object_name(node);
    if name.is_empty() {
        full
    } else {
        name
    }
}

pub(crate) fn kind(node: &FbxNode) -> &str {
    node.properties.get(2).and_then(text_of).unwrap_or("")
}

pub(crate) fn as_integer(property: &FbxProperty) -> Option<i64> {
    match property {
        FbxProperty::Long(value) => Some(*value),
        FbxProperty::Int(value) => Some(i64::from(*value)),
        FbxProperty::Short(value) => Some(i64::from(*value)),
        _ => None,
    }
}

pub(crate) fn as_number(property: &FbxProperty) -> Option<f64> {
    match property {
        FbxProperty::Double(value) => Some(*value),
        FbxProperty::Float(value) => Some(f64::from(*value)),
        FbxProperty::Long(value) => Some(*value as f64),
        FbxProperty::Int(value) => Some(f64::from(*value)),
        FbxProperty::Short(value) => Some(f64::from(*value)),
        _ => None,
    }
}

/// A three-number Properties70 property such as "Lcl Scaling", or None when the object lacks it.
pub(crate) fn number_property(node: &FbxNode, name: &str) -> Option<f64> {
    node.child("Properties70")?
        .children
        .iter()
        .find(|entry| {
            entry.name == "P"
                && entry.properties.len() >= 5
                && text_of(&entry.properties[0]) == Some(name)
        })
        .and_then(|entry| as_number(&entry.properties[4]))
}

pub(crate) fn vector3_property(node: &FbxNode, name: &str) -> Result<Option<[f64; 3]>> {
    let Some(property) = node.child("Properties70").and_then(|properties| {
        properties.children.iter().find(|entry| {
            entry.name == "P"
                && entry.properties.len() >= 7
                && text_of(&entry.properties[0]) == Some(name)
        })
    }) else {
        return Ok(None);
    };
    match (
        as_number(&property.properties[4]),
        as_number(&property.properties[5]),
        as_number(&property.properties[6]),
    ) {
        (Some(x), Some(y), Some(z)) => Ok(Some([x, y, z])),
        _ => Err(invalid_data(format!(
            "Property '{name}' is not three numbers."
        ))),
    }
}

pub(crate) fn text(node: Option<&FbxNode>) -> Option<&str> {
    node.and_then(|node| node.properties.first())
        .and_then(text_of)
}

pub(crate) fn integer(node: Option<&FbxNode>) -> Option<i64> {
    node.and_then(|node| node.properties.first())
        .and_then(as_integer)
}

pub(crate) fn doubles(node: Option<&FbxNode>, what: &str) -> Result<Option<Vec<f64>>> {
    let Some(property) = node.and_then(|node| node.properties.first()) else {
        return Ok(None);
    };
    Ok(Some(match property {
        FbxProperty::DoubleArray(values) => require_singles(values, what)?.to_vec(),
        FbxProperty::FloatArray(values) => values.iter().map(|&value| f64::from(value)).collect(),
        FbxProperty::LongArray(values) => values.iter().map(|&value| value as f64).collect(),
        FbxProperty::IntArray(values) => values.iter().map(|&value| f64::from(value)).collect(),
        _ => return Err(invalid_data(format!("{what} is not a number array."))),
    }))
}

pub(crate) fn overflows_float32(value: f64) -> bool {
    value.is_finite() && (value as f32).is_infinite()
}

// A float would hold such a number as infinity.
fn require_singles<'values>(values: &'values [f64], what: &str) -> Result<&'values [f64]> {
    match values.iter().position(|value| overflows_float32(*value)) {
        None => Ok(values),
        Some(at) => Err(invalid_data(format!(
            "{what} value {at} is {}, which does not fit a 32-bit float.",
            number_words(values[at])
        ))),
    }
}

pub(crate) fn integers(node: Option<&FbxNode>, what: &str) -> Result<Option<Vec<i32>>> {
    let Some(property) = node.and_then(|node| node.properties.first()) else {
        return Ok(None);
    };
    Ok(Some(match property {
        FbxProperty::IntArray(values) => values.clone(),
        FbxProperty::LongArray(values) => values
            .iter()
            .map(|&value| i32::try_from(value))
            .collect::<std::result::Result<_, _>>()
            .map_err(|_| invalid_data(format!("{what} is not an integer array.")))?,
        _ => return Err(invalid_data(format!("{what} is not an integer array."))),
    }))
}

/// Objects by id, with their children in the order the file's connections list them.
pub(crate) struct Scene<'document> {
    pub(crate) objects: &'document [FbxNode],
    by_id: HashMap<i64, &'document FbxNode>,
    children_of: HashMap<i64, Vec<i64>>,
    properties_of: HashMap<i64, Vec<(i64, &'document str)>>,
}

impl<'document> Scene<'document> {
    pub(crate) fn new(document: &'document FbxDocument) -> Self {
        let objects = document
            .node("Objects")
            .map(|node| node.children.as_slice())
            .unwrap_or(&[]);
        let mut by_id = HashMap::new();
        for node in objects {
            if let Some(id) = node.properties.first().and_then(as_integer) {
                by_id.entry(id).or_insert(node);
            }
        }
        let mut children_of: HashMap<i64, Vec<i64>> = HashMap::new();
        let mut properties_of: HashMap<i64, Vec<(i64, &str)>> = HashMap::new();
        for connection in document
            .node("Connections")
            .map(|node| node.children.as_slice())
            .unwrap_or(&[])
        {
            if connection.name != "C" || connection.properties.len() < 3 {
                continue;
            }
            if let (Some(child), Some(parent)) = (
                as_integer(&connection.properties[1]),
                as_integer(&connection.properties[2]),
            ) {
                children_of.entry(parent).or_default().push(child);
                if text_of(&connection.properties[0]) == Some("OP") {
                    if let Some(property) = connection.properties.get(3).and_then(text_of) {
                        properties_of
                            .entry(parent)
                            .or_default()
                            .push((child, property));
                    }
                }
            }
        }
        Scene {
            objects,
            by_id,
            children_of,
            properties_of,
        }
    }

    pub(crate) fn find(&self, id: i64) -> Option<&'document FbxNode> {
        self.by_id.get(&id).copied()
    }

    /// The objects connected to the scene root, id 0.
    pub(crate) fn root_children(&self) -> Vec<&'document FbxNode> {
        self.children_of
            .get(&0)
            .map(|children| {
                children
                    .iter()
                    .filter_map(|child| self.by_id.get(child).copied())
                    .collect()
            })
            .unwrap_or_default()
    }

    pub(crate) fn property_children(
        &self,
        node: &FbxNode,
    ) -> Vec<(&'document FbxNode, &'document str)> {
        node.properties
            .first()
            .and_then(as_integer)
            .filter(|id| {
                self.by_id
                    .get(id)
                    .is_some_and(|found| std::ptr::eq(*found, node))
            })
            .and_then(|id| self.properties_of.get(&id))
            .map(|connected| {
                connected
                    .iter()
                    .filter_map(|(child, property)| Some((*self.by_id.get(child)?, *property)))
                    .collect()
            })
            .unwrap_or_default()
    }

    pub(crate) fn children(&self, node: &FbxNode) -> Vec<&'document FbxNode> {
        let Some(id) = node.properties.first().and_then(as_integer) else {
            return Vec::new();
        };
        if !self
            .by_id
            .get(&id)
            .is_some_and(|found| std::ptr::eq(*found, node))
        {
            return Vec::new();
        }
        self.children_of
            .get(&id)
            .map(|children| {
                children
                    .iter()
                    .filter_map(|child| self.by_id.get(child).copied())
                    .collect()
            })
            .unwrap_or_default()
    }

    pub(crate) fn children_of_kind(
        &self,
        node: &FbxNode,
        name: &str,
        node_kind: &str,
    ) -> Vec<&'document FbxNode> {
        self.children(node)
            .into_iter()
            .filter(|child| child.name == name && kind(child) == node_kind)
            .collect()
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Mapping {
    ByPolygonVertex,
    ByControlPoint,
    ByPolygon,
    AllSame,
}

// One layer element: its values and how a polygon corner finds its value among them.
struct Layer {
    values: Vec<f64>,
    indices: Option<Vec<i32>>,
    mapping: Mapping,
}

impl Layer {
    fn read(
        element: &FbxNode,
        values_name: &str,
        components: usize,
        counts: &Counts,
    ) -> Result<Layer> {
        let mapping_name = text(element.child("MappingInformationType")).unwrap_or("");
        let reference = text(element.child("ReferenceInformationType")).unwrap_or("");
        let values = doubles(element.child(values_name), values_name)?.unwrap_or_default();
        if !values.len().is_multiple_of(components) {
            return Err(invalid_data(format!(
                "{} has {} values, not a multiple of {components}.",
                element.name,
                values.len()
            )));
        }
        let indices = match reference {
            "Direct" => None,
            "IndexToDirect" | "Index" => {
                let index_name = match values_name {
                    "Colors" => "ColorIndex".to_owned(),
                    "Normals" => "NormalsIndex".to_owned(),
                    "Tangents" => "TangentsIndex".to_owned(),
                    "Binormals" => "BinormalsIndex".to_owned(),
                    other => format!("{other}Index"),
                };
                Some(integers(element.child(&index_name), &index_name)?.unwrap_or_default())
            }
            other => {
                return Err(invalid_data(format!(
                    "{} has reference type '{other}'.",
                    element.name
                )))
            }
        };
        let (mapping, expected) = match mapping_name {
            "ByPolygonVertex" => (Mapping::ByPolygonVertex, counts.corners),
            "ByVertice" | "ByVertex" => (Mapping::ByControlPoint, counts.control_points),
            "ByPolygon" => (Mapping::ByPolygon, counts.polygons),
            "AllSame" => (Mapping::AllSame, 1),
            other => {
                return Err(invalid_data(format!(
                    "{} has mapping type '{other}'.",
                    element.name
                )))
            }
        };
        let value_count = values.len() / components;
        let count = indices.as_ref().map_or(value_count, Vec::len);
        if count < expected {
            return Err(invalid_data(format!(
                "{} maps {count} values {mapping_name}; the geometry needs {expected}.",
                element.name
            )));
        }
        if indices.as_ref().is_some_and(|indices| {
            indices
                .iter()
                .any(|&index| index < 0 || index as usize >= value_count)
        }) {
            return Err(invalid_data(format!(
                "{} indexes a value outside its {value_count}.",
                element.name
            )));
        }
        Ok(Layer {
            values,
            indices,
            mapping,
        })
    }

    fn index(&self, control_point: usize, corner: usize, polygon: usize) -> usize {
        let slot = match self.mapping {
            Mapping::ByPolygonVertex => corner,
            Mapping::ByControlPoint => control_point,
            Mapping::ByPolygon => polygon,
            Mapping::AllSame => 0,
        };
        match &self.indices {
            Some(indices) => indices[slot] as usize,
            None => slot,
        }
    }
}

struct Counts {
    corners: usize,
    control_points: usize,
    polygons: usize,
}

fn mirrored(values: &[f64], index: usize) -> Float3 {
    Float3::new(
        -(values[index * 3] as f32),
        values[index * 3 + 1] as f32,
        values[index * 3 + 2] as f32,
    )
}

// ImportMesh takes the handedness from the mirrored normal, tangent and bitangent the file holds.
fn engine_tangent(normal: Float3, tangent: Float3, bitangent: Float3) -> Float4 {
    let cross_x = normal.y * tangent.z - normal.z * tangent.y;
    let cross_y = normal.z * tangent.x - normal.x * tangent.z;
    let cross_z = normal.x * tangent.y - normal.y * tangent.x;
    let dot = cross_x * bitangent.x + cross_y * bitangent.y + cross_z * bitangent.z;
    Float4::new(
        tangent.x,
        tangent.y,
        tangent.z,
        if dot <= 0.0 { 1.0 } else { -1.0 },
    )
}

/// Corners agreeing on every layer index are one vertex, as JoinIdenticalVertices leaves them.
#[derive(Clone, PartialEq, Eq, Hash)]
struct Corner {
    control_point: usize,
    normal: Option<usize>,
    tangent: Option<usize>,
    binormal: Option<usize>,
    colour: Option<usize>,
    uvs: Vec<usize>,
}

struct MeshBuilder<'scene, 'document> {
    scene: &'scene Scene<'document>,
    geometry: &'document FbxNode,
    influence_trim: BoneInfluenceTrim,
    blend_shape_layout: FbxBlendShapeLayout,
    control_points: Vec<f64>,
    polygons: Vec<Vec<usize>>,
    polygon_corners: Vec<Vec<usize>>,
    normals: Option<Layer>,
    tangents: Option<Layer>,
    binormals: Option<Layer>,
    colours: Option<Layer>,
    uvs: Vec<Layer>,
    materials: Option<Vec<i32>>,
}

impl<'scene, 'document> MeshBuilder<'scene, 'document> {
    fn new(
        scene: &'scene Scene<'document>,
        geometry: &'document FbxNode,
        influence_trim: BoneInfluenceTrim,
        blend_shape_layout: FbxBlendShapeLayout,
    ) -> Self {
        MeshBuilder {
            scene,
            geometry,
            influence_trim,
            blend_shape_layout,
            control_points: Vec::new(),
            polygons: Vec::new(),
            polygon_corners: Vec::new(),
            normals: None,
            tangents: None,
            binormals: None,
            colours: None,
            uvs: Vec::new(),
            materials: None,
        }
    }

    fn control_point_count(&self) -> usize {
        self.control_points.len() / 3
    }

    fn counts(&self) -> Counts {
        Counts {
            corners: self.polygon_corners.iter().map(Vec::len).sum(),
            control_points: self.control_point_count(),
            polygons: self.polygons.len(),
        }
    }

    fn build(mut self, ledger: &mut LossLedger, warnings: &mut Vec<String>) -> Result<Mesh> {
        // Assimp's MeshGeometry requires both arrays.
        self.control_points = doubles(self.geometry.child("Vertices"), "Vertices")?
            .ok_or_else(|| invalid_data("The geometry has no Vertices array."))?;
        if !self.control_points.len().is_multiple_of(3) {
            return Err(invalid_data(format!(
                "The geometry has {} vertex components, not a multiple of 3.",
                self.control_points.len()
            )));
        }
        self.read_polygons()?;
        self.read_layers(ledger, warnings)?;

        let has_tangents =
            self.normals.is_some() && self.tangents.is_some() && self.binormals.is_some();
        let mut positions = Vec::new();
        let mut normals = Vec::new();
        let mut tangents = Vec::new();
        let mut colours = Vec::new();
        let mut uv_values: Vec<Vec<f32>> = self.uvs.iter().map(|_| Vec::new()).collect();
        let mut vertex_control_points = Vec::new();
        let mut submeshes: Vec<Submesh> = Vec::new();
        let materials: BTreeSet<i32> = (0..self.polygons.len())
            .map(|polygon| self.material_of(polygon))
            .collect();
        for material in materials {
            let mut vertex_of: HashMap<Corner, usize> = HashMap::new();
            let mut points: Option<(usize, Vec<i32>)> = None;
            let mut triangles: Option<(usize, Vec<i32>)> = None;
            for polygon in 0..self.polygons.len() {
                if self.material_of(polygon) != material {
                    continue;
                }
                let mut corners = Vec::with_capacity(self.polygons[polygon].len());
                for place in 0..self.polygons[polygon].len() {
                    let control_point = self.polygons[polygon][place];
                    let corner = self.polygon_corners[polygon][place];
                    let key = Corner {
                        control_point,
                        normal: self
                            .normals
                            .as_ref()
                            .map(|layer| layer.index(control_point, corner, polygon)),
                        tangent: if has_tangents {
                            self.tangents
                                .as_ref()
                                .map(|layer| layer.index(control_point, corner, polygon))
                        } else {
                            None
                        },
                        binormal: if has_tangents {
                            self.binormals
                                .as_ref()
                                .map(|layer| layer.index(control_point, corner, polygon))
                        } else {
                            None
                        },
                        colour: self
                            .colours
                            .as_ref()
                            .map(|layer| layer.index(control_point, corner, polygon)),
                        uvs: self
                            .uvs
                            .iter()
                            .map(|layer| layer.index(control_point, corner, polygon))
                            .collect(),
                    };
                    if let Some(&vertex) = vertex_of.get(&key) {
                        corners.push(vertex as i32);
                        continue;
                    }
                    let vertex = positions.len();
                    vertex_control_points.push(control_point);
                    positions.push(mirrored(&self.control_points, control_point));
                    if let (Some(layer), Some(index)) = (&self.normals, key.normal) {
                        normals.push(mirrored(&layer.values, index));
                    }
                    if let (
                        Some(normal_layer),
                        Some(tangent_layer),
                        Some(binormal_layer),
                        Some(normal),
                        Some(tangent),
                        Some(binormal),
                    ) = (
                        &self.normals,
                        &self.tangents,
                        &self.binormals,
                        key.normal,
                        key.tangent,
                        key.binormal,
                    ) {
                        tangents.push(engine_tangent(
                            mirrored(&normal_layer.values, normal),
                            mirrored(&tangent_layer.values, tangent),
                            mirrored(&binormal_layer.values, binormal),
                        ));
                    }
                    if let (Some(layer), Some(index)) = (&self.colours, key.colour) {
                        let at = index * 4;
                        colours.push(Color::new(
                            layer.values[at] as f32,
                            layer.values[at + 1] as f32,
                            layer.values[at + 2] as f32,
                            layer.values[at + 3] as f32,
                        ));
                    }
                    for (channel, layer) in self.uvs.iter().enumerate() {
                        let at = key.uvs[channel] * 2;
                        uv_values[channel]
                            .extend([layer.values[at] as f32, layer.values[at + 1] as f32]);
                    }
                    vertex_of.insert(key, vertex);
                    corners.push(vertex as i32);
                }
                match corners.len() {
                    2 => ledger.add(LINE_POLYGONS, 1)?,
                    1 => {
                        let (_, indices) = points.get_or_insert_with(|| {
                            submeshes.push(Submesh {
                                topology: SubmeshTopology::Points,
                                indices: Vec::new(),
                            });
                            (submeshes.len() - 1, Vec::new())
                        });
                        indices.push(corners[0]);
                    }
                    _ => {
                        let (_, indices) = triangles.get_or_insert_with(|| {
                            submeshes.push(Submesh {
                                topology: SubmeshTopology::Triangles,
                                indices: Vec::new(),
                            });
                            (submeshes.len() - 1, Vec::new())
                        });
                        // FlipWindingOrder reverses the polygon and ImportMesh then fans it from its first corner.
                        corners.reverse();
                        for fan in 1..corners.len() - 1 {
                            indices.extend([corners[0], corners[fan], corners[fan + 1]]);
                        }
                    }
                }
            }
            for (at, indices) in [points, triangles].into_iter().flatten() {
                submeshes[at].indices = indices;
            }
        }

        let mut mesh = Mesh {
            positions,
            ..Mesh::default()
        };
        if self.normals.is_some() {
            mesh.normals = Some(normals);
        }
        if !tangents.is_empty() {
            mesh.tangents = Some(tangents);
        }
        if self.colours.is_some() {
            mesh.colors = Some(colours);
        }
        for values in uv_values {
            mesh.uv_channels.push(UvChannel {
                dimension: 2,
                values,
            });
        }
        mesh.submeshes.extend(submeshes.into_iter().map(Some));
        self.add_skin(&mut mesh, &vertex_control_points, ledger)?;
        self.add_blend_shapes(&mut mesh, &vertex_control_points)?;
        Ok(mesh)
    }

    fn material_of(&self, polygon: usize) -> i32 {
        match &self.materials {
            None => 0,
            Some(materials) if materials.len() == 1 => materials[0],
            Some(materials) => materials[polygon],
        }
    }

    fn read_polygons(&mut self) -> Result<()> {
        let indices = integers(
            self.geometry.child("PolygonVertexIndex"),
            "PolygonVertexIndex",
        )?
        .ok_or_else(|| invalid_data("The geometry has no PolygonVertexIndex array."))?;
        let control_point_count = self.control_point_count();
        let mut current = Vec::new();
        let mut current_corners = Vec::new();
        for (corner, &index) in indices.iter().enumerate() {
            let last = index < 0;
            let control_point = if last { !index } else { index } as usize;
            if control_point >= control_point_count {
                return Err(invalid_data(format!(
                    "Polygon corner {corner} names vertex {control_point}; the geometry has {control_point_count}."
                )));
            }
            current.push(control_point);
            current_corners.push(corner);
            if last {
                self.polygons.push(std::mem::take(&mut current));
                self.polygon_corners
                    .push(std::mem::take(&mut current_corners));
            }
        }
        if !current.is_empty() {
            return Err(invalid_data(
                "The last polygon has no end marker (a negative index).",
            ));
        }
        Ok(())
    }

    // The layer elements Assimp keeps and the engine reads (docs/formats/fbx.md).
    fn read_layers(&mut self, ledger: &mut LossLedger, warnings: &mut Vec<String>) -> Result<()> {
        let geometry = self.geometry;
        let counts = self.counts();
        let mut colour_sets = 0;
        for layer in geometry
            .children
            .iter()
            .filter(|child| child.name == "Layer")
        {
            for reference in layer
                .children
                .iter()
                .filter(|child| child.name == "LayerElement")
            {
                let element_type = text(reference.child("Type")).unwrap_or("");
                let typed_index = integer(reference.child("TypedIndex")).unwrap_or(0);
                let Some(element) = geometry.children.iter().find(|child| {
                    child.name == element_type
                        && child.properties.first().and_then(as_integer) == Some(typed_index)
                }) else {
                    warnings.push(format!(
                        "A layer names {element_type} {typed_index}, which the geometry does not have."
                    ));
                    continue;
                };
                match element_type {
                    "LayerElementNormal" if self.normals.is_none() => {
                        self.normals = Some(Layer::read(element, "Normals", 3, &counts)?)
                    }
                    "LayerElementTangent" if self.tangents.is_none() => {
                        self.tangents = Some(Layer::read(element, "Tangents", 3, &counts)?)
                    }
                    "LayerElementBinormal" if self.binormals.is_none() => {
                        self.binormals = Some(Layer::read(element, "Binormals", 3, &counts)?)
                    }
                    "LayerElementUV" if self.uvs.len() < MAXIMUM_UV_SETS => {
                        self.uvs.push(Layer::read(element, "UV", 2, &counts)?)
                    }
                    "LayerElementColor" => {
                        if colour_sets == 0 {
                            self.colours = Some(Layer::read(element, "Colors", 4, &counts)?);
                        } else {
                            ledger.add(COLOUR_SETS_BEYOND_FIRST, 1)?;
                        }
                        colour_sets += 1;
                    }
                    "LayerElementMaterial" if self.materials.is_none() => {
                        self.read_materials(element)?
                    }
                    _ => {}
                }
            }
        }
        Ok(())
    }

    fn read_materials(&mut self, element: &FbxNode) -> Result<()> {
        let mapping = text(element.child("MappingInformationType")).unwrap_or("");
        let values = integers(element.child("Materials"), "Materials")?.unwrap_or_default();
        self.materials = Some(match mapping {
            "AllSame" if !values.is_empty() => values[..1].to_vec(),
            "ByPolygon" if values.len() == self.polygons.len() => values,
            _ => {
                return Err(invalid_data(format!(
                    "The material layer maps {} values {mapping}; the geometry has {} polygons.",
                    values.len(),
                    self.polygons.len()
                )))
            }
        });
        Ok(())
    }

    fn add_skin(
        &self,
        mesh: &mut Mesh,
        vertex_control_points: &[usize],
        ledger: &mut LossLedger,
    ) -> Result<()> {
        let skins = self
            .scene
            .children_of_kind(self.geometry, "Deformer", "Skin");
        let Some(skin) = skins.first() else {
            return Ok(());
        };
        let control_point_count = self.control_point_count();
        let mut influences: Vec<Vec<(usize, f32)>> = vec![Vec::new(); control_point_count];
        for cluster in self.scene.children_of_kind(skin, "Deformer", "Cluster") {
            let name = object_name(cluster);
            let indices = integers(cluster.child("Indexes"), "Indexes")?.unwrap_or_default();
            let weights = doubles(cluster.child("Weights"), "Weights")?.unwrap_or_default();
            // Assimp makes no bone of a cluster that weights nothing.
            if indices.is_empty() {
                continue;
            }
            if weights.len() != indices.len() {
                return Err(invalid_data(format!(
                    "Cluster '{name}' has {} indices and {} weights.",
                    indices.len(),
                    weights.len()
                )));
            }
            let bone = self
                .scene
                .children(cluster)
                .into_iter()
                .find(|child| child.name == "Model")
                .ok_or_else(|| invalid_data(format!("Cluster '{name}' names no bone.")))?;
            let transform = doubles(cluster.child("Transform"), "Transform")?
                .filter(|values| values.len() == 16)
                .ok_or_else(|| invalid_data(format!("Cluster '{name}' has no 4x4 Transform.")))?;
            // Measured: the bone offset is the cluster's Transform alone, without TransformLink.
            let bone_index = mesh.bones.len();
            let transform: Vec<f32> = transform.iter().map(|&value| value as f32).collect();
            mesh.bones.push(Bone {
                name: object_name(bone),
                bind_pose: mirrored_column_major(&transform, 0),
            });
            for (position, (&index, &weight)) in indices.iter().zip(&weights).enumerate() {
                if index < 0 || index as usize >= control_point_count {
                    return Err(invalid_data(format!(
                        "Cluster '{name}' weights vertex {index}; the geometry has {control_point_count}."
                    )));
                }
                if weight.is_nan() || weight == f64::NEG_INFINITY {
                    return Err(invalid_data(format!(
                        "Cluster '{name}' weight {position} is {}.",
                        number_words(weight)
                    )));
                }
                influences[index as usize].push((bone_index, weight as f32));
            }
        }
        if mesh.bones.is_empty() {
            return Ok(());
        }
        let mut bindings = Vec::with_capacity(vertex_control_points.len());
        for &control_point in vertex_control_points {
            let trimmed = influences[control_point].len() > SLOT_COUNT;
            if trimmed {
                ledger.add(BONE_INFLUENCES_OVER_4, 1)?;
            }
            bindings.push(engine_binding(
                &influences[control_point],
                trimmed && self.influence_trim == BoneInfluenceTrim::Renormalize,
                bindings.len(),
            )?);
        }
        mesh.bone_bindings = Some(bindings);
        Ok(())
    }

    // ModelImporter.ImportMesh makes every shape a blendshape "channel.shape" with one frame at 1.
    fn add_blend_shapes(&self, mesh: &mut Mesh, vertex_control_points: &[usize]) -> Result<()> {
        let mut taken = HashSet::new();
        for deformer in self
            .scene
            .children_of_kind(self.geometry, "Deformer", "BlendShape")
        {
            for channel in self
                .scene
                .children_of_kind(deformer, "Deformer", "BlendShapeChannel")
            {
                let shapes = self.scene.children_of_kind(channel, "Geometry", "Shape");
                if shapes.is_empty() {
                    continue;
                }
                if self.blend_shape_layout == FbxBlendShapeLayout::PerShapeAsImported {
                    for shape in &shapes {
                        let frame =
                            self.frame(shape, 1.0, vertex_control_points, mesh.normals.is_some())?;
                        let name = unique_name(
                            format!(
                                "{}.{}",
                                imported_shape_name(channel),
                                imported_shape_name(shape)
                            ),
                            &mut taken,
                        );
                        mesh.blend_shapes.push(BlendShape {
                            name,
                            storage: BlendShapeStorage::DENSE,
                            has_normals: frame.normal_deltas.is_some(),
                            has_tangents: false,
                            frames: vec![frame],
                        });
                    }
                    continue;
                }
                let full_weights =
                    doubles(channel.child("FullWeights"), "FullWeights")?.unwrap_or_default();
                if shapes.len() > 1 && full_weights.len() < shapes.len() {
                    return Err(invalid_data(format!(
                        "Blendshape channel '{}' has {} shapes and {} full weights.",
                        object_name(channel),
                        shapes.len(),
                        full_weights.len()
                    )));
                }
                let name = unique_name(object_name(channel), &mut taken);
                let mut frames = Vec::with_capacity(shapes.len());
                for (index, shape) in shapes.iter().enumerate() {
                    let weight = if shapes.len() == 1 {
                        1.0
                    } else {
                        (full_weights[index] / HUNDRED) as f32
                    };
                    frames.push(self.frame(
                        shape,
                        weight,
                        vertex_control_points,
                        mesh.normals.is_some(),
                    )?);
                }
                let has_normals = frames.iter().all(|frame| frame.normal_deltas.is_some());
                if !has_normals {
                    for frame in &mut frames {
                        frame.normal_deltas = None;
                    }
                }
                mesh.blend_shapes.push(BlendShape {
                    name,
                    storage: BlendShapeStorage::DENSE,
                    has_normals,
                    has_tangents: false,
                    frames,
                });
            }
        }
        Ok(())
    }

    fn frame(
        &self,
        shape: &FbxNode,
        weight: f32,
        vertex_control_points: &[usize],
        mesh_has_normals: bool,
    ) -> Result<BlendShapeFrame> {
        let name = object_name(shape);
        let indices = integers(shape.child("Indexes"), "Indexes")?.unwrap_or_default();
        let offsets = doubles(shape.child("Vertices"), "Vertices")?.unwrap_or_default();
        let normal_offsets = doubles(shape.child("Normals"), "Normals")?;
        if offsets.len() != indices.len() * 3
            || normal_offsets
                .as_ref()
                .is_some_and(|normals| normals.len() != indices.len() * 3)
        {
            return Err(invalid_data(format!(
                "Shape '{name}' has {} indices, {} vertex and {} normal components.",
                indices.len(),
                offsets.len(),
                normal_offsets.as_ref().map_or(0, Vec::len)
            )));
        }
        let control_point_count = self.control_point_count();
        let mut position_by_control_point = HashMap::new();
        let mut normal_by_control_point = HashMap::new();
        for (index, &control_point) in indices.iter().enumerate() {
            if control_point < 0 || control_point as usize >= control_point_count {
                return Err(invalid_data(format!(
                    "Shape '{name}' moves vertex {control_point}; the geometry has {control_point_count}."
                )));
            }
            position_by_control_point.insert(control_point as usize, mirrored(&offsets, index));
            if let Some(normals) = &normal_offsets {
                normal_by_control_point.insert(control_point as usize, mirrored(normals, index));
            }
        }
        let dense = |by_control_point: &HashMap<usize, Float3>| -> Vec<Float3> {
            vertex_control_points
                .iter()
                .map(|control_point| {
                    by_control_point
                        .get(control_point)
                        .copied()
                        .unwrap_or_default()
                })
                .collect()
        };
        Ok(BlendShapeFrame {
            weight,
            position_deltas: dense(&position_by_control_point),
            normal_deltas: (normal_offsets.is_some() && mesh_has_normals)
                .then(|| dense(&normal_by_control_point)),
            tangent_deltas: None,
            ranges: None,
        })
    }
}
