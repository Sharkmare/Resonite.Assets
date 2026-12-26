import json
import math

import pytest
from conftest import fixture_path

from resonite_assets import meshes
from resonite_assets.animations import CurveTrack, Keyframe, KeyframeInterpolation
from resonite_assets.binary import AssetFormatError
from resonite_assets.conversion import ConversionLoss, LossRefusedError
from resonite_assets.fbx import FbxAnimationOptions, FbxAnimationProperty, FbxDocument, FbxMeshOptions, FbxSceneFile, to_mesh
from resonite_assets.gltf import from_mesh

DOUBLE_TOLERANCE = 1e-9
FLOAT_TOLERANCE = 1e-6
DOUBLE_KEYS = {"local", "geometric", "transform", "transformLink", "weights", "matrix", "unitScaleFactor", "start", "stop"}
GOLDEN = json.loads(fixture_path("fbx/scene_reading.json").read_text(encoding="utf-8"))
SCENE_NAMES = list(GOLDEN["scenes"])
ALL_LOSSES = FbxSceneFile.ANIMATION_LOSS_NAMES


def read(name):
    return FbxSceneFile.read_file(fixture_path(f"fbx/{name}.fbx"))


def converted(name, options=None):
    return read(name).convert_animation(options or FbxAnimationOptions(allowed_losses=ALL_LOSSES))


def ascii_scene(objects, connections=""):
    return FbxSceneFile.read(FbxDocument.read(f"Objects:  {{\n{objects}}}\nConnections:  {{\n{connections}}}\n".encode("utf-8")))


def assert_matches(actual, expected, path="", tolerance=FLOAT_TOLERANCE):
    if isinstance(expected, dict):
        assert isinstance(actual, dict) and set(actual) == set(expected), f"{path}: keys {sorted(actual)} against {sorted(expected)}"
        for key, value in expected.items():
            assert_matches(actual[key], value, f"{path}.{key}", DOUBLE_TOLERANCE if key in DOUBLE_KEYS else tolerance)
    elif isinstance(expected, list):
        assert isinstance(actual, list) and len(actual) == len(expected), f"{path}: {len(actual)} entries against {len(expected)}"
        for index, value in enumerate(expected):
            assert_matches(actual[index], value, f"{path}[{index}]", tolerance)
    elif isinstance(expected, float) or (isinstance(expected, int) and not isinstance(expected, bool) and isinstance(actual, float)):
        assert abs(actual - expected) <= tolerance * max(1.0, abs(expected)), f"{path}: {actual} against {expected}"
    else:
        assert actual == expected, f"{path}: {actual!r} against {expected!r}"


def describe_model(model):
    return {
        "name": model.name, "kind": model.kind, "parent": model.parent.name if model.parent else None,
        "local": model.local_matrix, "geometric": model.geometric_matrix,
        "position": list(model.engine_transform.position), "rotation": list(model.engine_transform.rotation),
        "scale": list(model.engine_transform.scale), "hasShear": model.has_shear,
        "geometry": None if model.geometry is None else {"name": model.geometry.name, "polygons": model.geometry.polygon_count},
        "materials": [material.name for material in model.materials],
    }


def describe_material(material):
    return {
        "name": material.name, "shadingModel": material.shading_model, "propertyNames": sorted(material.properties),
        "textures": [{"slot": link.slot, "name": link.texture.name, "fileName": link.texture.file_name,
                      "relativeFileName": link.texture.relative_file_name} for link in material.textures],
    }


def describe_skin(skin):
    return {
        "mesh": skin.mesh.name,
        "clusters": [{"joint": cluster.joint.name, "transform": cluster.transform, "transformLink": cluster.transform_link,
                      "controlPoints": cluster.control_points.tolist(), "weights": cluster.weights.tolist()} for cluster in skin.clusters],
        "bindPoses": [{"name": pose.name, "entries": [{"model": entry.model.name, "matrix": entry.matrix} for entry in pose.entries]}
                      for pose in skin.bind_poses],
    }


def describe_scene(name):
    file = read(name)
    settings = file.settings
    return {
        "settings": {"upAxis": settings.up_axis, "frontAxis": settings.front_axis, "coordAxis": settings.coord_axis,
                     "unitScaleFactor": settings.unit_scale_factor, "timeMode": settings.time_mode},
        "models": [describe_model(model) for model in file.models],
        "roots": [model.name for model in file.roots],
        "materials": [describe_material(material) for material in file.materials],
        "skins": [describe_skin(skin) for skin in file.skins],
        "stacks": [{"name": stack.name, "layers": stack.layer_count, "curveNodes": stack.curve_node_count,
                    "start": stack.local_start_seconds, "stop": stack.local_stop_seconds} for stack in file.animation_stacks],
    }


def describe_losses(losses):
    return [{"name": loss.name, "count": loss.count} for loss in losses]


