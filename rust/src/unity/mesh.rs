//! A Mesh document (class 43) with its vertex data and index buffer decoded and the rest as written.

use std::path::Path;

use super::documents::{UnityDocument, UnityFile};
use super::yaml::YamlNode;
use crate::error::{invalid_data, number_words, Result};

pub const MESH_CLASS_ID: i32 = 43;
pub const STREAM_ALIGNMENT: u64 = 16;
pub const FORMAT_FLOAT32: i32 = 0;
pub const FORMAT_FLOAT16: i32 = 1;
pub const FORMAT_UNORM8: i32 = 2;
pub const FORMAT_SNORM8: i32 = 3;
pub const FORMAT_UNORM16: i32 = 4;
pub const FORMAT_SNORM16: i32 = 5;
pub const FIRST_INTEGER_FORMAT: i32 = 6;

const CHANNEL_NAMES: [&str; 14] = [
    "position",
    "normal",
    "tangent",
    "color",
    "uv0",
    "uv1",
    "uv2",
    "uv3",
    "uv4",
    "uv5",
    "uv6",
    "uv7",
    "blend_weight",
    "blend_indices",
];

/// Three numbers kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshVector {
    pub x: String,
    pub y: String,
    pub z: String,
}

/// A bounding box as a center and half extents, kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshBox {
    pub center: UnityMeshVector,
    pub extent: UnityMeshVector,
}

/// A bone's bounding box as its smallest and largest corner, kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshRange {
    pub min: UnityMeshVector,
    pub max: UnityMeshVector,
}

/// A run of the index buffer drawn as one topology, kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshSubMesh {
    pub first_byte: String,
    pub index_count: String,
    pub topology: String,
    pub base_vertex: String,
    pub first_vertex: String,
    pub vertex_count: String,
    pub bounds: UnityMeshBox,
}

/// Where one vertex attribute sits in the vertex data, kept as written, unused when its dimension is 0.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshChannelLayout {
    pub stream: String,
    pub offset: String,
    pub format: String,
    pub dimension: String,
}

/// One used vertex attribute decoded to numbers: float32 values, or integers for the integer formats.
#[derive(Clone, Debug, PartialEq)]
pub struct UnityMeshChannel {
    pub name: &'static str,
    pub format: i32,
    pub dimension: i32,
    pub values: Vec<f64>,
}

/// One blend shape vertex: its delta, normal delta, tangent delta and the mesh vertex it moves.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshShapeVertex {
    pub vertex: UnityMeshVector,
    pub normal: UnityMeshVector,
    pub tangent: UnityMeshVector,
    pub index: String,
}

/// A frame's run of shape vertices.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshShape {
    pub first_vertex: String,
    pub vertex_count: String,
    pub has_normals: String,
    pub has_tangents: String,
}

/// A named blend shape and the frames it owns.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityMeshShapeChannel {
    pub name: String,
    pub name_hash: String,
    pub frame_index: String,
    pub frame_count: String,
}

#[derive(Clone, Debug, PartialEq)]
pub struct UnityMesh {
    pub name: String,
    pub serialized_version: String,
    pub compression: String,
    pub index_format: i32,
    pub vertex_count: i32,
    pub bounds: UnityMeshBox,
    pub sub_meshes: Vec<UnityMeshSubMesh>,
    pub indices: Vec<u32>,
    pub layout: Vec<UnityMeshChannelLayout>,
    pub channels: Vec<UnityMeshChannel>,
    pub shape_vertices: Vec<UnityMeshShapeVertex>,
    pub shapes: Vec<UnityMeshShape>,
    pub shape_channels: Vec<UnityMeshShapeChannel>,
    pub full_weights: Vec<String>,
    pub bind_poses: Vec<Vec<String>>,
    pub bones_bounds: Vec<UnityMeshRange>,
    pub bone_name_hashes: String,
    pub root_bone_name_hash: String,
}

impl UnityMesh {
    pub fn read_file(path: impl AsRef<Path>) -> Result<UnityMesh> {
        let path = path.as_ref();
        let source = path
            .file_name()
            .map_or_else(String::new, |name| name.to_string_lossy().into_owned());
        UnityMesh::read(&UnityFile::read_file(path)?, &source)
    }

