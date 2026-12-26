import numpy as np
import pytest
from conftest import fixture_bytes

from resonite_assets import meshes
from resonite_assets.binary import AssetFormatError, Float32Layout, Writer
from resonite_assets.compression import AssetEncoding, lz4_compress
from resonite_assets.meshes import BlendShapeStorage, ColorProfile, SubmeshTopology
from resonite_assets.values import FLOAT4X4_IDENTITY, ElementType


def round_trip(mesh: meshes.Mesh, encoding: AssetEncoding) -> meshes.Mesh:
    return meshes.read(meshes.to_bytes(mesh, encoding))


def test_full_mesh_reads_back_every_attribute():
    written = meshes.read(fixture_bytes("meshx/full_static.plain.meshx"))
    read = round_trip(written, AssetEncoding.LZ4)
    for name in ("positions", "normals", "tangents", "colors"):
        np.testing.assert_array_equal(getattr(written, name), getattr(read, name))
    assert read.color_profile == ColorProfile.sRGBAlpha
    assert [channel.dimension for channel in read.uv_channels] == [2, 3, 0, 4]
    np.testing.assert_array_equal(written.uv_channels[3].values, read.uv_channels[3].values)
    assert read.submeshes[1] is None
    assert read.submeshes[2].topology == SubmeshTopology.Points
    assert read.submeshes[2].indices.tolist() == [4, 0]
    assert len(read.submeshes[3].indices) == 0


def test_skin_bones_and_both_blendshape_storages_read_back():
    written = meshes.read(fixture_bytes("meshx/skinned_blendshapes.plain.meshx"))
    read = round_trip(written, AssetEncoding.LZMA)
    np.testing.assert_array_equal(written.bone_indices, read.bone_indices)
    np.testing.assert_array_equal(written.bone_weights, read.bone_weights)
    assert int((read.bone_indices == -1).sum()) == 6
    assert [bone.name for bone in read.bones] == [bone.name for bone in written.bones]
    sparse = read.blend_shapes[1]
    assert sparse.storage == BlendShapeStorage.Sparse
    dense = sparse.frames[0].dense(sparse.frames[0].position_deltas, read.vertex_count)
    np.testing.assert_array_equal(dense[2], np.float32([0, -0.2, 0]))
    np.testing.assert_array_equal(dense[5], np.float32([0.3, 0, 0]))
    np.testing.assert_array_equal(dense[0], np.zeros(3, np.float32))
    assert read.blend_shapes[2].frames == []


def test_empty_mesh_stops_after_the_vertex_count():
    read = round_trip(meshes.Mesh(), AssetEncoding.PLAIN)
    assert read.vertex_count == 0
    assert read.submeshes == []
    assert read.color_profile == ColorProfile.Linear


def test_a_file_lz4_framed_as_a_whole_is_read():
    plain = fixture_bytes("meshx/triangle.plain.meshx")
    framed = Writer()
    lz4_compress(plain, framed)
    assert meshes.to_bytes(meshes.read(framed.getvalue()), AssetEncoding.PLAIN) == plain


def legacy_version_2_file() -> bytes:
    writer = Writer()
    writer.string("MeshX")
    writer.int32(2)
    writer.uint32(0b1_1000)  # bit 3 bone bindings, bit 4 UV channel 0
    for count in (3, 2, 1, 2):  # vertices, legacy triangles, bones, legacy materials
        writer.var_uint(count)
    writer.var_uint(AssetEncoding.PLAIN)
    for value in (0, 0, 0, 1, 0, 0, 0, 1, 0):
        writer.float32(value)
    for _ in range(3):
        for _ in range(4):
            writer.var_uint(0)
        for weight in (2, 2, 0, 0):
            writer.float32(weight)
    for value in (0, 0, 1, 0, 0, 1):
        writer.float32(value)
    for index in (0, 1, 2, 2, 1, 0):
        writer.int32(index)
    writer.int32(1)  # triangle 0 uses material 1
    writer.int32(0)
    writer.string("Root")
    ElementType.FLOAT4X4.codec.write(writer, FLOAT4X4_IDENTITY)
    return writer.getvalue()


def test_version_2_legacy_triangles_split_by_material_and_weights_are_normalized():
    mesh = meshes.read(legacy_version_2_file())
    assert mesh.submeshes[0].indices.tolist() == [2, 1, 0]
    assert mesh.submeshes[1].indices.tolist() == [0, 1, 2]
    assert mesh.bone_weights[0, 0] == np.float32(0.5)
    assert mesh.uv_channels[0].dimension == 2
    assert mesh.color_profile == ColorProfile.sRGB
    assert mesh.bones[0].name == "Root"


def test_normalisation_multiplies_by_the_reciprocal():
    weights = np.float32([[0.1, 0.2, 0.3, 0.7]])
    total = np.float32(0.1) + np.float32(0.2) + np.float32(0.3) + np.float32(0.7)
    reciprocal = np.float32(1) / total
    np.testing.assert_array_equal(meshes.normalized_weights(weights)[0], weights[0] * reciprocal)
    np.testing.assert_array_equal(meshes.normalized_weights(np.zeros((1, 4), np.float32)), np.zeros((1, 4), np.float32))


def test_newer_version_is_refused():
    damaged = bytearray(fixture_bytes("meshx/triangle.plain.meshx"))
    damaged[6] = 9
    with pytest.raises(AssetFormatError):
        meshes.read(bytes(damaged))


def test_mismatched_attribute_length_is_refused_before_writing():
    mesh = meshes.read(fixture_bytes("meshx/triangle.plain.meshx"))
    mesh.normals = np.float32([[0, 1, 0]])
    with pytest.raises(ValueError):
        meshes.to_bytes(mesh)


def test_trailing_unused_uv_channels_are_dropped():
    mesh = meshes.read(fixture_bytes("meshx/triangle.plain.meshx"))
    mesh.uv_channels.append(meshes.UvChannel(0))
    assert meshes.to_bytes(mesh, AssetEncoding.PLAIN) == fixture_bytes("meshx/triangle.plain.meshx")


def test_signalling_nans_in_weights_bind_poses_and_frame_weights_keep_their_bits():
    signalling = np.array([0x7F800001] * 16, "<u4").view("<f4")
    mesh = meshes.Mesh(positions=np.zeros((1, 3), np.float32))
    mesh.bone_indices, mesh.bone_weights = np.zeros((1, 4), np.int32), signalling[:4].reshape(1, 4).copy()
    mesh.bones = [meshes.Bone("bone", Float32Layout(16).unpack_from(signalling.tobytes()))]
    frame = meshes.BlendShapeFrame(Float32Layout(1).unpack_from(signalling.tobytes())[0], np.zeros((1, 3), np.float32))
    mesh.blend_shapes = [meshes.BlendShape("shape", frames=[frame])]
    data = meshes.to_bytes(mesh, AssetEncoding.PLAIN)
    assert data.count(signalling[:1].tobytes()) == 4 + 16 + 1
    assert meshes.to_bytes(meshes.read(data), AssetEncoding.PLAIN) == data
