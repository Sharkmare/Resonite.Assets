import dataclasses
import json
import math
import struct
import time
from concurrent.futures import ThreadPoolExecutor
from functools import partial

import numpy as np
import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import import_checks, meshes
from resonite_assets.compression import AssetEncoding
from resonite_assets.binary import AssetFormatError
from resonite_assets.conversion import ConversionLoss, LossRefusedError
from resonite_assets.gltf import BoneInfluenceTrim, GltfFile, GltfMeshOptions, MeshGltfOptions, from_mesh, to_mesh
from resonite_assets.meshes import ColorProfile, SubmeshTopology
from resonite_assets.values import FLOAT4X4_IDENTITY

CASES = json.loads(fixture_path("gltf/cases.json").read_text(encoding="utf-8"))
CASES_BY_INPUT = {case["input"]: case for case in CASES["cases"]}


def converted(name, allow=None, trim=BoneInfluenceTrim.RENORMALIZE, colour_profile=ColorProfile.Linear):
    case = CASES_BY_INPUT[f"{name}.glb"]
    options = GltfMeshOptions(mesh_name=case["mesh"], allowed_losses=case["allow"] if allow is None else allow, influence_trim=trim,
                              vertex_colour_profile=colour_profile)
    return to_mesh.convert(GltfFile.read(fixture_bytes(f"gltf/{name}.glb"), None), options)


def plain(mesh):
    return meshes.to_bytes(mesh, AssetEncoding.PLAIN)


def f32(value):
    return float(np.float32(value))


@pytest.mark.parametrize("case", CASES["cases"], ids=lambda case: case["input"])
def test_every_case_converts_to_its_meshx_with_the_listed_losses(case):
    options = GltfMeshOptions(mesh_name=case["mesh"], allowed_losses=case["allow"])
    conversion = to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), options)

    assert plain(conversion.mesh) == fixture_bytes(f"gltf/{case['output']}")
    assert {loss.name: loss.count for loss in conversion.losses} == case["losses"]
    assert len(conversion.warnings) == case["warnings"]


# One mesh whose primitives each name their own accessors over the same three of four vertices.
def own_accessors_per_primitive(primitives):
    binary = struct.pack("<12f3H2x", 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1, 2)
    positions = {"bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3"}
    indices = {"bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR"}
    root = {
        "asset": {"version": "2.0"},
        "buffers": [{"byteLength": len(binary)}],
        "bufferViews": [{"buffer": 0, "byteLength": 48}, {"buffer": 0, "byteOffset": 48, "byteLength": 6}],
        "accessors": [accessor for _ in range(primitives) for accessor in (positions, indices)],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 2 * index}, "indices": 2 * index + 1} for index in range(primitives)]}],
    }
    text = json.dumps(root).encode()
    text += b" " * (-len(text) % 4)
    return (struct.pack("<4sII", b"glTF", 2, 28 + len(text) + len(binary)) + struct.pack("<I4s", len(text), b"JSON") + text
            + struct.pack("<I4s", len(binary), b"BIN\0") + binary)


def test_leaving_out_unused_vertices_is_linear_in_the_number_of_primitives():
    def fastest(primitives):
        glb = own_accessors_per_primitive(primitives)
        times = []
        for _ in range(3):
            loaded = GltfFile.read(glb, None)
            started = time.perf_counter()
            conversion = to_mesh.convert(loaded, GltfMeshOptions(leave_out_unused_vertices=True))
            times.append(time.perf_counter() - started)
            assert conversion.unused_vertices_left_out == primitives
        return min(times)

    small, large = fastest(1_000), fastest(10_000)

    assert large < small * 30 + 0.2, f"1,000 primitives took {small:.3f} s and 10,000 took {large:.3f} s"


@pytest.mark.parametrize("case", CASES["unused_vertices"], ids=lambda case: case["input"])
def test_leaving_out_unused_vertices_matches_the_shared_output_and_counts_them(case):
    options = GltfMeshOptions(allowed_losses=case["allow"], leave_out_unused_vertices=True)
    conversion = to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), options)

    assert plain(conversion.mesh) == fixture_bytes(f"gltf/{case['output']}")
    assert {loss.name: loss.count for loss in conversion.losses} == case["losses"]
    assert len(conversion.warnings) == case["warnings"]
    assert conversion.unused_vertices_left_out == case["left_out"]