    /// The one Mesh document of a file, such as a .asset.
    pub fn read(file: &UnityFile, source: &str) -> Result<UnityMesh> {
        let mut meshes = file
            .documents
            .iter()
            .filter(|document| document.class_id == MESH_CLASS_ID);
        let Some(first) = meshes.next() else {
            return Err(invalid_data(format!(
                "{source}: holds no Mesh document (class 43)."
            )));
        };
        let others = meshes.count();
        if others > 0 {
            return Err(invalid_data(format!(
                "{source}: holds {} Mesh documents, expected one.",
                others + 1
            )));
        }
        UnityMesh::from_document(first, source)
    }

    pub fn from_document(document: &UnityDocument, source: &str) -> Result<UnityMesh> {
        if document.stripped {
            return Err(invalid_data(format!(
                "{source}: the Mesh document is stripped, a stand-in for an object from a prefab source."
            )));
        }
        let fields = &document.fields;
        let compression = text(fields, "m_MeshCompression", source)?;
        if !matches!(compression.as_str(), "0" | "1" | "2" | "3") {
            return Err(invalid_data(format!(
                "{source}: m_MeshCompression is {compression}, expected 0 to 3."
            )));
        }
        let stream_place = format!("{source}: m_StreamData");
        if text(
            mapping(fields, "m_StreamData", source)?,
            "size",
            &stream_place,
        )? != "0"
        {
            return Err(invalid_data(format!(
                "{source}: the vertex data is stored in an external stream, which is not read yet."
            )));
        }
        let index_format = integer(fields, "m_IndexFormat", source)?;
        if index_format != 0 && index_format != 1 {
            return Err(invalid_data(format!(
                "{source}: m_IndexFormat is {index_format}, expected 0 or 1."
            )));
        }
        let vertex_data = mapping(fields, "m_VertexData", source)?;
        let vertex_place = format!("{source}: m_VertexData");
        let layout = items(vertex_data, "m_Channels", &vertex_place)?
            .iter()
            .enumerate()
            .map(|(index, channel)| {
                let place = format!("{source}: m_VertexData.m_Channels[{index}]");
                Ok(UnityMeshChannelLayout {
                    stream: text(channel, "stream", &place)?,
                    offset: text(channel, "offset", &place)?,
                    format: text(channel, "format", &place)?,
                    dimension: text(channel, "dimension", &place)?,
                })
            })
            .collect::<Result<Vec<_>>>()?;
        if layout.len() != CHANNEL_NAMES.len() {
            return Err(invalid_data(format!(
                "{source}: m_VertexData.m_Channels holds {} channels, expected {}.",
                layout.len(),
                CHANNEL_NAMES.len()
            )));
        }
        let sub_meshes = items(fields, "m_SubMeshes", source)?
            .iter()
            .enumerate()
            .map(|(index, item)| sub_mesh(item, &format!("{source}: m_SubMeshes[{index}]")))
            .collect::<Result<Vec<_>>>()?;
        let (vertex_count, indices, channels) = if compression == "0" {
            let vertex_count = integer(vertex_data, "m_VertexCount", &vertex_place)?;
            (
                vertex_count,
                decode_indices(
                    &text(fields, "m_IndexBuffer", source)?,
                    index_format,
                    &sub_meshes,
                    source,
                )?,
                decode_channels(vertex_data, &layout, vertex_count, source)?,
            )
        } else {
            decode_compressed(
                mapping(fields, "m_CompressedMesh", source)?,
                index_format,
                &sub_meshes,
                source,
            )?
        };
        let shapes_node = mapping(fields, "m_Shapes", source)?;
        let shapes_place = format!("{source}: m_Shapes");
        Ok(UnityMesh {
            name: text(fields, "m_Name", source)?,
            serialized_version: text(fields, "serializedVersion", source)?,
            compression,
            index_format,
            vertex_count,
            bounds: bounding_box(
                mapping(fields, "m_LocalAABB", source)?,
                "m_Center",
                "m_Extent",
                &format!("{source}: m_LocalAABB"),
            )?,
            indices,
            sub_meshes,
            channels,
            layout,
            shape_vertices: items(shapes_node, "vertices", &shapes_place)?
                .iter()
                .enumerate()
                .map(|(index, item)| {
                    let place = format!("{shapes_place}.vertices[{index}]");
                    Ok(UnityMeshShapeVertex {
                        vertex: vector(item, "vertex", &place)?,
                        normal: vector(item, "normal", &place)?,
                        tangent: vector(item, "tangent", &place)?,
                        index: text(item, "index", &place)?,
                    })
                })
                .collect::<Result<_>>()?,
            shapes: items(shapes_node, "shapes", &shapes_place)?
                .iter()
                .enumerate()
                .map(|(index, item)| {
                    let place = format!("{shapes_place}.shapes[{index}]");
                    Ok(UnityMeshShape {
                        first_vertex: text(item, "firstVertex", &place)?,
                        vertex_count: text(item, "vertexCount", &place)?,
                        has_normals: text(item, "hasNormals", &place)?,
                        has_tangents: text(item, "hasTangents", &place)?,
                    })
                })
                .collect::<Result<_>>()?,
            shape_channels: items(shapes_node, "channels", &shapes_place)?
                .iter()
                .enumerate()
                .map(|(index, item)| {
                    let place = format!("{shapes_place}.channels[{index}]");
                    Ok(UnityMeshShapeChannel {
                        name: text(item, "name", &place)?,
                        name_hash: text(item, "nameHash", &place)?,
                        frame_index: text(item, "frameIndex", &place)?,
                        frame_count: text(item, "frameCount", &place)?,
                    })
                })
                .collect::<Result<_>>()?,
            full_weights: scalars(shapes_node, "fullWeights", &shapes_place)?,
            bind_poses: items(fields, "m_BindPose", source)?
                .iter()
                .enumerate()
                .map(|(index, item)| {
                    let place = format!("{source}: m_BindPose[{index}]");
                    (0..16)
                        .map(|slot| text(item, &format!("e{}{}", slot / 4, slot % 4), &place))
                        .collect::<Result<Vec<_>>>()
                })
                .collect::<Result<_>>()?,
            bones_bounds: items(fields, "m_BonesAABB", source)?
                .iter()
                .enumerate()
                .map(|(index, item)| {
                    let place = format!("{source}: m_BonesAABB[{index}]");
                    Ok(UnityMeshRange {
                        min: vector(item, "m_Min", &place)?,
                        max: vector(item, "m_Max", &place)?,
                    })
                })
                .collect::<Result<_>>()?,
            bone_name_hashes: text(fields, "m_BoneNameHashes", source)?,
            root_bone_name_hash: text(fields, "m_RootBoneNameHash", source)?,
        })
    }
}