def describe_track(track, target):
    return {
        "node": track.node, "property": track.property_name, "target": target.property.value, "model": target.model.name,
        "interpolations": [track.interpolation_at(index).name for index in range(track.frame_count)],
        "keys": [{"time": key.time, "value": list(key.value) if isinstance(key.value, tuple) else [key.value]} for key in track.keyframes],
    }


def describe_animation_case(name, options):
    file = read(name)
    try:
        conversion = file.convert_animation(options)
    except LossRefusedError as refused:
        return {"refused": "loss", "losses": describe_losses(refused.losses)}
    except AssetFormatError:
        return {"refused": "invalid-data"}
    except ValueError:
        return {"refused": "argument"}
    except NotImplementedError:
        return {"refused": "not-supported"}
    return {
        "name": conversion.animation.name, "duration": conversion.animation.global_duration,
        "tracks": [describe_track(conversion.animation.tracks[target.track_index], target) for target in conversion.targets],
        "losses": describe_losses(conversion.losses), "warningCount": len(conversion.warnings),
    }


def option_set(case):
    return {
        "allowed": FbxAnimationOptions(allowed_losses=ALL_LOSSES),
        "no stack": FbxAnimationOptions(allowed_losses=ALL_LOSSES),
        "second": FbxAnimationOptions(stack_name="Second"),
        "first by index": FbxAnimationOptions(stack_index=0),
    }.get(case, FbxAnimationOptions())


@pytest.mark.parametrize("name", SCENE_NAMES)
def test_scene_reading_matches_the_golden_file(name):
    assert_matches(describe_scene(name), GOLDEN["scenes"][name], name)


@pytest.mark.parametrize("entry", GOLDEN["animations"], ids=lambda entry: f"{entry['file']} {entry['case']}")
def test_animation_conversion_matches_the_golden_file(entry):
    expected = {key: value for key, value in entry.items() if key not in ("file", "case")}
    assert_matches(describe_animation_case(entry["file"], option_set(entry["case"])), expected, entry["file"])


def test_the_golden_file_lists_every_scene_the_tests_read():
    assert len(SCENE_NAMES) == 11
    assert len(GOLDEN["animations"]) == 11


def test_model_tree_keeps_its_parents_and_roots():
    file = read("scene_transforms")

    assert len(file.models) == 8
    assert len(file.roots) == 7
    child = next(model for model in file.models if model.name == "Child")
    assert child.parent.name == "Parent"
    assert len(child.parent.children) == 1 and child.parent.children[0] is child


def test_local_matrix_is_translation_then_rotation_then_scale():
    parent = next(model for model in read("scene_transforms").models if model.name == "Parent")
    expected = [0, 0, 2, 3, 0, 2, 0, 0, -2, 0, 0, 0, 0, 0, 0, 1]

    for index in range(16):
        assert abs(expected[index] - parent.local_matrix[index]) < DOUBLE_TOLERANCE, f"entry {index}: {parent.local_matrix[index]}"
    assert parent.engine_transform.position == (-3.0, 0.0, 0.0)
    assert parent.engine_transform.scale == (2.0, 2.0, 2.0)
    assert parent.engine_transform.rotation[1] == pytest.approx(-math.sqrt(0.5), abs=1e-6)
    assert parent.engine_transform.rotation[3] == pytest.approx(math.sqrt(0.5), abs=1e-6)


def test_pre_rotation_turns_before_the_rotation_and_the_mirror_flips_the_axis():
    child = next(model for model in read("scene_transforms").models if model.name == "Child")

    assert child.engine_transform.position == (-1.0, 2.0, 3.0)
    assert child.engine_transform.rotation[2] == pytest.approx(-math.sin(math.pi / 8), abs=1e-6)
    assert child.engine_transform.rotation[3] == pytest.approx(math.cos(math.pi / 8), abs=1e-6)
    assert not child.has_shear


def test_spheric_rotation_order_is_refused_by_name():
    with pytest.raises(NotImplementedError, match="Spheric"):
        ascii_scene('''    Model: 1, "Model::Bone", "LimbNode" {
        Properties70:  {
            P: "RotationOrder", "enum", "", "",6
        }
    }
''')


def test_skin_names_each_cluster_joint_with_its_vertices_and_bind_matrices():
    skins = read("blender_skinned").skins

    assert len(skins) == 1
    skin = skins[0]
    assert skin.mesh.name == "Body"
    assert [cluster.joint.name for cluster in skin.clusters] == ["Lower", "Upper"]
    assert all(len(cluster.control_points) == len(cluster.weights) for cluster in skin.clusters)
    assert all(len(cluster.transform_link) == 16 for cluster in skin.clusters)
    assert any(entry.model.name == "Lower" for entry in skin.bind_poses[0].entries)
    assert len(skin.bind_poses) == 1


def test_material_keeps_its_properties_and_belongs_to_the_model_that_uses_it():
    file = read("blender_polygons")

    assert [material.name for material in file.models[0].materials] == ["First", "Second"]
    assert all(material.shading_model == "Phong" for material in file.materials)
    assert "DiffuseColor" in file.materials[0].properties