@pytest.mark.parametrize("case", CASES["cases"], ids=lambda case: case["input"])
def test_a_mesh_that_uses_every_vertex_is_the_same_with_the_option(case):
    options = GltfMeshOptions(mesh_name=case["mesh"], allowed_losses=case["allow"], leave_out_unused_vertices=True)
    conversion = to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), options)

    assert plain(conversion.mesh) == fixture_bytes(f"gltf/{case['output']}")
    assert conversion.unused_vertices_left_out == 0


@pytest.mark.parametrize("container", CASES["containers"], ids=lambda container: container["input"])
def test_gltf_with_separate_or_embedded_buffers_converts_like_the_glb(container):
    from_gltf = to_mesh.convert_file(fixture_path(f"gltf/{container['input']}")).mesh
    from_glb = to_mesh.convert_file(fixture_path(f"gltf/{container['same_as']}")).mesh

    assert plain(from_gltf) == plain(from_glb)


@pytest.mark.parametrize("leave_out", [False, True])
@pytest.mark.parametrize("case", CASES["malformed"], ids=lambda case: case["input"])
def test_a_malformed_file_is_refused_as_invalid_data(case, leave_out):
    options = GltfMeshOptions(allowed_losses=to_mesh.LOSS_NAMES, leave_out_unused_vertices=leave_out)
    with pytest.raises(AssetFormatError):
        to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), options)


@pytest.mark.parametrize("case", CASES["attribute_names"], ids=lambda case: case["input"])
def test_attribute_numbers_are_plain_ascii_digits(case):
    conversion = to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), GltfMeshOptions(allowed_losses=case["allow"]))
    assert {loss.name: loss.count for loss in conversion.losses} == case["losses"]


# Non-bare nodes, first bone and whether skins differ, per mesh of gltf_placements/placements.gltf.
PLACEMENTS = [(8, None, False), (7, "first", True), (8, None, False), (7, "second", True), (9, None, False)]


def test_threads_converting_from_one_file_get_each_meshs_placement():
    def check(loaded, mesh_index):
        nodes, bone, differ = PLACEMENTS[mesh_index]
        result = to_mesh.convert(loaded, GltfMeshOptions(mesh_index=mesh_index, allowed_losses=to_mesh.LOSS_NAMES))
        assert (result.mesh.bones[0].name if result.mesh.bones else None) == bone
        assert len(result.warnings) == (2 if differ else 1)
        assert f"4 other meshes, {nodes} nodes with their transforms are" in result.warnings[0]

    with ThreadPoolExecutor(7) as pool:
        for _ in range(20):
            loaded = GltfFile.read_file(fixture_path("gltf_placements/placements.gltf"))
            list(pool.map(partial(check, loaded), list(range(len(PLACEMENTS))) * 4))


# The binary chunk cut by hand past the header, the JSON chunk and BIN's own 8-byte header.
def test_a_buffer_is_the_glb_binary_chunk():
    glb = fixture_bytes("gltf/colours_normalized.glb")
    json_length = int.from_bytes(glb[12:16], "little")
    binary_length = int.from_bytes(glb[20 + json_length:24 + json_length], "little")
    file = GltfFile.read(glb, None)
    assert file.buffer(0) == glb[28 + json_length:28 + json_length + binary_length]
    with pytest.raises(AssetFormatError):
        file.buffer(1)


def test_vertices_are_mirrored_on_x_and_triangles_reversed():
    mesh = converted("quad_attributes").mesh

    assert mesh.positions.tolist() == [[-0.0, 0, 0], [-1, 0, 0], [-1, 1, 0.25], [-0.0, 1, -0.5]]
    assert math.copysign(1, mesh.positions[0, 0]) == -1
    assert mesh.submeshes[0].indices.tolist() == [2, 1, 0, 3, 2, 0]
    assert mesh.tangents[1].tolist() == [-0.0, f32(0.8), f32(-0.6), -1]


def test_v_is_flipped_and_normalized_texcoords_are_scaled():
    quantized = converted("normalized_texcoords").mesh

    assert quantized.uv_channels[0].values[:4].tolist() == [0, 0, f32(np.float32(32768) / np.float32(65535)), 1]
    assert quantized.uv_channels[0].values[7] == np.float32(1) - np.float32(2) / np.float32(65535)
    assert quantized.uv_channels[1].values[:4].tolist() == [0, 0, f32(np.float32(128) / np.float32(255)), 1]


