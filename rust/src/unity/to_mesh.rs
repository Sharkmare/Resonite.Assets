//! A Unity mesh as the library Mesh, refusing by name what the library cannot hold.

use std::collections::HashMap;

use crate::error::{invalid_argument, invalid_data, Result};
use crate::meshes::{
    BlendShape, BlendShapeFrame, BlendShapeStorage, Bone, BoneBinding, ColorProfile, Mesh,
    SparseRange, Submesh, SubmeshTopology, UvChannel,
};
use crate::unity::mesh::{int32, number_text, whole};
use crate::unity::mesh::{UnityMesh, UnityMeshChannel, UnityMeshShape, UnityMeshVector};
use crate::values::{Color, Float3, Float4, Float4x4};

pub const TRIANGLES_TOPOLOGY: i64 = 0;
pub const POINTS_TOPOLOGY: i64 = 5;
pub const MAXIMUM_UV_CHANNELS: usize = 8;
pub const FULL_WEIGHTS_PER_UNIT: f64 = 100.0;
const BONE_SLOTS: usize = 4;

#[derive(Clone, Debug)]
pub struct UnityMeshOptions {
    /// One name per bind pose, in bind pose order, since a Unity mesh keeps only hashes of its bone names.
    pub bone_names: Option<Vec<String>>,
    pub vertex_colour_profile: ColorProfile,
}

impl Default for UnityMeshOptions {
    fn default() -> Self {
        Self {
            bone_names: None,
            vertex_colour_profile: ColorProfile::Linear,
        }
    }
}

pub fn convert(unity_mesh: &UnityMesh, options: &UnityMeshOptions) -> Result<Mesh> {
    if !matches!(
        options.vertex_colour_profile,
        ColorProfile::Linear | ColorProfile::SRgb
    ) {
        return Err(invalid_argument(format!(
            "Vertex colours are stored as Linear or sRGB, not {}.",
            options.vertex_colour_profile.name()
        )));
    }
    let place = format!("Unity mesh '{}'", unity_mesh.name);
    let channels: HashMap<&str, &UnityMeshChannel> = unity_mesh
        .channels
        .iter()
        .map(|channel| (channel.name, channel))
        .collect();
    let position = channels
        .get("position")
        .ok_or_else(|| invalid_data(format!("{place} has no position channel.")))?;
    let mut mesh = Mesh {
        positions: triples(position, &place)?,
        color_profile: options.vertex_colour_profile,
        ..Mesh::default()
    };
    if let Some(normal) = channels.get("normal") {
        mesh.normals = Some(triples(normal, &place)?);
    }
    if let Some(tangent) = channels.get("tangent") {
        mesh.tangents = Some(quads(tangent, &place, |q| {
            Float4::new(q[0], q[1], q[2], q[3])
        })?);
    }
    if let Some(color) = channels.get("color") {
        mesh.colors = Some(quads(color, &place, |q| {
            Color::new(q[0], q[1], q[2], q[3])
        })?);
    }
    add_uv_channels(&mut mesh, &channels, &place)?;
    add_bones(&mut mesh, unity_mesh, &channels, options, &place)?;
    add_submeshes(&mut mesh, unity_mesh, &place)?;
    add_blend_shapes(&mut mesh, unity_mesh, &place)?;
    mesh.validate()?;
    Ok(mesh)
}

fn triples(channel: &UnityMeshChannel, place: &str) -> Result<Vec<Float3>> {
    expect_dimension(channel, 3, place)?;
    Ok(channel
        .values
        .as_chunks::<3>()
        .0
        .iter()
        .map(|v| Float3::new(v[0] as f32, v[1] as f32, v[2] as f32))
        .collect())
}

fn quads<T>(
    channel: &UnityMeshChannel,
    place: &str,
    make: impl Fn([f32; 4]) -> T,
) -> Result<Vec<T>> {
    expect_dimension(channel, 4, place)?;
    Ok(channel
        .values
        .as_chunks::<4>()
        .0
        .iter()
        .map(|v| make([v[0] as f32, v[1] as f32, v[2] as f32, v[3] as f32]))
        .collect())
}