def test_every_key_of_a_model_is_kept_at_its_time_in_the_mirrored_space():
    conversion = converted("scene_animation")
    scale = next(target for target in conversion.targets if target.model.name == "Hand" and target.property == FbxAnimationProperty.SCALE)

    assert conversion.animation.name == "Wave"
    assert conversion.animation.global_duration == 2.0
    keys = conversion.animation.tracks[scale.track_index]
    assert keys.keyframes == [Keyframe(0.0, (1.0, 1.0, 1.0)), Keyframe(1.0, (1.0, 2.0, 1.0))]
    position = next(target for target in conversion.targets if target.model.name == "Bone" and target.property == FbxAnimationProperty.TRANSLATION)
    assert conversion.animation.tracks[position.track_index].keyframes[-1].value == (-0.5, 3.0, -1.0)


def test_motion_the_keys_cannot_repeat_between_them_is_refused_unless_allowed():
    with pytest.raises(LossRefusedError) as refused:
        converted("scene_animation", FbxAnimationOptions())

    assert any(loss.name == FbxSceneFile.BETWEEN_KEY_MOTION and loss.count > 0 for loss in refused.value.losses)
    assert any(loss.name == FbxSceneFile.BETWEEN_KEY_MOTION for loss in converted("scene_animation").losses)


def test_cubic_key_is_refused_by_name_and_plays_linear_when_allowed():
    with pytest.raises(LossRefusedError) as refused:
        converted("scene_cubic_key", FbxAnimationOptions())
    allowed = converted("scene_cubic_key")

    assert refused.value.losses == [ConversionLoss(FbxSceneFile.CUBIC_TANGENTS, 2)]
    assert allowed.animation.tracks[0].shared_interpolation == KeyframeInterpolation.Linear
    assert allowed.warnings


def test_key_before_time_zero_is_refused_unless_the_shift_is_allowed():
    with pytest.raises(LossRefusedError):
        converted("scene_negative_time", FbxAnimationOptions())
    shifted = converted("scene_negative_time").animation.tracks[0]

    assert isinstance(shifted, CurveTrack)
    assert [key.time for key in shifted.keyframes] == [0.0, 1.5]


def test_several_stacks_need_a_choice():
    file = read("scene_two_stacks")

    with pytest.raises(ValueError, match="choose one"):
        file.convert_animation()
    second = file.convert_animation(FbxAnimationOptions(stack_name="Second")).animation.tracks[0]
    assert second.keyframes[-1].value == (-2.0, 0.0, 0.0)


def test_file_without_a_stack_is_refused_as_invalid_data():
    with pytest.raises(AssetFormatError, match="no animation stack"):
        read("blender_skinned").convert_animation()


def test_inherit_type_other_than_the_default_is_refused_by_name():
    with pytest.raises(NotImplementedError, match="fbx-inherit-type"):
        ascii_scene('''    Model: 1, "Model::Bone", "LimbNode" {
        Properties70:  {
            P: "InheritType", "enum", "", "",0
        }
    }
''')


def test_inactive_rotation_is_refused_by_name():
    with pytest.raises(NotImplementedError, match="fbx-rotation-inactive"):
        ascii_scene('''    Model: 1, "Model::Bone", "LimbNode" {
        Properties70:  {
            P: "RotationActive", "bool", "", "",0
        }
    }
''')


def test_stack_with_two_layers_is_refused_by_name():
    file = ascii_scene('''    AnimationStack: 10, "AnimStack::Both", "" {
    }
    AnimationLayer: 11, "AnimLayer::One", "" {
    }
    AnimationLayer: 12, "AnimLayer::Two", "" {
    }
''', 'C: "OO", 11, 10\nC: "OO", 12, 10\n')

    with pytest.raises(NotImplementedError, match="fbx-animation-layers"):
        file.convert_animation()


def test_scene_reads_the_same_from_a_document_and_from_a_path():
    path = fixture_path("fbx/scene_transforms.fbx")

    from_path = FbxSceneFile.read_file(path)
    from_document = FbxSceneFile.read(FbxDocument.read_file(path))

    assert [model.local_matrix for model in from_path.models] == [model.local_matrix for model in from_document.models]


def _number_edge(operation: str, path):
    if operation == "gltf-export":
        from_mesh.convert(meshes.read_file(path), from_mesh.MeshGltfOptions(allowed_losses=from_mesh.LOSS_NAMES))
    elif operation == "fbx-mesh":
        to_mesh.convert_file(path, FbxMeshOptions(allowed_losses=to_mesh.LOSS_NAMES))
    else:
        FbxSceneFile.read_file(path).convert_animation(FbxAnimationOptions(allowed_losses=ALL_LOSSES))


def test_number_edges_that_no_command_reaches():
    folder = fixture_path("number_edges/geometry")
    for case in json.loads((folder / "library_cases.json").read_text(encoding="utf-8"))["cases"]:
        with pytest.raises(AssetFormatError) as refusal:
            _number_edge(case["operation"], folder / case["input"])
        for part in case["stderr"]:
            assert part in str(refusal.value), case["name"]
