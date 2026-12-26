use crate::binary::{pack_flags, parse_enum_name, take_flag, ByteReader, ByteWriter};
use crate::compression::{self, lz4_chunks, AssetEncoding};
use crate::error::{invalid_data, Result};
use crate::meshes::{
    BlendShape, BlendShapeFrame, BlendShapeStorage, Bone, BoneBinding, ColorProfile, Mesh,
    SparseRange, Submesh, SubmeshTopology, UvChannel,
};
use crate::values::{Color, Element, Float3, Float4, Float4x4};

pub const MAGIC: &str = "MeshX";
pub const VERSION: i32 = 8;
pub const FIRST_SPARSE_BLEND_SHAPE_VERSION: i32 = 8;

const MAGIC_HEADER: [u8; 6] = [5, b'M', b'e', b's', b'h', b'X'];
const LEGACY_UV_CHANNELS: usize = 4;
const LEGACY_UV_DIMENSION: u8 = 2;

pub fn read(input: &[u8]) -> Result<Mesh> {
    if input.starts_with(&MAGIC_HEADER) {
        return read_after_magic(&input[MAGIC_HEADER.len()..]);
    }
    if input.len() < MAGIC_HEADER.len() {
        return Err(crate::Error::EndOfStream);
    }
    // MeshX.Decode retries a file that is LZ4 framed as a whole.
    let unwrapped = lz4_chunks::decompress(input)?;
    if !unwrapped.starts_with(&MAGIC_HEADER) {
        return Err(invalid_data("Invalid MeshX header."));
    }
    read_after_magic(&unwrapped[MAGIC_HEADER.len()..])
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<Mesh> {
    read(&std::fs::read(path)?)
}

pub fn write(mesh: &Mesh, encoding: AssetEncoding) -> Result<Vec<u8>> {
    mesh.validate()?;
    let uv_channel_count = trimmed_uv_channel_count(mesh);

    let mut output = Vec::new();
    output.write_string(MAGIC);
    output.write_i32(VERSION);
    output.write_u32(pack_flags(&[
        mesh.normals.is_some(),
        mesh.tangents.is_some(),
        mesh.colors.is_some(),
        mesh.bone_bindings.is_some(),
    ]));
    output.write_var_uint(mesh.vertex_count() as u64);
    output.write_var_uint(mesh.submeshes.len() as u64);
    output.write_var_uint(mesh.bones.len() as u64);
    output.write_var_uint(mesh.blend_shapes.len() as u64);
    output.write_var_uint(uv_channel_count as u64);
    for channel in &mesh.uv_channels[..uv_channel_count] {
        output.write_u8(channel.dimension);
    }
    output.write_string(mesh.color_profile.name());
    output.write_var_uint(encoding as u64);

    let body = write_body(mesh, uv_channel_count)?;
    compression::write_payload(&mut output, &body, encoding)?;
    Ok(output)
}

pub fn write_file(
    path: impl AsRef<std::path::Path>,
    mesh: &Mesh,
    encoding: AssetEncoding,
) -> Result<()> {
    std::fs::write(path, write(mesh, encoding)?)?;
    Ok(())
}

struct Header {
    version: i32,
    vertex_count: usize,
    has_normals: bool,
    has_tangents: bool,
    has_colors: bool,
    has_bone_bindings: bool,
    uv_dimensions: Vec<u8>,
    submesh_count: usize,
    legacy_triangle_count: usize,
    legacy_material_count: usize,
    bone_count: usize,
    blend_shape_count: usize,
}

fn read_after_magic(bytes: &[u8]) -> Result<Mesh> {
    let mut reader = ByteReader::new(bytes);
    let mut mesh = Mesh::default();
    let version = reader.read_i32()?;
    if version > VERSION {
        return Err(invalid_data(format!(
            "MeshX version {version} is newer than the supported {VERSION}."
        )));
    }
    let mut flags = u64::from(reader.read_u32()?);
    let vertex_count = reader.read_var_count()?;
    if vertex_count == 0 {
        return Ok(mesh);
    }

    let (submesh_count, legacy_triangle_count) = if version >= 3 {
        (reader.read_var_count()?, 0)
    } else {
        (0, reader.read_var_count()?)
    };
    let bone_count = reader.read_var_count()?;
    let blend_shape_count = if version >= 4 {
        reader.read_var_count()?
    } else {
        0
    };
    let legacy_material_count = if (1..3).contains(&version) {
        reader.read_var_count()?
    } else {
        1
    };
    let mut uv_dimensions = Vec::new();
    if version >= 6 {
        let channel_count = reader.read_var_count()?;
        for _ in 0..channel_count {
            uv_dimensions.push(reader.read_u8()?);
        }
    }

    let has_normals = take_flag(&mut flags);
    let has_tangents = take_flag(&mut flags);
    let has_colors = take_flag(&mut flags);
    let has_bone_bindings = take_flag(&mut flags);
    if version < 6 {
        for channel in 0..LEGACY_UV_CHANNELS {
            if !take_flag(&mut flags) {
                continue;
            }
            if uv_dimensions.len() <= channel {
                uv_dimensions.resize(channel + 1, 0);
            }
            uv_dimensions[channel] = LEGACY_UV_DIMENSION;
        }
    }
    mesh.color_profile = if version > 6 {
        read_color_profile(&mut reader)?
    } else {
        ColorProfile::SRgb
    };

    let header = Header {
        version,
        vertex_count,
        has_normals,
        has_tangents,
        has_colors,
        has_bone_bindings,
        uv_dimensions,
        submesh_count,
        legacy_triangle_count,
        legacy_material_count,
        bone_count,
        blend_shape_count,
    };

    let encoding = if version >= 2 {
        AssetEncoding::from_stored(reader.read_var_uint()?)?
    } else {
        AssetEncoding::Plain
    };
    if encoding == AssetEncoding::Plain {
        read_body(&mut reader, &mut mesh, &header)?;
    } else {
        let body = compression::read_payload(reader.remaining(), encoding)?;
        read_body(&mut ByteReader::new(&body), &mut mesh, &header)?;
    }
    Ok(mesh)
}

fn read_color_profile(reader: &mut ByteReader) -> Result<ColorProfile> {
    let name = reader.read_string()?;
    parse_enum_name(&name, &ColorProfile::NAMES, false)
        .and_then(ColorProfile::from_index)
        .ok_or_else(|| invalid_data(format!("'{name}' is not a ColorProfile.")))
}

fn read_array<T: Element>(reader: &mut ByteReader, count: usize) -> Result<Vec<T>> {
    (0..count).map(|_| T::read(reader)).collect()
}

fn read_body(reader: &mut ByteReader, mesh: &mut Mesh, header: &Header) -> Result<()> {
    let vertex_count = header.vertex_count;
    mesh.positions = read_array::<Float3>(reader, vertex_count)?;
    if header.has_normals {
        mesh.normals = Some(read_array::<Float3>(reader, vertex_count)?);
    }
    if header.has_tangents {
        mesh.tangents = Some(read_array::<Float4>(reader, vertex_count)?);
    }
    if header.has_colors {
        mesh.colors = Some(read_array::<Color>(reader, vertex_count)?);
    }
    if header.has_bone_bindings {
        let mut bindings = (0..vertex_count)
            .map(|_| read_bone_binding(reader))
            .collect::<Result<Vec<_>>>()?;
        // Weights were not normalized on write before version 5, so MeshX.Decode normalizes them on read.
        if header.version < 5 {
            bindings
                .iter_mut()
                .for_each(|binding| *binding = binding.normalized());
        }
        mesh.bone_bindings = Some(bindings);
    }
    for &dimension in &header.uv_dimensions {
        let mut channel = UvChannel {
            dimension,
            values: Vec::new(),
        };
        if channel.stores_data() {
            channel.values = read_array::<f32>(reader, usize::from(dimension) * vertex_count)?;
        }
        mesh.uv_channels.push(channel);
    }

    if header.version >= 3 {
        for _ in 0..header.submesh_count {
            mesh.submeshes.push(read_submesh(reader)?);
        }
    } else {
        read_legacy_triangles(
            reader,
            mesh,
            header.legacy_triangle_count,
            header.legacy_material_count,
        )?;
    }

    for _ in 0..header.bone_count {
        let name = reader.read_string()?;
        mesh.bones.push(Bone {
            name,
            bind_pose: Float4x4::read(reader)?,
        });
    }

    for _ in 0..header.blend_shape_count {
        let mut shape = BlendShape {
            name: reader.read_string()?,
            ..BlendShape::default()
        };
        if header.version >= FIRST_SPARSE_BLEND_SHAPE_VERSION {
            shape.storage = BlendShapeStorage(reader.read_var_uint()? as u8);
        }
        read_blend_shape(reader, &mut shape, vertex_count)?;
        mesh.blend_shapes.push(shape);
    }
    Ok(())
}

fn read_submesh(reader: &mut ByteReader) -> Result<Option<Submesh>> {
    let topology_name = reader.read_string()?;
    if topology_name.is_empty() {
        return Ok(None);
    }
    let topology = match parse_enum_name(&topology_name, &SubmeshTopology::NAMES, false) {
        Some(0) => SubmeshTopology::Points,
        Some(1) => SubmeshTopology::Triangles,
        _ => {
            return Err(invalid_data(format!(
                "Unknown submesh topology '{topology_name}'."
            )))
        }
    };
    let element_count = reader.read_var_count()?;
    let index_count = element_count
        .checked_mul(topology.indices_per_element())
        .filter(|count| *count <= i32::MAX as usize)
        .ok_or_else(|| {
            invalid_data(format!("Submesh of {element_count} elements is too large."))
        })?;
    Ok(Some(Submesh {
        topology,
        indices: read_array::<i32>(reader, index_count)?,
    }))
}

fn read_legacy_triangles(
    reader: &mut ByteReader,
    mesh: &mut Mesh,
    triangle_count: usize,
    material_count: usize,
) -> Result<()> {
    let index_count = triangle_count
        .checked_mul(3)
        .filter(|count| *count <= i32::MAX as usize)
        .ok_or_else(|| {
            invalid_data(format!(
                "Submesh of {triangle_count} elements is too large."
            ))
        })?;
    let indices = read_array::<i32>(reader, index_count)?;
    if material_count == 1 {
        mesh.submeshes.push(Some(Submesh {
            topology: SubmeshTopology::Triangles,
            indices,
        }));
        return Ok(());
    }
    let materials = read_array::<i32>(reader, triangle_count)?;
    let mut per_material = vec![Vec::new(); material_count];
    for (triangle, &material) in materials.iter().enumerate() {
        let bucket = usize::try_from(material)
            .ok()
            .and_then(|material| per_material.get_mut(material))
            .ok_or_else(|| {
                invalid_data(format!(
                    "Triangle {triangle} names material {material} of {material_count}."
                ))
            })?;
        bucket.extend_from_slice(&indices[triangle * 3..triangle * 3 + 3]);
    }
    mesh.submeshes
        .extend(per_material.into_iter().map(|indices| {
            Some(Submesh {
                topology: SubmeshTopology::Triangles,
                indices,
            })
        }));
    Ok(())
}

fn read_blend_shape(
    reader: &mut ByteReader,
    shape: &mut BlendShape,
    vertex_count: usize,
) -> Result<()> {
    let mut flags = reader.read_var_uint()? & u64::from(u32::MAX);
    shape.has_normals = take_flag(&mut flags);
    shape.has_tangents = take_flag(&mut flags);
    let frame_count = reader.read_var_count()?;
    let sparse = shape.storage == BlendShapeStorage::SPARSE;
    for _ in 0..frame_count {
        let mut frame = BlendShapeFrame {
            weight: reader.read_f32()?,
            ..BlendShapeFrame::default()
        };
        let entry_count = if sparse {
            reader.read_var_count()?
        } else {
            vertex_count
        };
        frame.position_deltas = read_array::<Float3>(reader, entry_count)?;
        if shape.has_normals {
            frame.normal_deltas = Some(read_array::<Float3>(reader, entry_count)?);
        }
        if shape.has_tangents {
            frame.tangent_deltas = Some(read_array::<Float3>(reader, entry_count)?);
        }
        if sparse {
            let range_count = reader.read_var_count()?;
            let ranges = (0..range_count)
                .map(|_| {
                    Ok(SparseRange {
                        data_index: reader.read_var_count()?,
                        start_vertex: reader.read_var_count()?,
                        length: reader.read_var_count()?,
                    })
                })
                .collect::<Result<Vec<_>>>()?;
            frame.ranges = Some(ranges);
        }
        shape.frames.push(frame);
    }
    Ok(())
}

fn write_array<T: Element>(output: &mut Vec<u8>, values: &[T]) -> Result<()> {
    values.iter().try_for_each(|value| value.write(output))
}

fn write_body(mesh: &Mesh, uv_channel_count: usize) -> Result<Vec<u8>> {
    let mut output = Vec::new();
    write_array(&mut output, &mesh.positions)?;
    if let Some(normals) = &mesh.normals {
        write_array(&mut output, normals)?;
    }
    if let Some(tangents) = &mesh.tangents {
        write_array(&mut output, tangents)?;
    }
    if let Some(colors) = &mesh.colors {
        write_array(&mut output, colors)?;
    }
    for binding in mesh.bone_bindings.iter().flatten() {
        binding
            .bone_indices
            .iter()
            .for_each(|&index| output.write_var_i32(index));
        binding
            .weights
            .iter()
            .for_each(|&weight| output.write_f32(weight));
    }
    for channel in &mesh.uv_channels[..uv_channel_count] {
        write_array(&mut output, &channel.values)?;
    }

    for submesh in &mesh.submeshes {
        let Some(submesh) = submesh else {
            output.write_string("");
            continue;
        };
        output.write_string(submesh.topology.name());
        output.write_var_uint(submesh.element_count() as u64);
        write_array(&mut output, &submesh.indices)?;
    }

    for bone in &mesh.bones {
        output.write_string(&bone.name);
        bone.bind_pose.write(&mut output)?;
    }

    for shape in &mesh.blend_shapes {
        output.write_string(&shape.name);
        output.write_var_uint(u64::from(shape.storage.0));
        output.write_var_uint(u64::from(pack_flags(&[
            shape.has_normals,
            shape.has_tangents,
        ])));
        output.write_var_uint(shape.frames.len() as u64);
        for frame in &shape.frames {
            write_blend_shape_frame(&mut output, shape, frame)?;
        }
    }
    Ok(output)
}

fn write_blend_shape_frame(
    output: &mut Vec<u8>,
    shape: &BlendShape,
    frame: &BlendShapeFrame,
) -> Result<()> {
    output.write_f32(frame.weight);
    if frame.ranges.is_some() {
        output.write_var_uint(frame.position_deltas.len() as u64);
    }
    write_array(output, &frame.position_deltas)?;
    if shape.has_normals {
        write_array(output, frame.normal_deltas.as_deref().unwrap_or_default())?;
    }
    if shape.has_tangents {
        write_array(output, frame.tangent_deltas.as_deref().unwrap_or_default())?;
    }
    if let Some(ranges) = &frame.ranges {
        output.write_var_uint(ranges.len() as u64);
        for range in ranges {
            output.write_var_uint(range.data_index as u64);
            output.write_var_uint(range.start_vertex as u64);
            output.write_var_uint(range.length as u64);
        }
    }
    Ok(())
}

// An unused influence slot holds bone index -1.
fn read_bone_binding(reader: &mut ByteReader) -> Result<BoneBinding> {
    let mut binding = BoneBinding::default();
    for index in &mut binding.bone_indices {
        *index = reader.read_var_i32()?;
    }
    for weight in &mut binding.weights {
        *weight = reader.read_f32()?;
    }
    Ok(binding)
}

// MeshX.TrimUVChannels: trailing unused channels are dropped before writing.
fn trimmed_uv_channel_count(mesh: &Mesh) -> usize {
    mesh.uv_channels
        .iter()
        .rposition(|channel| channel.dimension != 0)
        .map_or(0, |last| last + 1)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::Error;

    fn triangle() -> Mesh {
        Mesh {
            positions: vec![
                Float3::new(0.0, 0.0, 0.0),
                Float3::new(1.0, 0.0, 0.0),
                Float3::new(0.0, 1.0, 0.0),
            ],
            submeshes: vec![Some(Submesh {
                topology: SubmeshTopology::Triangles,
                indices: vec![0, 1, 2],
            })],
            ..Mesh::default()
        }
    }

    #[test]
    fn empty_mesh_round_trips_as_linear() {
        let written = write(&Mesh::default(), AssetEncoding::Lz4).unwrap();
        let read_back = read(&written).unwrap();
        assert_eq!(0, read_back.vertex_count());
        assert_eq!(ColorProfile::Linear, read_back.color_profile);
    }

    #[test]
    fn reads_a_file_lz4_framed_as_a_whole() {
        let plain = write(&triangle(), AssetEncoding::Plain).unwrap();
        let mut framed = Vec::new();
        lz4_chunks::compress(&plain, &mut framed);
        assert_eq!(triangle(), read(&framed).unwrap());
    }

    #[test]
    fn version_two_splits_triangles_by_material_and_normalizes_weights() {
        let mut file = MAGIC_HEADER.to_vec();
        file.write_i32(2);
        file.write_u32(0b1000);
        file.write_var_uint(3);
        file.write_var_uint(2);
        file.write_var_uint(1);
        file.write_var_uint(2);
        file.write_var_uint(0);
        for vertex in 0..3 {
            Float3::new(vertex as f32, 0.0, 0.0)
                .write(&mut file)
                .unwrap();
        }
        for _ in 0..3 {
            for index in [0, -1, -1, -1] {
                file.write_var_i32(index);
            }
            for weight in [2.0f32, 2.0, 0.0, 0.0] {
                file.write_f32(weight);
            }
        }
        for index in [0, 1, 2, 2, 1, 0] {
            file.write_i32(index);
        }
        file.write_i32(1);
        file.write_i32(0);
        file.write_string("Root");
        Float4x4::IDENTITY.write(&mut file).unwrap();

        let mesh = read(&file).unwrap();
        assert_eq!(ColorProfile::SRgb, mesh.color_profile);
        assert_eq!(vec![2, 1, 0], mesh.submeshes[0].as_ref().unwrap().indices);
        assert_eq!(vec![0, 1, 2], mesh.submeshes[1].as_ref().unwrap().indices);
        assert_eq!([0.5, 0.5, 0.0, 0.0], mesh.bone_bindings.unwrap()[0].weights);
    }

    #[test]
    fn refuses_a_newer_version() {
        let mut file = write(&triangle(), AssetEncoding::Plain).unwrap();
        file[6] = 9;
        assert!(
            matches!(read(&file), Err(Error::InvalidData(message)) if message.contains("newer"))
        );
    }

    #[test]
    fn refuses_an_attribute_of_the_wrong_length() {
        let mesh = Mesh {
            normals: Some(vec![Float3::default()]),
            ..triangle()
        };
        assert!(matches!(
            write(&mesh, AssetEncoding::Plain),
            Err(Error::InvalidOperation(_))
        ));
    }
}