fn expect_dimension(channel: &UnityMeshChannel, dimension: i32, place: &str) -> Result<()> {
    if channel.dimension == dimension {
        return Ok(());
    }
    Err(invalid_data(format!(
        "{place}: the {} channel has dimension {}, expected {dimension}.",
        channel.name, channel.dimension
    )))
}

fn add_uv_channels(
    mesh: &mut Mesh,
    channels: &HashMap<&str, &UnityMeshChannel>,
    place: &str,
) -> Result<()> {
    let count = (0..MAXIMUM_UV_CHANNELS)
        .rev()
        .find(|slot| channels.contains_key(format!("uv{slot}").as_str()))
        .map_or(0, |slot| slot + 1);
    for slot in 0..count {
        let Some(uv) = channels.get(format!("uv{slot}").as_str()) else {
            mesh.uv_channels.push(UvChannel::default());
            continue;
        };
        if !(2..=4).contains(&uv.dimension) {
            return Err(invalid_data(format!(
                "{place}: the uv{slot} channel has dimension {}, and only 2 to 4 are stored.",
                uv.dimension
            )));
        }
        mesh.uv_channels.push(UvChannel {
            dimension: uv.dimension as u8,
            values: uv.values.iter().map(|value| *value as f32).collect(),
        });
    }
    Ok(())
}

fn add_bones(
    mesh: &mut Mesh,
    unity_mesh: &UnityMesh,
    channels: &HashMap<&str, &UnityMeshChannel>,
    options: &UnityMeshOptions,
    place: &str,
) -> Result<()> {
    let bind_pose_count = unity_mesh.bind_poses.len();
    let names = options.bone_names.as_deref();
    if bind_pose_count == 0 {
        if let Some(names) = names.filter(|names| !names.is_empty()) {
            return Err(invalid_data(format!(
                "{place} has no bind poses, but {} bone names were given.",
                names.len()
            )));
        }
    } else {
        let Some(names) = names else {
            return Err(invalid_data(format!("{place} has {bind_pose_count} bind poses and keeps only hashes of its bone names, so the bone names are needed.")));
        };
        if names.len() != bind_pose_count {
            return Err(invalid_data(format!(
                "{place} has {bind_pose_count} bind poses, but {} bone names were given.",
                names.len()
            )));
        }
        for (bone, (name, pose)) in names.iter().zip(&unity_mesh.bind_poses).enumerate() {
            let p: Vec<f32> = pose
                .iter()
                .enumerate()
                .map(|(entry, text)| {
                    let path = format!("{place}: m_BindPose[{bone}].e{}{}", entry / 4, entry % 4);
                    number(text, &path)
                })
                .collect::<Result<_>>()?;
            mesh.bones.push(Bone {
                name: name.clone(),
                bind_pose: Float4x4::new(
                    p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7], p[8], p[9], p[10], p[11],
                    p[12], p[13], p[14], p[15],
                ),
            });
        }
    }
    let weights = channels.get("blend_weight");
    let indices = channels.get("blend_indices");
    let (Some(weights), Some(indices)) = (weights, indices) else {
        if weights.is_some() || indices.is_some() {
            return Err(invalid_data(format!(
                "{place} has only one of the blend_weight and blend_indices channels."
            )));
        }
        return Ok(());
    };
    if weights.dimension != BONE_SLOTS as i32 || indices.dimension != BONE_SLOTS as i32 {
        return Err(invalid_data(format!(
            "{place}: the blend_weight and blend_indices channels need dimension 4, not {} and {}.",
            weights.dimension, indices.dimension
        )));
    }
    let mut bindings = Vec::with_capacity(mesh.vertex_count());
    for vertex in 0..mesh.vertex_count() {
        let mut bones = [0i32; BONE_SLOTS];
        let mut slot_weights = [0f32; BONE_SLOTS];
        for slot in 0..BONE_SLOTS {
            let raw = indices.values[vertex * BONE_SLOTS + slot];
            if raw != raw.floor() || raw < 0.0 || raw >= bind_pose_count as f64 {
                return Err(invalid_data(format!("{place}: vertex {vertex} names bone {raw}, but the mesh has {bind_pose_count} bind poses.")));
            }
            bones[slot] = raw as i32;
            slot_weights[slot] = weights.values[vertex * BONE_SLOTS + slot] as f32;
        }
        bindings.push(BoneBinding {
            bone_indices: bones,
            weights: slot_weights,
        });
    }
    mesh.bone_bindings = Some(bindings);
    Ok(())
}