const FIRST_UV_PAIR: i32 = 5;

struct PackedBitVector {
    items: usize,
    bit_size: u32,
    start: f64,
    span: f64,
    data: Vec<u8>,
}

fn packed(compressed: &YamlNode, key: &str, ranged: bool, source: &str) -> Result<PackedBitVector> {
    let place = format!("{source}: m_CompressedMesh.{key}");
    let node = mapping(compressed, key, &format!("{source}: m_CompressedMesh"))?;
    let items = integer(node, "m_NumItems", &place)?;
    let bit_size = integer(node, "m_BitSize", &place)?;
    let data = hex_bytes(
        &text(node, "m_Data", &place)?,
        &format!("{key}.m_Data"),
        source,
    )?;
    if items < 0 || !(0..=32).contains(&bit_size) || (items > 0 && bit_size == 0) {
        return Err(invalid_data(format!(
            "{place}: {items} items of {bit_size} bits is not a packed bit vector."
        )));
    }
    let needed = (items as usize * bit_size as usize).div_ceil(8);
    if data.len() != needed {
        return Err(invalid_data(format!(
            "{place}: m_Data holds {} bytes, not the {needed} that {items} items of {bit_size} bits need.",
            data.len()
        )));
    }
    let (mut start, mut span) = (0.0, 0.0);
    if ranged {
        let number = |name: &str| -> Result<f64> {
            let value = number_text(&text(node, name, &place)?, &format!("{place}.{name}"))?;
            Ok(f64::from(value as f32))
        };
        start = number("m_Start")?;
        span = number("m_Range")?;
    }
    Ok(PackedBitVector {
        items: items as usize,
        bit_size: bit_size as u32,
        start,
        span,
        data,
    })
}

