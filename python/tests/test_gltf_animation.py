import json
import struct

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import animx
from resonite_assets.animations import KeyframeInterpolation
from resonite_assets.binary import AssetFormatError
from resonite_assets.compression import AssetEncoding
from resonite_assets.conversion import ConversionLoss, LossRefusedError
from resonite_assets.gltf import GltfAnimationOptions, GltfFile, to_animation

CASES = json.loads(fixture_path("gltf/cases.json").read_text(encoding="utf-8"))["animations"]


def converted(name, allow=None, animation_index=None, animation_name=None):
    case = next(case for case in CASES if case["input"] == f"animation_{name}.glb")
    options = GltfAnimationOptions(animation_index=animation_index, animation_name=animation_name,
                                   allowed_losses=case["allow"] if allow is None else allow)
    return to_animation.convert(GltfFile.read(fixture_bytes(f"gltf/animation_{name}.glb"), None), options)


@pytest.mark.parametrize("case", CASES, ids=lambda case: case["input"])
def test_every_case_converts_to_its_animx_with_the_listed_losses_targets_and_warnings(case):
    options = GltfAnimationOptions(allowed_losses=case["allow"], subdivide_linear_rotations=case["subdivide_linear_rotations"])
    conversion = to_animation.convert_file(fixture_path(f"gltf/{case['input']}"), options)

    assert animx.to_bytes(conversion.animation, AssetEncoding.PLAIN) == fixture_bytes(f"gltf/{case['output']}")
    assert {loss.name: loss.count for loss in conversion.losses} == case["losses"]
    assert len(conversion.warnings) == case["warnings"]
    assert conversion.added_rotation_keys == case["added_rotation_keys"]
    assert [{"node": target.node_index, "name": target.node_name, "path": target.path.value, "morph_target": target.morph_target_index,
             "morph_name": target.morph_target_name} for target in conversion.targets] == case["targets"]


def test_a_step_channel_holds_and_a_cubic_channel_keeps_its_control_points():
    conversion = converted("step_and_cubic")
    spline, rotation, steps = conversion.animation.tracks

    assert spline.shared_interpolation == KeyframeInterpolation.CubicBezier
    assert [(pair.left, pair.right) for pair in spline.tangents] == [((0, 0, 0), (-1, 2, 3)), ((-1, 4, 7), (-3, 6, 6)), ((-5, 0, 0), (-6, 0, 0))]
    assert [(pair.left, pair.right) for pair in rotation.tangents] == [((0, 0, 0, 1), (3, 0, 0, 1)), ((1, 3, 0, 0), (1, 0, 0, 0))]
    assert steps.shared_interpolation == KeyframeInterpolation.Hold
    assert conversion.animation.global_duration == 6


def test_losses_are_counted_and_refused_unless_allowed():
    with pytest.raises(LossRefusedError) as refused:
        converted("lossy", allow=[])

    assert refused.value.losses == [ConversionLoss(to_animation.ANIMATION_POINTER_CHANNELS, 1), ConversionLoss(to_animation.CHANNELS_WITHOUT_NODE, 1),
                                    ConversionLoss(to_animation.ROTATION_LINEAR_NLERP, 1)]


def test_a_file_with_several_animations_needs_a_choice():
    document = json.loads(json.dumps(GltfFile.read(fixture_bytes("gltf/animation_transforms_linear.glb"), None).root))
    document["animations"].append({**document["animations"][0], "name": "Second"})
    file = GltfFile(document, [GltfFile.read(fixture_bytes("gltf/animation_transforms_linear.glb"), None).buffer(0)])

    with pytest.raises(ValueError):
        to_animation.convert(file)
    assert to_animation.convert(file, GltfAnimationOptions(animation_name="Second")).animation.name == "Second"
    assert "converted alone" in to_animation.convert(file, GltfAnimationOptions(animation_index=0)).warnings[0]


@pytest.mark.parametrize("change", ["negative_time", "decreasing_time", "unknown_interpolation", "unknown_path", "missing_sampler", "no_animation"])
def test_a_broken_animation_is_refused(change):
    reference = GltfFile.read(fixture_bytes("gltf/animation_transforms_linear.glb"), None)
    document = json.loads(json.dumps(reference.root))
    animation = document["animations"][0]
    accessors = document["accessors"]
    if change == "negative_time":
        accessors[0]["min"] = [-1]
        buffer = bytearray(reference.buffer(0))
        view = document["bufferViews"][accessors[0]["bufferView"]]
        buffer[view["byteOffset"]:view["byteOffset"] + 4] = struct.pack("<f", -1.0)
        reference = GltfFile(document, [bytes(buffer)])
    elif change == "decreasing_time":
        buffer = bytearray(reference.buffer(0))
        view = document["bufferViews"][accessors[0]["bufferView"]]
        buffer[view["byteOffset"] + 8:view["byteOffset"] + 12] = struct.pack("<f", 0.25)
        reference = GltfFile(document, [bytes(buffer)])
    elif change == "unknown_interpolation":
        animation["samplers"][0]["interpolation"] = "BEZIER"
    elif change == "unknown_path":
        animation["channels"][0]["target"]["path"] = "color"
    elif change == "missing_sampler":
        animation["channels"][0]["sampler"] = 9
    else:
        del document["animations"]
    file = reference if change in ("negative_time", "decreasing_time") else GltfFile(document, [reference.buffer(0)])

    with pytest.raises(AssetFormatError):
        to_animation.convert(file)


def test_the_nlerp_deviation_is_zero_for_equal_rotations_and_grows_with_the_angle():
    import math

    def turned(degrees):
        half = math.radians(degrees) / 2
        return (0.0, math.sin(half), 0.0, math.cos(half))

    assert to_animation.nlerp_deviation_radians((0, 0, 0, 1), (0, 0, 0, 1)) == pytest.approx(0, abs=1e-12)
    small = to_animation.nlerp_deviation_radians((0, 0, 0, 1), turned(10))
    wide = to_animation.nlerp_deviation_radians((0, 0, 0, 1), turned(120))
    assert small < 1e-3 and wide > 20 * small
