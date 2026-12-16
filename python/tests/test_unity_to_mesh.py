import json
import math
import re

import numpy as np
import pytest
from conftest import fixture_path

from resonite_assets import meshes
from resonite_assets.binary import AssetFormatError
from resonite_assets.meshes import ColorProfile
from resonite_assets.unity import (AssetBytes, UnityHumanDescription, UnityMesh, UnityMeshOptions, UnityPackage, UnityProject,
                                   UnitySceneGraph, bone_paths, unity_mesh_to_mesh)

MANIFEST = json.loads(fixture_path("unity/cases.json").read_text(encoding="utf-8"))
TOLERANCE = 1e-6
PROFILES = {"Linear": ColorProfile.Linear, "sRGB": ColorProfile.sRGB}


def options_of(case_options):
    return UnityMeshOptions(case_options.get("bone_names"), PROFILES[case_options.get("vertex_colour_profile", "Linear")])


def convert_case(case):
    return unity_mesh_to_mesh(UnityMesh.read_file(fixture_path("unity/" + case["file"])), options_of(case["options"]))


def rows(array):
    return None if array is None else np.asarray(array).tolist()


def summary(mesh):
    """The converted Mesh in the shape the outline is worked out in."""
    bindings = None
    if mesh.bone_indices is not None:
        bindings = [{"bone_indices": indices, "weights": weights} for indices, weights in zip(mesh.bone_indices.tolist(), mesh.bone_weights.tolist())]
    return {
        "positions": rows(mesh.positions), "normals": rows(mesh.normals), "tangents": rows(mesh.tangents), "colors": rows(mesh.colors),
        "color_profile": mesh.color_profile.name,
        "uv_channels": [{"dimension": channel.dimension, "values": channel.values.tolist()} for channel in mesh.uv_channels],
        "bone_bindings": bindings,
        "submeshes": [{"topology": submesh.topology.name, "indices": submesh.indices.tolist()} for submesh in mesh.submeshes],
        "bones": [{"name": bone.name, "bind_pose": list(bone.bind_pose)} for bone in mesh.bones],
        "blend_shapes": [{"name": shape.name, "storage": shape.storage.name, "has_normals": shape.has_normals, "has_tangents": shape.has_tangents,
                          "frames": [{"weight": frame.weight, "ranges": [[item.data_index, item.start_vertex, item.length] for item in frame.ranges],
                                      "position_deltas": rows(frame.position_deltas)} for frame in shape.frames]} for shape in mesh.blend_shapes],
    }


def assert_close(actual, expected, where="mesh"):
    if isinstance(expected, dict):
        assert actual.keys() == expected.keys(), where
        for key in expected:
            assert_close(actual[key], expected[key], f"{where}.{key}")
    elif isinstance(expected, list):
        assert isinstance(actual, list) and len(actual) == len(expected), f"{where}: {len(actual)} entries, expected {len(expected)}"
        for index, (item, wanted) in enumerate(zip(actual, expected)):
            assert_close(item, wanted, f"{where}[{index}]")
    elif isinstance(expected, (int, float)) and not isinstance(expected, bool):
        assert math.isclose(actual, expected, abs_tol=TOLERANCE), f"{where}: {actual}, expected {expected}"
    else:
        assert actual == expected, where


@pytest.mark.parametrize("case", MANIFEST["mesh_conversions"], ids=lambda case: case["file"])
def test_a_unity_mesh_converts_to_the_library_mesh_worked_out_by_hand(case):
    assert_close(summary(convert_case(case)), case["mesh"])


@pytest.mark.parametrize("case", MANIFEST["mesh_conversions"], ids=lambda case: case["file"])
def test_a_converted_mesh_survives_a_meshx_round_trip(case):
    mesh = convert_case(case)
    assert_close(summary(meshes.read(meshes.to_bytes(mesh))), summary(mesh))


@pytest.mark.parametrize("case", MANIFEST["mesh_conversion_refusals"], ids=lambda case: case["file"].split("/")[-1] + str(case["options"]))
def test_a_unity_mesh_the_library_cannot_hold_is_refused_by_name(case):
    with pytest.raises(AssetFormatError, match=re.escape(case["message"])):
        convert_case(case)


@pytest.mark.parametrize("path,expected", MANIFEST["unity_written_path_hashes"].items())
def test_a_path_hashes_to_the_number_unity_wrote(path, expected):
    assert bone_paths.hash_path(path) == expected


@pytest.mark.parametrize("case", MANIFEST["bone_path_cases"], ids=lambda case: str(case["candidates"]))
def test_bone_names_come_from_the_candidate_paths_that_hash_to_the_stored_hashes(case):
    mesh = UnityMesh.read_file(fixture_path("unity/" + case["file"]))
    if "refusal" in case:
        with pytest.raises(AssetFormatError, match=re.escape(case["refusal"])):
            bone_paths.bone_names(mesh, case["candidates"])
        if "paths" in case:
            assert bone_paths.resolve(mesh, case["candidates"]) == case["paths"]
        return
    assert bone_paths.resolve(mesh, case["candidates"]) == case["paths"]
    assert bone_paths.bone_names(mesh, case["candidates"]) == case["names"]


def test_a_skeleton_gives_its_paths_from_every_ancestor_down():
    description = UnityHumanDescription.read_file(fixture_path("unity/legacy/Human.fbx.meta"))
    assert sorted(bone_paths.skeleton_paths(description)) == ["Character", "Character/Hips", "Hips"]


def test_a_scene_gives_the_paths_of_its_objects_from_every_ancestor_down():
    case = next(case for case in MANIFEST["scenes"] if case["asset"].endswith("Main.unity"))
    project = UnityProject.from_packages(UnityPackage.read_file(fixture_path("unity/" + case["package"]), AssetBytes.TEXT_SERIALIZED))
    graph = UnitySceneGraph.resolve_path(project, case["asset"])
    paths = [outline["path"] for outline in case["objects"]] + [attached["path"] for attached in case["attached_to_models"]]
    expected = sorted(path for whole in paths for path in bone_paths.suffix_paths(whole.split("/")))
    assert sorted(bone_paths.scene_paths(graph)) == expected


def test_a_hash_list_that_is_not_whole_hex_values_is_refused():
    mesh = UnityMesh.read_file(fixture_path("unity/legacy/ConvertSkinnedRoot.asset"))
    broken = type(mesh)(**{**mesh.__dict__, "bone_name_hashes": mesh.bone_name_hashes[:-1]})
    with pytest.raises(AssetFormatError, match="not a whole number of 32 bit hex values"):
        bone_paths.bone_hashes(broken)