fn number(text: &str, path: &str) -> Result<f32> {
    number_text(text, path).map(|value| value as f32)
}

fn bounded(text: &str, path: &str, minimum: i64, maximum: i64) -> Result<i64> {
    let value = whole(text, path)?;
    if (minimum..=maximum).contains(&value) {
        return Ok(value);
    }
    Err(invalid_data(format!(
        "{path} is not an integer in range: '{text}'."
    )))
}

fn add_submeshes(mesh: &mut Mesh, unity_mesh: &UnityMesh, place: &str) -> Result<()> {
    let width: i64 = if unity_mesh.index_format == 0 { 2 } else { 4 };
    for (position, sub_mesh) in unity_mesh.sub_meshes.iter().enumerate() {
        let sub_place = format!("{place}: m_SubMeshes[{position}]");
        let topology = match whole(&sub_mesh.topology, &format!("{sub_place}.topology"))? {
            TRIANGLES_TOPOLOGY => SubmeshTopology::Triangles,
            POINTS_TOPOLOGY => SubmeshTopology::Points,
            other => {
                return Err(invalid_data(format!(
                "{sub_place} has topology {other}, and only triangles (0) and points (5) are read."
            )))
            }
        };
        let first_byte = whole(&sub_mesh.first_byte, &format!("{sub_place}.firstByte"))?;
        if first_byte % width != 0 {
            return Err(invalid_data(format!(
                "{sub_place}: firstByte {first_byte} is not a multiple of the index width {width}."
            )));
        }
        let first = (first_byte / width) as usize;
        let count = bounded(
            &sub_mesh.index_count,
            &format!("{sub_place}.indexCount"),
            0,
            i32::MAX.into(),
        )? as usize;
        let base_vertex = bounded(
            &sub_mesh.base_vertex,
            &format!("{sub_place}.baseVertex"),
            i32::MIN.into(),
            u32::MAX.into(),
        )?;
        let mut indices = Vec::with_capacity(count);
        for at in 0..count {
            let vertex = i64::from(unity_mesh.indices[first + at]) + base_vertex;
            if vertex < 0 || vertex >= mesh.vertex_count() as i64 {
                return Err(invalid_data(format!(
                    "{sub_place}: index {at} reaches vertex {vertex}, but the mesh has {}.",
                    mesh.vertex_count()
                )));
            }
            indices.push(vertex as i32);
        }
        mesh.submeshes.push(Some(Submesh { topology, indices }));
    }
    Ok(())
}

fn vector(value: &UnityMeshVector, path: &str) -> Result<Float3> {
    Ok(Float3::new(
        number(&value.x, &format!("{path}.x"))?,
        number(&value.y, &format!("{path}.y"))?,
        number(&value.z, &format!("{path}.z"))?,
    ))
}