def test_uv_flip_rounding_is_refused_unless_allowed():
    with pytest.raises(LossRefusedError) as refused:
        converted("normalized_texcoords", allow=[])

    assert refused.value.losses == [ConversionLoss(to_mesh.UV_FLIP_ROUNDING, 2)]


def test_colours_keep_their_values_under_the_linear_profile():
    mesh = converted("quad_attributes").mesh

    assert mesh.color_profile == ColorProfile.Linear
    assert mesh.colors[2].tolist() == [0, f32(0.04), f32(0.0031), 0.25]


def test_the_srgb_option_keeps_the_values_under_the_profile_the_import_reads():
    mesh = converted("quad_attributes", colour_profile=ColorProfile.sRGB).mesh

    assert mesh.color_profile == ColorProfile.sRGB
    assert mesh.colors[2].tolist() == [0, f32(0.04), f32(0.0031), 0.25]


def test_srgb_alpha_is_refused_for_gltf_colours():
    with pytest.raises(ValueError):
        converted("quad_attributes", colour_profile=ColorProfile.sRGBAlpha)
    with pytest.raises(ValueError):
        from_mesh.convert(converted("quad_attributes").mesh, MeshGltfOptions(vertex_colour_profile=ColorProfile.sRGBAlpha))


# Linear colours written for an sRGB file are encoded, rounding reported, and draw the same.
def test_linear_colours_written_for_an_srgb_file_are_encoded():
    mesh = converted("quad_attributes").mesh
    written = from_mesh.convert(mesh, MeshGltfOptions(vertex_colour_profile=ColorProfile.sRGB,
                                                      allowed_losses=[from_mesh.COLOUR_PROFILE_ROUNDING]))
    read_back = to_mesh.convert(GltfFile.read(written.glb, None), GltfMeshOptions(vertex_colour_profile=ColorProfile.sRGB)).mesh

    assert written.losses == [ConversionLoss(from_mesh.COLOUR_PROFILE_ROUNDING, mesh.vertex_count)]
    assert read_back.color_profile == ColorProfile.sRGB
    assert read_back.colors[2][1] == from_mesh.linear_to_srgb(np.array([0.04], np.float32))[0]
    assert read_back.colors[2][3] == 0.25


def test_skin_names_bones_mirrors_bind_poses_and_sorts_influences():
    mesh = converted("skinned").mesh

    assert [bone.name for bone in mesh.bones] == ["Hips", "Spine", "nodes[2]"]
    assert mesh.bones[1].bind_pose[1 * 4 + 3] == -1
    assert mesh.bones[2].bind_pose[0 * 4 + 3] == 0.25
    assert mesh.bones[2].bind_pose[0 * 4 + 2] == -mesh.bones[2].bind_pose[2 * 4 + 0] < 0
    assert mesh.bone_indices[2].tolist() == [2, 1, 0, -1]
    assert mesh.bone_weights[2].tolist() == [f32(0.5), f32(0.3), f32(0.2), 0]
    assert mesh.bone_indices[0].tolist() == [0, -1, -1, -1]


def with_mirrored_spine():
    mesh = converted("skinned").mesh
    pose = list(mesh.bones[1].bind_pose)
    for row in range(4):
        pose[row * 4] = -pose[row * 4]
    mesh.bones[1] = dataclasses.replace(mesh.bones[1], bind_pose=tuple(pose))
    return mesh


def written_and_read(mesh, bake_joint_mirrors):
    glb = from_mesh.convert(mesh, MeshGltfOptions(bake_joint_mirrors=bake_joint_mirrors)).glb
    file = GltfFile.read(glb, None)
    return import_checks.check(file), to_mesh.convert(file).mesh


def test_a_mirrored_joint_is_written_with_a_frame_that_does_not_mirror():
    mesh = with_mirrored_spine()
    report, read_back = written_and_read(mesh, True)
    pose = mesh.bones[1].bind_pose

    assert import_checks.NEGATIVE_SCALE_NODE not in [finding.id for finding in report.findings]
    assert read_back.bones[0] == mesh.bones[0] and read_back.bones[2] == mesh.bones[2]
    assert tuple(read_back.bones[1].bind_pose) == tuple(-value for value in pose[:4]) + tuple(pose[4:])