fn packed_integers(vector: &PackedBitVector) -> Vec<u64> {
    let mask = (1u64 << vector.bit_size) - 1;
    let mut values = Vec::with_capacity(vector.items);
    let (mut accumulator, mut held) = (0u64, 0u32);
    for next in &vector.data {
        accumulator |= u64::from(*next) << held;
        held += 8;
        while held >= vector.bit_size && values.len() < vector.items {
            values.push(accumulator & mask);
            accumulator >>= vector.bit_size;
            held -= vector.bit_size;
        }
    }
    values
}

fn packed_floats(vector: &PackedBitVector) -> Vec<f64> {
    let scale = 2f64.powi(vector.bit_size as i32) - 1.0;
    packed_integers(vector)
        .into_iter()
        .map(|raw| f64::from((vector.start + raw as f64 / scale * vector.span) as f32))
        .collect()
}

fn unit_third_axis(first: f64, second: f64, negative: bool) -> f64 {
    let squared = (1f32 - (first * first) as f32) - (second * second) as f32;
    let root = if squared > 0.0 {
        f64::from((f64::from(squared).sqrt()) as f32)
    } else {
        0.0
    };
    if negative {
        -root
    } else {
        root
    }
}

fn decode_compressed(
    compressed: &YamlNode,
    index_format: i32,
    sub_meshes: &[UnityMeshSubMesh],
    source: &str,
) -> Result<(i32, Vec<u32>, Vec<UnityMeshChannel>)> {
    let place = format!("{source}: m_CompressedMesh");
    for key in ["m_Weights", "m_BoneIndices"] {
        if packed(compressed, key, false, source)?.items > 0 {
            return Err(invalid_data(format!(
                "{place}.{key} is not empty, and compressed skin weights are not read yet."
            )));
        }
    }
    if compressed.get("m_Colors").is_some()
        && packed(compressed, "m_Colors", false, source)?.items > 0
    {
        return Err(invalid_data(format!(
            "{place}.m_Colors is not empty, and the byte-packed vertex colors are not read yet."
        )));
    }
    let positions = packed_floats(&packed(compressed, "m_Vertices", true, source)?);
    if !positions.len().is_multiple_of(3) {
        return Err(invalid_data(format!(
            "{place}.m_Vertices holds {} items, not a multiple of 3.",
            positions.len()
        )));
    }
    let vertex_count = positions.len() / 3;
    let mut decoded = vec![UnityMeshChannel {
        name: "position",
        format: FORMAT_FLOAT32,
        dimension: 3,
        values: positions,
    }];
    let normals = packed(compressed, "m_Normals", true, source)?;
    if normals.items > 0 {
        let signs = packed_integers(&packed(compressed, "m_NormalSigns", false, source)?);
        if signs.len() != vertex_count || normals.items != vertex_count * 2 {
            return Err(invalid_data(format!(
                "{place}.m_Normals holds {} items and m_NormalSigns {} for {vertex_count} vertices.",
                normals.items,
                signs.len()
            )));
        }
        let axes = packed_floats(&normals);
        let mut values = Vec::with_capacity(vertex_count * 3);
        for vertex in 0..vertex_count {
            let (first, second) = (axes[vertex * 2], axes[vertex * 2 + 1]);
            values.extend([
                first,
                second,
                unit_third_axis(first, second, signs[vertex] == 0),
            ]);
        }
        decoded.push(UnityMeshChannel {
            name: "normal",
            format: FORMAT_FLOAT32,
            dimension: 3,
            values,
        });
    }
    let tangents = packed(compressed, "m_Tangents", true, source)?;
    if tangents.items > 0 {
        let signs = packed_integers(&packed(compressed, "m_TangentSigns", false, source)?);
        if signs.len() != vertex_count * 2 || tangents.items != vertex_count * 2 {
            return Err(invalid_data(format!(
                "{place}.m_Tangents holds {} items and m_TangentSigns {} for {vertex_count} vertices, expected two each.",
                tangents.items,
                signs.len()
            )));
        }
        let axes = packed_floats(&tangents);
        let mut values = Vec::with_capacity(vertex_count * 4);
        for vertex in 0..vertex_count {
            let (first, second) = (axes[vertex * 2], axes[vertex * 2 + 1]);
            values.extend([
                first,
                second,
                unit_third_axis(first, second, signs[vertex * 2] == 0),
                if signs[vertex * 2 + 1] == 0 {
                    -1.0
                } else {
                    1.0
                },
            ]);
        }
        decoded.push(UnityMeshChannel {
            name: "tangent",
            format: FORMAT_FLOAT32,
            dimension: 4,
            values,
        });
    }
    let colors = packed(compressed, "m_FloatColors", true, source)?;
    if colors.items > 0 {
        if colors.items != vertex_count * 4 {
            return Err(invalid_data(format!(
                "{place}.m_FloatColors holds {} items for {vertex_count} vertices, expected four each.",
                colors.items
            )));
        }
        let channels = packed_floats(&colors);
        if let Some(bad) = channels.iter().position(|value| !value.is_finite()) {
            return Err(invalid_data(format!(
                "{place}.m_FloatColors item {bad} is {}; a colour must be finite.",
                number_words(channels[bad])
            )));
        }
        decoded.push(UnityMeshChannel {
            name: "color",
            format: FORMAT_FLOAT32,
            dimension: 4,
            values: channels
                .into_iter()
                .map(|value| {
                    f64::from((((value * 255.0 + 0.5).floor()).clamp(0.0, 255.0) / 255.0) as f32)
                })
                .collect(),
        });
    }
    let uv = packed(compressed, "m_UV", true, source)?;
    let uv_info = integer(compressed, "m_UVInfo", &place)?;
    if uv.items > 0 {
        if uv_info != FIRST_UV_PAIR || uv.items != vertex_count * 2 {
            return Err(invalid_data(format!(
                "{place}: m_UVInfo {uv_info} with {} UV items for {vertex_count} vertices is not one two-dimensional uv0, the only form read.",
                uv.items
            )));
        }
        decoded.push(UnityMeshChannel {
            name: "uv0",
            format: FORMAT_FLOAT32,
            dimension: 2,
            values: packed_floats(&uv),
        });
    } else if uv_info != 0 {
        return Err(invalid_data(format!(
            "{place}: m_UVInfo is {uv_info} with no UV items."
        )));
    }
    let indices = packed_integers(&packed(compressed, "m_Triangles", false, source)?);
    if indices.iter().any(|index| *index >= vertex_count as u64) {
        return Err(invalid_data(format!(
            "{place}.m_Triangles names a vertex past the {vertex_count} the mesh holds."
        )));
    }
    let width: i64 = if index_format == 0 { 2 } else { 4 };
    for (index, sub) in sub_meshes.iter().enumerate() {
        let sub_place = format!("{source}: m_SubMeshes[{index}]");
        let length = indices.len() as i64 * width;
        require_reach(
            sub,
            width,
            length,
            &sub_place,
            "m_CompressedMesh.m_Triangles",
        )?;
    }
    Ok((
        vertex_count as i32,
        indices.into_iter().map(|index| index as u32).collect(),
        decoded,
    ))
}

