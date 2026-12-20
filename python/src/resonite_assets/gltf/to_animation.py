from __future__ import annotations

import enum
import math
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..animations import Animation, AnimationTrack, CurveTrack, Keyframe, KeyframeInterpolation, Tangents
from ..binary import AssetFormatError
from ..conversion import ConversionLoss, LossLedger
from ..values import ElementType
from .file import GltfFile
from .to_mesh import target_names

ROTATION_LINEAR_NLERP = "rotation-linear-nlerp"
ANIMATION_POINTER_CHANNELS = "animation-pointer-channels"
CHANNELS_WITHOUT_NODE = "channels-without-node"
LOSS_NAMES = (ANIMATION_POINTER_CHANNELS, CHANNELS_WITHOUT_NODE, ROTATION_LINEAR_NLERP)

POSITION_PROPERTY = "Position"
ROTATION_PROPERTY = "Rotation"
SCALE_PROPERTY = "Scale"
BLEND_SHAPE_PROPERTY_PREFIX = "BlendShape/"

# Radians below which one segment's nlerp and slerp read the same in float32.
NLERP_NOISE_RADIANS = 1e-6
_NLERP_SAMPLES = 512
_THIRD = np.float32(3)


class GltfAnimationPath(enum.Enum):
    TRANSLATION = "translation"
    ROTATION = "rotation"
    SCALE = "scale"
    WEIGHTS = "weights"


@dataclass
class GltfAnimationOptions:
    animation_index: int | None = None
    animation_name: str | None = None
    allowed_losses: tuple[str, ...] | list[str] = ()
    # Adds slerp keys inside linear rotation segments so nlerp keeps the file's motion.
    subdivide_linear_rotations: bool = False


# What a track animates: the glTF node by index and name, and for morph weights the target it drives.
@dataclass(frozen=True)
class GltfAnimationTarget:
    track_index: int
    node_index: int
    node_name: str
    path: GltfAnimationPath
    morph_target_index: int | None = None
    morph_target_name: str | None = None


@dataclass
class GltfAnimationConversion:
    animation: Animation
    targets: list[GltfAnimationTarget]
    losses: list[ConversionLoss]
    warnings: list[str] = field(default_factory=list)
    # The slerp keys subdivide_linear_rotations added inside linear rotation segments.
    added_rotation_keys: int = 0


def convert_file(path: str | Path, options: GltfAnimationOptions | None = None) -> GltfAnimationConversion:
    return convert(GltfFile.read_file(path), options)


def convert(file: GltfFile, options: GltfAnimationOptions | None = None) -> GltfAnimationConversion:
    options = options or GltfAnimationOptions()
    ledger = LossLedger(LOSS_NAMES, options.allowed_losses)
    animation_index = _select_animation(file, options)
    description = file.item("animations", animation_index)
    converter = _Converter(file, description, ledger, options.subdivide_linear_rotations)
    converter.run()
    losses = ledger.require_allowed()
    if not converter.tracks:
        raise AssetFormatError(f"Animation {animation_index} has no channel this conversion can hold.")
    name = _name_of(description) or f"animations[{animation_index}]"
    animation = Animation(name=name, tracks=converter.tracks)
    animation.global_duration = animation.max_track_duration
    return GltfAnimationConversion(animation, converter.targets, losses, _warnings(file, animation_index, converter), converter.subdivision_keys)


def _warnings(file: GltfFile, animation_index: int, converter: "_Converter") -> list[str]:
    warnings = []
    if file.count("animations") > 1:
        warnings.append(f"Animation {animation_index} is converted alone; the file has {file.count('animations')}.")
    if converter.sign_flips:
        subject = "rotation key has its sign flipped" if converter.sign_flips == 1 else "rotation keys have their signs flipped"
        warnings.append(f"{converter.sign_flips} {subject} to stay in the hemisphere of the key before, "
                        "which is the same rotation and makes the engine's nlerp take the short way.")
    if converter.equal_time_steps:
        subject = "key shares its time" if converter.equal_time_steps == 1 else "keys share their time"
        warnings.append(f"{converter.equal_time_steps} {subject} with the key before; the file's order is kept.")
    if converter.duplicate_tracks:
        subject = "track repeats a node and property" if converter.duplicate_tracks == 1 else "tracks repeat a node and property"
        warnings.append(f"{converter.duplicate_tracks} {subject} of an earlier track; both are kept, told apart by their node index.")
    if converter.subdivision_keys:
        subject = "slerp key was" if converter.subdivision_keys == 1 else "slerp keys were"
        warnings.append(f"{converter.subdivision_keys} {subject} added inside linear rotation segments, "
                        "so the engine's nlerp stays within a millionth of a radian of glTF's slerp.")
    if converter.largest_nlerp_deviation_radians > 0:
        warnings.append("Linear rotation keys play as nlerp in the engine and as slerp in glTF; "
                        f"the paths part by at most {_format_degrees(math.degrees(converter.largest_nlerp_deviation_radians))} degrees.")
    return warnings