fn add_blend_shapes(mesh: &mut Mesh, unity_mesh: &UnityMesh, place: &str) -> Result<()> {
    for (slot, channel) in unity_mesh.shape_channels.iter().enumerate() {
        let channel_path = format!("{place}: m_Shapes.channels[{slot}]");
        let frame_index = i64::from(int32(
            &channel.frame_index,
            &format!("{channel_path}.frameIndex"),
        )?);
        let frame_count = i64::from(int32(
            &channel.frame_count,
            &format!("{channel_path}.frameCount"),
        )?);
        let shape_place = format!("{place}: blend shape '{}'", channel.name);
        let end = frame_index + frame_count;
        if frame_index < 0
            || frame_count < 0
            || end > unity_mesh.shapes.len() as i64
            || end > unity_mesh.full_weights.len() as i64
        {
            return Err(invalid_data(format!(
                "{shape_place} names frames past the {} the mesh holds: frameIndex {frame_index}, frameCount {frame_count}.",
                unity_mesh.shapes.len()
            )));
        }
        let mut shape = BlendShape {
            name: channel.name.clone(),
            storage: BlendShapeStorage::SPARSE,
            ..BlendShape::default()
        };
        for frame in 0..frame_count {
            let source = &unity_mesh.shapes[(frame_index + frame) as usize];
            let has_normals = source.has_normals == "1";
            let has_tangents = source.has_tangents == "1";
            if frame == 0 {
                shape.has_normals = has_normals;
                shape.has_tangents = has_tangents;
            } else if has_normals != shape.has_normals || has_tangents != shape.has_tangents {
                return Err(invalid_data(format!(
                    "{shape_place}: its frames differ in having normals or tangents."
                )));
            }
            let position = (frame_index + frame) as usize;
            let full_weight = number_text(
                &unity_mesh.full_weights[position],
                &format!("{place}: m_Shapes.fullWeights[{position}]"),
            )?;
            shape.frames.push(build_frame(
                unity_mesh,
                source,
                (full_weight / FULL_WEIGHTS_PER_UNIT) as f32,
                mesh.vertex_count(),
                &shape_place,
                (place, position),
            )?);
        }
        mesh.blend_shapes.push(shape);
    }
    Ok(())
}

fn build_frame(
    unity_mesh: &UnityMesh,
    source: &UnityMeshShape,
    weight: f32,
    vertex_count: usize,
    place: &str,
    (mesh, number): (&str, usize),
) -> Result<BlendShapeFrame> {
    let shape_path = format!("{mesh}: m_Shapes.shapes[{number}]");
    let first = i64::from(int32(
        &source.first_vertex,
        &format!("{shape_path}.firstVertex"),
    )?);
    let count = i64::from(int32(
        &source.vertex_count,
        &format!("{shape_path}.vertexCount"),
    )?);
    if first < 0 || count < 0 || (first + count) as usize > unity_mesh.shape_vertices.len() {
        return Err(invalid_data(format!(
            "{place} reaches past the {} blend shape vertices the mesh holds: firstVertex {first}, vertexCount {count}.",
            unity_mesh.shape_vertices.len()
        )));
    }
    let has_normals = source.has_normals == "1";
    let has_tangents = source.has_tangents == "1";
    let mut positions = Vec::new();
    let mut normals = Vec::new();
    let mut tangents = Vec::new();
    let mut ranges: Vec<SparseRange> = Vec::new();
    let mut previous: i64 = -2;
    for at in 0..count as usize {
        let vertex = &unity_mesh.shape_vertices[first as usize + at];
        let path = format!("{mesh}: m_Shapes.vertices[{}]", first as usize + at);
        let index = whole(&vertex.index, &format!("{path}.index"))?;
        if (at > 0 && index <= previous) || index < 0 || index >= vertex_count as i64 {
            return Err(invalid_data(format!("{place}: delta {at} moves vertex {index}, which is out of order or outside the mesh.")));
        }
        if index != previous + 1 {
            ranges.push(SparseRange {
                data_index: at,
                start_vertex: index as usize,
                length: 0,
            });
        }
        if let Some(last) = ranges.last_mut() {
            last.length += 1;
        }
        previous = index;
        positions.push(vector(&vertex.vertex, &format!("{path}.vertex"))?);
        normals.push(vector(&vertex.normal, &format!("{path}.normal"))?);
        tangents.push(vector(&vertex.tangent, &format!("{path}.tangent"))?);
    }
    Ok(BlendShapeFrame {
        weight,
        position_deltas: positions,
        normal_deltas: has_normals.then_some(normals),
        tangent_deltas: has_tangents.then_some(tangents),
        ranges: Some(ranges),
    })
}