fn text(scope: &YamlNode, key: &str, place: &str) -> Result<String> {
    match scope.get(key) {
        None => Err(invalid_data(format!("{place} has no {key}."))),
        Some(YamlNode::Sequence(items)) if items.is_empty() => Ok(String::new()),
        Some(YamlNode::Scalar(value)) => Ok(value.clone()),
        Some(_) => Err(invalid_data(format!("{place}.{key} is not a scalar."))),
    }
}

fn integer(scope: &YamlNode, key: &str, place: &str) -> Result<i32> {
    int32(&text(scope, key, place)?, &format!("{place}.{key}"))
}

pub(crate) fn whole(value: &str, path: &str) -> Result<i64> {
    value
        .parse::<i64>()
        .map_err(|_| invalid_data(format!("{path} is not an integer in range: '{value}'.")))
}

pub(crate) fn int32(value: &str, path: &str) -> Result<i32> {
    value
        .parse::<i32>()
        .map_err(|_| invalid_data(format!("{path} is not an integer in range: '{value}'.")))
}

// The double a float32 is rounded from: ASCII digits, and Infinity or NaN spelt out.
pub(crate) fn number_text(text: &str, path: &str) -> Result<f64> {
    let body = text.strip_prefix(['+', '-']).unwrap_or(text);
    let spelt = text == "NaN" || body == "Infinity";
    let digits = body.starts_with(|first: char| first.is_ascii_digit() || first == '.')
        && body.bytes().all(|byte| b"0123456789.eE+-".contains(&byte));
    let parsed = (spelt || digits)
        .then(|| text.parse::<f64>().ok())
        .flatten();
    let Some(value) = parsed else {
        return Err(invalid_data(format!("{path} is '{text}', not a number.")));
    };
    if (value as f32).is_infinite() && body != "Infinity" {
        return Err(invalid_data(format!(
            "{path} is '{text}', which does not fit a 32-bit float."
        )));
    }
    Ok(value)
}