# The format .NET's "0.####" gives: at most four decimals and no trailing zeros.
def _format_degrees(degrees: float) -> str:
    text = f"{round(degrees, 4):.4f}".rstrip("0").rstrip(".")
    return text if text not in ("", "-0") else "0"


def _name_of(element: dict) -> str:
    return element.get("name") or ""


def _select_animation(file: GltfFile, options: GltfAnimationOptions) -> int:
    count = file.count("animations")
    if options.animation_index is not None:
        if 0 <= options.animation_index < count:
            return options.animation_index
        raise ValueError(f"Animation {options.animation_index} does not exist; the file has {count}.")
    if options.animation_name is not None:
        matches = [candidate for candidate in range(count) if _name_of(file.item("animations", candidate)) == options.animation_name]
        if len(matches) == 1:
            return matches[0]
        raise ValueError(f"{len(matches)} animations are named '{options.animation_name}'.")
    if count == 1:
        return 0
    if count == 0:
        raise AssetFormatError("The file has no animations.")
    listed = ", ".join(f"{candidate}: '{_name_of(file.item('animations', candidate))}'" for candidate in range(count))
    raise ValueError(f"The file has {count} animations ({listed}); choose one by index or name.")


def _dot(first: tuple, second: tuple) -> np.float32:
    return np.float32(first[0]) * np.float32(second[0]) + np.float32(first[1]) * np.float32(second[1]) \
        + np.float32(first[2]) * np.float32(second[2]) + np.float32(first[3]) * np.float32(second[3])


# The most the nlerp path between two unit quaternions strays from slerp, as an angle.
def nlerp_deviation_radians(start: tuple, end: tuple) -> float:
    return _nlerp_deviation_for_arc(_half_arc(start, end))


# The angle between two quaternions on the unit sphere, half the turn between the rotations they are.
def _half_arc(start: tuple, end: tuple) -> float:
    return math.acos(min(1.0, abs(float(start[0]) * float(end[0]) + float(start[1]) * float(end[1]) + float(start[2]) * float(end[2])
                                  + float(start[3]) * float(end[3]))))


# The fewest equal parts of a segment whose nlerp stays within the limit.
def parts_within(arc: float, limit_radians: float) -> int:
    parts = 1
    while _nlerp_deviation_for_arc(arc / parts) > limit_radians:
        parts += 1
    return parts


# glTF's spherical interpolation in double, rounded to float32.
def slerp(start: tuple, end: tuple, arc: float, along: float) -> tuple:
    sine = math.sin(arc)
    start_weight = math.sin((1 - along) * arc) / sine
    end_weight = math.sin(along * arc) / sine
    return tuple(float(np.float32(start_weight * float(first) + end_weight * float(second))) for first, second in zip(start, end))


def _nlerp_deviation_for_arc(arc: float) -> float:
    largest = 0.0
    for sample in range(1, _NLERP_SAMPLES):
        fraction = sample / _NLERP_SAMPLES
        along = math.atan2(fraction * math.sin(arc), (1 - fraction) + fraction * math.cos(arc))
        largest = max(largest, abs(along - fraction * arc))
    return 2 * largest


def _offset(value: tuple, tangent: tuple, scale: np.float32, sign: int) -> tuple:
    return tuple(float(np.float32(component) + np.float32(sign) * np.float32(slope) * scale) for component, slope in zip(value, tangent))