def test_without_the_bake_a_mirrored_joint_is_written_as_it_is():
    mesh = with_mirrored_spine()
    report, read_back = written_and_read(mesh, False)

    [finding] = [finding for finding in report.findings if finding.id == import_checks.NEGATIVE_SCALE_NODE]
    assert list(finding.names) == ["Spine"]
    assert read_back.bones == mesh.bones


def test_trimmed_influences_are_refused_renormalized_or_kept():
    with pytest.raises(LossRefusedError) as refused:
        converted("six_influences", allow=[])
    kept = converted("six_influences", trim=BoneInfluenceTrim.KEEP_WEIGHTS).mesh
    renormalized = converted("six_influences").mesh

    assert refused.value.losses == [ConversionLoss(to_mesh.BONE_INFLUENCES_OVER_4, 1)]
    assert kept.bone_indices[0].tolist() == [0, 1, 2, 3]
    assert kept.bone_weights[0].tolist() == [f32(0.3), f32(0.25), f32(0.2), f32(0.1)]
    assert renormalized.bone_weights[0].tolist() == meshes.normalized_weights(kept.bone_weights[:1])[0].tolist()
    assert renormalized.bone_indices[2].tolist() == [4, 6, -1, -1]


def test_a_skin_without_inverse_bind_matrices_binds_with_identity():
    mesh = converted("skin_without_inverse_bind_matrices").mesh

    assert len(mesh.bones) == 7
    assert all(bone.bind_pose == FLOAT4X4_IDENTITY for bone in mesh.bones)


def test_morph_targets_become_named_blendshapes_with_mirrored_deltas():
    mesh = converted("morph_targets").mesh
    smile, blink = mesh.blend_shapes

    assert [smile.name, blink.name] == ["Smile", "Blink"]
    assert smile.has_normals and not smile.has_tangents
    assert smile.frames[0].position_deltas[1].tolist() == [f32(-0.2), 0, f32(0.05)]
    assert blink.frames[0].weight == 1
    assert blink.frames[0].position_deltas.tolist() == [[-0.0, 0, 0], [-0.0, -0.25, 0], [-0.0, 0, 0], [-0.5, 0, -0.75]]
    assert blink.frames[0].tangent_deltas[3].tolist() == [f32(0.1), 0, 0]


def test_primitives_become_submeshes_and_shared_attributes_share_vertices():
    mesh = converted("primitives").mesh

    assert mesh.vertex_count == 20
    assert [submesh.indices.tolist() for submesh in mesh.submeshes] == [
        [2, 1, 0], [6, 5, 4, 6, 7, 5, 8, 7, 6], [3, 2, 0], [9, 11, 10, 9, 12, 11, 9, 13, 12], [16, 14, 15, 14], [19, 18, 17]]
    assert mesh.submeshes[4].topology == SubmeshTopology.Points


def test_every_unsupported_part_is_counted():
    with pytest.raises(LossRefusedError) as refused:
        converted("lossy", allow=[])

    assert refused.value.losses == [ConversionLoss(name, 1) for name in (
        to_mesh.COLOUR_SETS_BEYOND_FIRST, to_mesh.CUSTOM_ATTRIBUTES, to_mesh.LINE_PRIMITIVES, to_mesh.MORPH_TARGET_ATTRIBUTES, to_mesh.UNSKINNED_JOINTS)]


def test_scene_parts_are_warned_about_and_a_mesh_is_chosen():
    conversion = converted("scene_parts")
    file = GltfFile.read(fixture_bytes("gltf/scene_parts.glb"), None)

    assert conversion.mesh.vertex_count == 4
    assert len(conversion.warnings) == 1 and "2 materials" in conversion.warnings[0] and "ResonitePackage" in conversion.warnings[0]
    with pytest.raises(ValueError):
        to_mesh.convert(file)
    assert to_mesh.convert(file, GltfMeshOptions(mesh_index=0)).mesh.vertex_count == 3


def test_an_unknown_loss_name_is_refused():
    with pytest.raises(ValueError, match="no-such-loss"):
        converted("skinned", allow=["no-such-loss"])