// Divides rather than multiplies, so no count can wrap past the check.
fn require_reach(
    sub: &UnityMeshSubMesh,
    width: i64,
    length: i64,
    place: &str,
    buffer: &str,
) -> Result<()> {
    let first_byte = whole(&sub.first_byte, &format!("{place}.firstByte"))?;
    let index_count = whole(&sub.index_count, &format!("{place}.indexCount"))?;
    if first_byte < 0
        || index_count < 0
        || first_byte > length
        || index_count > (length - first_byte) / width
    {
        return Err(invalid_data(format!(
            "{place} reaches past {buffer}: firstByte {first_byte}, indexCount {index_count}."
        )));
    }
    Ok(())
}

fn mapping<'a>(scope: &'a YamlNode, key: &str, place: &str) -> Result<&'a YamlNode> {
    match scope.get(key) {
        Some(node @ YamlNode::Mapping(_)) => Ok(node),
        _ => Err(invalid_data(format!("{place}.{key} is not a mapping."))),
    }
}

fn items<'a>(scope: &'a YamlNode, key: &str, place: &str) -> Result<&'a [YamlNode]> {
    match scope.get(key) {
        None => Err(invalid_data(format!("{place} has no {key}."))),
        Some(YamlNode::Scalar(value)) if value.is_empty() => Ok(&[]),
        Some(YamlNode::Sequence(items))
            if items
                .iter()
                .all(|item| matches!(item, YamlNode::Mapping(_))) =>
        {
            Ok(items)
        }
        Some(_) => Err(invalid_data(format!(
            "{place}.{key} is not a list of mappings."
        ))),
    }
}

fn scalars(scope: &YamlNode, key: &str, place: &str) -> Result<Vec<String>> {
    match scope.get(key) {
        None => Err(invalid_data(format!("{place} has no {key}."))),
        Some(YamlNode::Scalar(value)) if value.is_empty() => Ok(Vec::new()),
        Some(YamlNode::Sequence(items))
            if items.iter().all(|item| matches!(item, YamlNode::Scalar(_))) =>
        {
            Ok(items
                .iter()
                .filter_map(|item| item.text().map(str::to_owned))
                .collect())
        }
        Some(_) => Err(invalid_data(format!(
            "{place}.{key} is not a list of scalars."
        ))),
    }
}

fn vector(scope: &YamlNode, key: &str, place: &str) -> Result<UnityMeshVector> {
    let node = mapping(scope, key, place)?;
    let inner = format!("{place}.{key}");
    Ok(UnityMeshVector {
        x: text(node, "x", &inner)?,
        y: text(node, "y", &inner)?,
        z: text(node, "z", &inner)?,
    })
}