class _Converter:
    def __init__(self, file: GltfFile, animation: dict, ledger: LossLedger, subdivide_linear_rotations: bool = False):
        self.file = file
        self.subdivide_linear_rotations = subdivide_linear_rotations
        self.subdivision_keys = 0
        self.animation = animation
        self.ledger = ledger
        self.tracks: list[AnimationTrack] = []
        self.targets: list[GltfAnimationTarget] = []
        self.sign_flips = 0
        self.equal_time_steps = 0
        self.duplicate_tracks = 0
        self.largest_nlerp_deviation_radians = 0.0

    def run(self) -> None:
        channels, samplers = self.animation.get("channels"), self.animation.get("samplers")
        if not isinstance(channels, list):
            raise AssetFormatError("The animation has no channels.")
        if not isinstance(samplers, list):
            raise AssetFormatError("The animation has no samplers.")
        for channel_index, channel in enumerate(channels):
            self._add_channel(channel, samplers, channel_index)

    def _add_channel(self, channel: dict, samplers: list, channel_index: int) -> None:
        target = channel["target"]
        path = target["path"]
        if path == "pointer":
            self.ledger.add(ANIMATION_POINTER_CHANNELS)
            return
        if "node" not in target:
            self.ledger.add(CHANNELS_WITHOUT_NODE)
            return
        sampler = channel["sampler"]
        if not 0 <= sampler < len(samplers):
            raise AssetFormatError(f"Channel {channel_index} names sampler {sampler}; the animation has {len(samplers)}.")
        node = target["node"]
        node_description = self.file.item("nodes", node)
        # Assimp names an unnamed node after its place in the file.
        node_name = _name_of(node_description) or f"nodes[{node}]"
        sampler_description = samplers[sampler]
        interpolation_name = sampler_description.get("interpolation", "LINEAR")
        interpolation = {"LINEAR": KeyframeInterpolation.Linear, "STEP": KeyframeInterpolation.Hold,
                         "CUBICSPLINE": KeyframeInterpolation.CubicBezier}.get(interpolation_name)
        if interpolation is None:
            raise AssetFormatError(f"Channel {channel_index} has the interpolation '{interpolation_name}'.")
        times = self.file.read_floats(sampler_description["input"])
        output = self.file.read_floats(sampler_description["output"])
        self._check_times(times, channel_index)
        outputs_per_key = 3 if interpolation == KeyframeInterpolation.CubicBezier else 1
        if len(times) == 0:
            raise AssetFormatError(f"Channel {channel_index} has no keys.")
        if interpolation == KeyframeInterpolation.CubicBezier and len(times) < 2:
            raise AssetFormatError(f"Channel {channel_index} is a cubic spline of {len(times)} key; glTF needs at least two.")
        if path == "translation":
            self._add_vector(node, node_name, GltfAnimationPath.TRANSLATION, POSITION_PROPERTY, times, output, interpolation,
                             outputs_per_key, channel_index, mirror=True)
        elif path == "scale":
            self._add_vector(node, node_name, GltfAnimationPath.SCALE, SCALE_PROPERTY, times, output, interpolation,
                             outputs_per_key, channel_index, mirror=False)
        elif path == "rotation":
            self._add_rotation(node, node_name, times, output, interpolation, outputs_per_key, channel_index)
        elif path == "weights":
            self._add_weights(node, node_name, node_description, times, output, interpolation, outputs_per_key, channel_index)
        else:
            raise AssetFormatError(f"Channel {channel_index} animates '{path}'.")

    def _check_times(self, times: np.ndarray, channel_index: int) -> None:
        for index, time in enumerate(times):
            if not math.isfinite(time) or time < 0:
                raise AssetFormatError(f"Channel {channel_index} key {index} is at time {time}; glTF times are finite and not negative.")
            if index > 0 and time < times[index - 1]:
                raise AssetFormatError(f"Channel {channel_index} key {index} is at time {time}, before the key ahead of it at {times[index - 1]}.")
            if index > 0 and time == times[index - 1]:
                self.equal_time_steps += 1

    def _register(self, track: AnimationTrack, node: int, node_name: str, property_name: str, path: GltfAnimationPath,
                  morph_index: int | None, morph_name: str | None) -> None:
        track.node = node_name
        track.property_name = property_name
        if any(existing.node == node_name and existing.property_name == property_name for existing in self.tracks):
            self.duplicate_tracks += 1
        self.targets.append(GltfAnimationTarget(len(self.tracks), node, node_name, path, morph_index, morph_name))
        self.tracks.append(track)

    def _add_vector(self, node, node_name, path, property_name, times, output, interpolation, outputs_per_key, channel_index, mirror) -> None:
        _require_output(output, len(times) * outputs_per_key * 3, channel_index, "vec3")

        def element(slot: int) -> tuple:
            x = float(output[slot * 3])
            return (-x if mirror else x, float(output[slot * 3 + 1]), float(output[slot * 3 + 2]))

        track = _build_track(ElementType.FLOAT3, times, interpolation, outputs_per_key, element)
        self._register(track, node, node_name, property_name, path, None, None)

    def _add_rotation(self, node, node_name, times, output, interpolation, outputs_per_key, channel_index) -> None:
        _require_output(output, len(times) * outputs_per_key * 4, channel_index, "vec4")

        def element(slot: int) -> tuple:
            return (float(output[slot * 4]), -float(output[slot * 4 + 1]), -float(output[slot * 4 + 2]), float(output[slot * 4 + 3]))

        track = _build_track(ElementType.FLOATQ, times, interpolation, outputs_per_key, element)
        if interpolation == KeyframeInterpolation.Linear:
            self._continue_hemisphere(track)
        self._register(track, node, node_name, ROTATION_PROPERTY, GltfAnimationPath.ROTATION, None, None)

    # A negative dot with the key before is the same rotation one sign over, so it is flipped.
    def _continue_hemisphere(self, track: CurveTrack) -> None:
        keyframes = track.keyframes
        for index in range(1, len(keyframes)):
            previous, current = keyframes[index - 1].value, keyframes[index].value
            if _dot(previous, current) < 0:
                keyframes[index].value = tuple(-component for component in current)
                self.sign_flips += 1
        if self.subdivide_linear_rotations:
            self._subdivide(track)
            keyframes = track.keyframes
        for index in range(len(keyframes) - 1):
            deviation = nlerp_deviation_radians(keyframes[index].value, keyframes[index + 1].value)
            if deviation > NLERP_NOISE_RADIANS:
                self.ledger.add(ROTATION_LINEAR_NLERP)
                self.largest_nlerp_deviation_radians = max(self.largest_nlerp_deviation_radians, deviation)

    # Each part gets half the noise limit, leaving room for float32 rounding of the written keys.
    def _subdivide(self, track: CurveTrack) -> None:
        keys = []
        for index, start in enumerate(track.keyframes):
            keys.append(start)
            if index + 1 == len(track.keyframes):
                break
            end = track.keyframes[index + 1]
            arc = _half_arc(start.value, end.value)
            parts = parts_within(arc, NLERP_NOISE_RADIANS / 2)
            # A segment of no duration has no in-between to play.
            if parts == 1 or end.time <= start.time:
                continue
            span = float(np.float32(end.time) - np.float32(start.time))
            for part in range(1, parts):
                along = part / parts
                time = float(np.float32(float(start.time) + span * along))
                if time <= keys[-1].time or time >= end.time:
                    continue
                keys.append(Keyframe(time, slerp(start.value, end.value, arc, along)))
                self.subdivision_keys += 1
        track.keyframes = keys

    def _add_weights(self, node, node_name, node_description, times, output, interpolation, outputs_per_key, channel_index) -> None:
        per_key = len(times) * outputs_per_key
        if len(output) == 0 or len(output) % per_key != 0:
            raise AssetFormatError(f"Channel {channel_index} has {len(output)} weights for {len(times)} keys.")
        target_count = len(output) // per_key
        names = self._target_names(node_description, target_count, channel_index)
        for target in range(target_count):
            track = _build_track(ElementType.FLOAT, times, interpolation, outputs_per_key, lambda slot, target=target: float(output[slot * target_count + target]))
            self._register(track, node, node_name, f"{BLEND_SHAPE_PROPERTY_PREFIX}{target}", GltfAnimationPath.WEIGHTS, target, names[target] or None)

    def _target_names(self, node_description: dict, target_count: int, channel_index: int) -> list[str]:
        if "mesh" not in node_description:
            raise AssetFormatError(f"Channel {channel_index} animates weights on a node without a mesh.")
        mesh = self.file.item("meshes", node_description["mesh"])
        primitives = mesh.get("primitives") or []
        mesh_targets = len(primitives[0].get("targets") or []) if primitives else 0
        if mesh_targets != target_count:
            raise AssetFormatError(f"Channel {channel_index} has {target_count} weights per key; the node's mesh has {mesh_targets} morph targets.")
        declared = target_names(mesh)
        return [declared[index] if index < len(declared) else "" for index in range(target_count)]