# MeshX to glb and back gives the same MeshX bytes but for the UV rounding the writer reports.
@pytest.mark.parametrize("case", CASES["cases"], ids=lambda case: case["input"])
def test_converted_meshes_survive_glb_and_back(case):
    original = to_mesh.convert_file(fixture_path(f"gltf/{case['input']}"), GltfMeshOptions(mesh_name=case["mesh"], allowed_losses=case["allow"])).mesh
    written = from_mesh.convert(original, MeshGltfOptions(allowed_losses=[from_mesh.UV_FLIP_ROUNDING]))
    read_back = to_mesh.convert(GltfFile.read(written.glb, None), GltfMeshOptions(allowed_losses=[to_mesh.UV_FLIP_ROUNDING])).mesh

    if not written.losses:
        assert plain(read_back) == plain(original)
        return
    assert [loss.name for loss in written.losses] == [from_mesh.UV_FLIP_ROUNDING]
    assert np.array_equal(read_back.positions, original.positions)
    for before, after in zip(original.uv_channels, read_back.uv_channels):
        assert np.all(np.abs(before.values - after.values) <= 2.0 ** -24)


@pytest.mark.parametrize("case", CASES["cases"], ids=lambda case: case["input"])
def test_each_converted_mesh_is_written_as_the_dotnet_glb(case):
    mesh = meshes.read(fixture_bytes(f"gltf/{case['output']}"))
    written = from_mesh.convert(mesh, MeshGltfOptions(allowed_losses=from_mesh.LOSS_NAMES))
    assert written.glb == fixture_bytes(f"gltf/{case['input'].removesuffix('.glb')}.written.glb")


def test_json_numbers_are_written_as_dotnet_writes_them():
    samples = json.loads(fixture_path("gltf/float_text.json").read_text(encoding="utf-8"))
    for bits, text in samples:
        value = np.array([int(bits, 16)], dtype=np.uint32).view(np.float32)[0]
        assert from_mesh.json_float(value) == text, bits


def test_a_non_finite_number_in_the_glb_json_is_refused():
    triangle = meshes.read(fixture_bytes("meshx/triangle.plain.meshx"))
    triangle.positions[0, 0] = np.nan
    with pytest.raises(AssetFormatError):
        from_mesh.convert(triangle)


def test_a_plain_meshx_survives_glb_and_back_exactly():
    triangle = meshes.read(fixture_bytes("meshx/triangle.plain.meshx"))
    glb = from_mesh.convert(triangle).glb

    assert plain(to_mesh.convert(GltfFile.read(glb, None)).mesh) == fixture_bytes("meshx/triangle.plain.meshx")


# One empty UV channel sits between used ones, and MeshX drops a trailing empty channel.
def test_meshx_parts_glb_cannot_hold_are_counted():
    with pytest.raises(LossRefusedError) as full_static:
        from_mesh.convert(meshes.read(fixture_bytes("meshx/full_static.plain.meshx")))
    with pytest.raises(LossRefusedError) as blend_shapes:
        from_mesh.convert(meshes.read(fixture_bytes("meshx/skinned_blendshapes.plain.meshx")))

    assert full_static.value.losses == [
        ConversionLoss(from_mesh.COLOUR_PROFILE_ROUNDING, 5),
        ConversionLoss(from_mesh.EMPTY_SUBMESH_SLOTS, 1),
        ConversionLoss(from_mesh.EMPTY_UV_CHANNELS, 1),
        ConversionLoss(from_mesh.UV_CHANNELS_3D_4D, 2),
    ]
    assert [loss for loss in blend_shapes.value.losses if loss.name == from_mesh.BLENDSHAPE_FRAMES] == [ConversionLoss(from_mesh.BLENDSHAPE_FRAMES, 2)]


def test_linear_colours_are_converted_with_the_engine_curve():
    values = np.array([0.0, 0.002, 0.5, 1.0, -0.5], np.float32)

    assert from_mesh.linear_to_srgb(values).tolist() == [0, f32(np.float32(12.92) * np.float32(0.002)),
                                                         f32(np.power(np.float32(0.5), np.float32(5) / np.float32(12)) * np.float32(1.055) - np.float32(0.055)),
                                                         1, -f32(np.power(np.float32(0.5), np.float32(5) / np.float32(12)) * np.float32(1.055) - np.float32(0.055))]