fn bounding_box(
    scope: &YamlNode,
    center_key: &str,
    extent_key: &str,
    place: &str,
) -> Result<UnityMeshBox> {
    Ok(UnityMeshBox {
        center: vector(scope, center_key, place)?,
        extent: vector(scope, extent_key, place)?,
    })
}

fn sub_mesh(item: &YamlNode, place: &str) -> Result<UnityMeshSubMesh> {
    Ok(UnityMeshSubMesh {
        first_byte: text(item, "firstByte", place)?,
        index_count: text(item, "indexCount", place)?,
        topology: text(item, "topology", place)?,
        base_vertex: text(item, "baseVertex", place)?,
        first_vertex: text(item, "firstVertex", place)?,
        vertex_count: text(item, "vertexCount", place)?,
        bounds: bounding_box(
            mapping(item, "localAABB", place)?,
            "m_Center",
            "m_Extent",
            &format!("{place}.localAABB"),
        )?,
    })
}

fn hex_bytes(value: &str, key: &str, source: &str) -> Result<Vec<u8>> {
    let not_hex = || invalid_data(format!("{source}: {key} is not hexadecimal."));
    if !value.len().is_multiple_of(2) || !value.is_ascii() {
        return Err(not_hex());
    }
    (0..value.len() / 2)
        .map(|index| {
            u8::from_str_radix(&value[index * 2..index * 2 + 2], 16).map_err(|_| not_hex())
        })
        .collect()
}

fn decode_indices(
    value: &str,
    index_format: i32,
    sub_meshes: &[UnityMeshSubMesh],
    source: &str,
) -> Result<Vec<u32>> {
    let data = hex_bytes(value, "m_IndexBuffer", source)?;
    let width: usize = if index_format == 0 { 2 } else { 4 };
    if !data.len().is_multiple_of(width) {
        return Err(invalid_data(format!(
            "{source}: m_IndexBuffer holds {} bytes, not a multiple of {width}.",
            data.len()
        )));
    }
    for (index, sub) in sub_meshes.iter().enumerate() {
        let place = format!("{source}: m_SubMeshes[{index}]");
        require_reach(
            sub,
            width as i64,
            data.len() as i64,
            &place,
            "m_IndexBuffer",
        )?;
    }
    Ok(data
        .chunks_exact(width)
        .map(|chunk| {
            if width == 2 {
                u32::from(u16::from_le_bytes([chunk[0], chunk[1]]))
            } else {
                u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]])
            }
        })
        .collect())
}

fn format_size(format: i32) -> usize {
    match format {
        0 | 10 | 11 => 4,
        1 | 4 | 5 | 8 | 9 => 2,
        2 | 3 | 6 | 7 => 1,
        _ => 0,
    }
}

fn half_to_f64(bits: u16) -> f64 {
    let sign = if bits & 0x8000 != 0 { -1.0 } else { 1.0 };
    let exponent = i32::from((bits >> 10) & 0x1F);
    let fraction = f64::from(bits & 0x3FF);
    sign * match exponent {
        0 => fraction * 2f64.powi(-24),
        31 if fraction == 0.0 => f64::INFINITY,
        31 => f64::NAN,
        _ => (1.0 + fraction / 1024.0) * 2f64.powi(exponent - 15),
    }
}

fn normalized(value: f64, divisor: f64) -> f64 {
    f64::from((value / divisor) as f32)
}