def _require_output(output: np.ndarray, expected: int, channel_index: int, kind: str) -> None:
    if len(output) != expected:
        width = 3 if kind == "vec3" else 4
        raise AssetFormatError(f"Channel {channel_index} has {len(output) // width} {kind} values for its keys and interpolation; "
                               f"it needs {expected // width}.")


# Cubic keys hold in-tangent, value and out-tangent, which become the engine's Bezier control points.
def _build_track(element_type: ElementType, times: np.ndarray, interpolation: KeyframeInterpolation, outputs_per_key: int, element) -> CurveTrack:
    track = CurveTrack(element_type, shared_interpolation=interpolation)
    count = len(times)

    def value_of(key: int):
        return element(key * outputs_per_key + (1 if outputs_per_key == 3 else 0))

    for key in range(count):
        track.keyframes.append(Keyframe(float(times[key]), value_of(key)))
    if interpolation != KeyframeInterpolation.CubicBezier:
        return track
    track.tangents = []
    for key in range(count):
        value = value_of(key)
        left = right = value
        if key > 0:
            left = _control_point(value, element(key * 3), np.float32(times[key]) - np.float32(times[key - 1]), -1)
        if key + 1 < count:
            right = _control_point(value, element(key * 3 + 2), np.float32(times[key + 1]) - np.float32(times[key]), 1)
        track.tangents.append(Tangents(left, right))
    return track


def _control_point(value, tangent, span: np.float32, sign: int):
    scale = np.float32(span / _THIRD)
    if isinstance(value, tuple):
        return _offset(value, tangent, scale, sign)
    return float(np.float32(value) + np.float32(sign) * np.float32(tangent) * scale)

