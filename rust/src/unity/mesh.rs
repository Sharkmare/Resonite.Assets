//! A Mesh document (class 43) with its vertex data and index buffer decoded and the rest as written.

use std::path::Path;

use super::documents::{UnityDocument, UnityFile};
use super::yaml::YamlNode;
use crate::error::{invalid_data, Result};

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
        if compression != "0" {
            return Err(invalid_data(format!(
                "{source}: m_MeshCompression is {compression}, and compressed meshes are not read yet."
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
        let vertex_count = integer(vertex_data, "m_VertexCount", &vertex_place)?;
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
        let shapes_node = mapping(fields, "m_Shapes", source)?;
        let shapes_place = format!("{source}: m_Shapes");
        Ok(UnityMesh {
            name: text(fields, "m_Name", source)?,
            serialized_version: text(fields, "serializedVersion", source)?,
            index_format,
            vertex_count,
            bounds: bounding_box(
                mapping(fields, "m_LocalAABB", source)?,
                "m_Center",
                "m_Extent",
                &format!("{source}: m_LocalAABB"),
            )?,
            indices: decode_indices(
                &text(fields, "m_IndexBuffer", source)?,
                index_format,
                &sub_meshes,
                source,
            )?,
            sub_meshes,
            channels: decode_channels(vertex_data, &layout, vertex_count, source)?,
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

fn text(scope: &YamlNode, key: &str, place: &str) -> Result<String> {
    match scope.get(key) {
        None => Err(invalid_data(format!("{place} has no {key}."))),
        Some(YamlNode::Sequence(items)) if items.is_empty() => Ok(String::new()),
        Some(YamlNode::Scalar(value)) => Ok(value.clone()),
        Some(_) => Err(invalid_data(format!("{place}.{key} is not a scalar."))),
    }
}

fn integer(scope: &YamlNode, key: &str, place: &str) -> Result<i32> {
    text(scope, key, place)?
        .parse::<i32>()
        .map_err(|_| invalid_data(format!("{place}.{key} is not an integer.")))
}

fn whole(value: &str, place: &str) -> Result<i64> {
    value
        .parse::<i64>()
        .map_err(|_| invalid_data(format!("{place} is not an integer.")))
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
        let first_byte = whole(&sub.first_byte, &place)?;
        let index_count = whole(&sub.index_count, &place)?;
        if first_byte < 0
            || index_count < 0
            || first_byte + index_count * width as i64 > data.len() as i64
        {
            return Err(invalid_data(format!("{place} reaches past m_IndexBuffer.")));
        }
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
    let count = usize::try_from(vertex_count)
        .map_err(|_| invalid_data(format!("{place}.m_VertexCount is negative.")))?;
    let mut used = Vec::new();
    for (slot, channel) in layout.iter().enumerate() {
        let channel_place = format!("{place}.m_Channels[{slot}]");
        let stream = whole(&channel.stream, &channel_place)? as usize;
        let offset = whole(&channel.offset, &channel_place)? as usize;
        let format = whole(&channel.format, &channel_place)? as i32;
        let dimension = whole(&channel.dimension, &channel_place)? as i32;
        if dimension == 0 {
            continue;
        }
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