fn decode_component(data: &[u8], at: usize, format: i32) -> f64 {
    let two = || [data[at], data[at + 1]];
    let four = || [data[at], data[at + 1], data[at + 2], data[at + 3]];
    match format {
        FORMAT_FLOAT32 => f64::from(f32::from_le_bytes(four())),
        FORMAT_FLOAT16 => half_to_f64(u16::from_le_bytes(two())),
        FORMAT_UNORM8 => normalized(f64::from(data[at]), 255.0),
        FORMAT_SNORM8 => normalized(f64::from(data[at] as i8), 127.0),
        FORMAT_UNORM16 => normalized(f64::from(u16::from_le_bytes(two())), 65535.0),
        FORMAT_SNORM16 => normalized(f64::from(i16::from_le_bytes(two())), 32767.0),
        6 => f64::from(data[at]),
        7 => f64::from(data[at] as i8),
        8 => f64::from(u16::from_le_bytes(two())),
        9 => f64::from(i16::from_le_bytes(two())),
        10 => f64::from(u32::from_le_bytes(four())),
        _ => f64::from(i32::from_le_bytes(four())),
    }
}

fn decode_channels(
    vertex_data: &YamlNode,
    layout: &[UnityMeshChannelLayout],
    vertex_count: i32,
    source: &str,
) -> Result<Vec<UnityMeshChannel>> {
    let place = format!("{source}: m_VertexData");
    let data = hex_bytes(
        &text(vertex_data, "_typelessdata", &place)?,
        "_typelessdata",
        &place,
    )?;
    if data.len() as i64 != i64::from(integer(vertex_data, "m_DataSize", &place)?) {
        return Err(invalid_data(format!(
            "{place}._typelessdata holds {} bytes, not m_DataSize.",
            data.len()
        )));
    }
    let count = usize::try_from(vertex_count).map_err(|_| {
        invalid_data(format!(
            "{place}.m_VertexCount is negative: {vertex_count}."
        ))
    })?;
    let mut used = Vec::new();
    for (slot, channel) in layout.iter().enumerate() {
        let channel_place = format!("{place}.m_Channels[{slot}]");
        let stream = int32(&channel.stream, &format!("{channel_place}.stream"))?;
        let offset = int32(&channel.offset, &format!("{channel_place}.offset"))?;
        let format = int32(&channel.format, &format!("{channel_place}.format"))?;
        let dimension = int32(&channel.dimension, &format!("{channel_place}.dimension"))?;
        if dimension == 0 {
            continue;
        }
        let (Ok(stream), Ok(offset)) = (usize::try_from(stream), usize::try_from(offset)) else {
            return Err(invalid_data(format!(
                "{channel_place} has stream {stream} and offset {offset}, expected 0 or more."
            )));
        };
        if !(1..=4).contains(&dimension) {
            return Err(invalid_data(format!(
                "{place}: the {} channel has dimension {dimension}, expected 1 to 4.",
                CHANNEL_NAMES[slot]
            )));
        }
        if format_size(format) == 0 {
            return Err(invalid_data(format!(
                "{place}: the {} channel uses vertex format {format}, which is not a known format.",
                CHANNEL_NAMES[slot]
            )));
        }
        used.push((slot, stream, offset, format, dimension as usize));
    }
    let mut strides = std::collections::BTreeMap::new();
    for &(_, stream, offset, format, dimension) in &used {
        let end = offset + format_size(format) * dimension;
        let stride = strides.entry(stream).or_insert(0);
        *stride = (*stride).max(end);
    }
    let mut starts = std::collections::BTreeMap::new();
    let mut position: u64 = 0;
    for (&stream, &stride) in &strides {
        position = position.div_ceil(STREAM_ALIGNMENT) * STREAM_ALIGNMENT;
        starts.insert(stream, position as usize);
        position += stride as u64 * count as u64;
    }
    if position != data.len() as u64 {
        return Err(invalid_data(format!(
            "{place}: its streams need {position} bytes, but _typelessdata holds {}.",
            data.len()
        )));
    }
    Ok(used
        .into_iter()
        .map(|(slot, stream, offset, format, dimension)| {
            let size = format_size(format);
            let mut values = Vec::with_capacity(count * dimension);
            for vertex in 0..count {
                for component in 0..dimension {
                    let at =
                        starts[&stream] + vertex * strides[&stream] + offset + component * size;
                    values.push(decode_component(&data, at, format));
                }
            }
            UnityMeshChannel {
                name: CHANNEL_NAMES[slot],
                format,
                dimension: dimension as i32,
                values,
            }
        })
        .collect())
}
