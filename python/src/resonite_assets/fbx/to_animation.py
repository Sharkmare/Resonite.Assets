from __future__ import annotations

import enum
import math
from bisect import bisect_left, bisect_right
from dataclasses import dataclass, field, replace

import numpy as np

from ..animations import Animation, AnimationTrack, CurveTrack, Keyframe, KeyframeInterpolation
from ..binary import AssetFormatError, to_float32
from ..conversion import ConversionLoss, LossLedger
from ..gltf.to_animation import (BLEND_SHAPE_PROPERTY_PREFIX, NLERP_NOISE_RADIANS, POSITION_PROPERTY, ROTATION_PROPERTY,
                                 SCALE_PROPERTY)
from ..values import ElementType
from . import transforms
from .document import FbxNode
from .scene import as_integer, as_text, node_doubles, node_ints, object_kind, object_name
from .scene_types import FbxEngineTransform, FbxModel, FbxTransformProperties, read_properties

CUBIC_TANGENTS = "fbx-cubic-tangents"
MIXED_INTERPOLATION = "fbx-mixed-interpolation-in-one-track"
BETWEEN_KEY_MOTION = "fbx-between-key-motion-differs"
SHEARED_KEYS = "fbx-sheared-keys"
NEGATIVE_KEY_TIMES = "fbx-negative-key-times-shifted"
UNSUPPORTED_CURVE_NODES = "fbx-unsupported-animated-properties"
ANIMATION_LOSS_NAMES = (BETWEEN_KEY_MOTION, CUBIC_TANGENTS, MIXED_INTERPOLATION, NEGATIVE_KEY_TIMES, SHEARED_KEYS, UNSUPPORTED_CURVE_NODES)

_TICKS_PER_SECOND = 46186158000.0
_CONSTANT_INTERPOLATION, _LINEAR_INTERPOLATION, _CUBIC_INTERPOLATION = 0x2, 0x4, 0x8
_BETWEEN_KEY_SAMPLES = 16
_VALUE_NOISE = 1e-5
_TRANSLATION_PROPERTY, _ROTATION_PROPERTY, _SCALING_PROPERTY = "Lcl Translation", "Lcl Rotation", "Lcl Scaling"
_COMPONENT_NAMES = ("d|X", "d|Y", "d|Z")
_DEFORM_COMPONENT = "d|DeformPercent"


@dataclass
class FbxAnimationOptions:
    stack_index: int | None = None
    stack_name: str | None = None
    allowed_losses: tuple[str, ...] | list[str] = ()


class FbxAnimationProperty(enum.Enum):
    TRANSLATION = "Translation"
    ROTATION = "Rotation"
    SCALE = "Scale"
    BLEND_SHAPE = "BlendShape"


# What a track animates: a part of a model's local transform or a blendshape channel.
@dataclass(frozen=True, eq=False)
class FbxAnimationTarget:
    track_index: int
    model: FbxModel
    property: FbxAnimationProperty
    blend_shape_index: int | None = None
    blend_shape_name: str | None = None


@dataclass
class FbxAnimationConversion:
    animation: Animation
    targets: list[FbxAnimationTarget]
    losses: list[ConversionLoss]
    warnings: list[str] = field(default_factory=list)


@dataclass
class _Curve:
    ticks: list[int]
    values: list[float]
    interpolations: list[KeyframeInterpolation]


_EMPTY_CURVE = _Curve([], [], [])


# The engine multiplies float by float in single precision, so a dot product here does too.
def _dot32(first, second) -> np.float32:
    total = np.float32(first[0]) * np.float32(second[0])
    for axis in range(1, len(first)):
        total = total + np.float32(first[axis]) * np.float32(second[axis])
    return total


# The .NET "0.######" format: at most six decimals and no trailing zeros.
def _format_seconds(value: float) -> str:
    text = f"{round(value, 6):.6f}".rstrip("0").rstrip(".")
    return text if text not in ("", "-0") else "0"


def _evaluate(curve: _Curve, tick: int, fallback: float) -> float:
    if not curve.ticks:
        return fallback
    after = bisect_right(curve.ticks, tick)
    if after > 0 and curve.ticks[after - 1] == tick:
        return curve.values[after - 1]
    if after == 0:
        return curve.values[0]
    if after == len(curve.ticks):
        return curve.values[-1]
    lower = after - 1
    if curve.interpolations[lower] == KeyframeInterpolation.Hold:
        return curve.values[lower]
    along = (tick - curve.ticks[lower]) / (curve.ticks[after] - curve.ticks[lower])
    return curve.values[lower] + (curve.values[after] - curve.values[lower]) * along


def _interpolation_after(curve: _Curve, tick: int) -> KeyframeInterpolation:
    return curve.interpolations[max(0, bisect_right(curve.ticks, tick) - 1)]


def _static_value(model: FbxModel, property_name: str):
    if property_name == _TRANSLATION_PROPERTY:
        return model.transform.translation
    if property_name == _ROTATION_PROPERTY:
        return model.transform.rotation
    return model.transform.scaling


def _defaults_of(curve_node: FbxNode, model: FbxModel, property_name: str) -> list[float]:
    own = read_properties(curve_node)
    fallback = _static_value(model, property_name)
    defaults = [own[f"d|{axis}"].number() if f"d|{axis}" in own else fallback[index] for index, axis in enumerate("XYZ")]
    transforms.require_usable(defaults, f"The '{property_name}' default of model '{model.name}'")
    return defaults


def _with_animated(transform: FbxTransformProperties, translation, rotation, scaling) -> FbxTransformProperties:
    return replace(transform, translation=tuple(translation), rotation=tuple(rotation), scaling=tuple(scaling))


def _engine_local(transform: FbxTransformProperties) -> tuple[FbxEngineTransform, bool]:
    return transforms.to_engine(transforms.local_matrix(transform))


def _share(track: CurveTrack, interpolations: list[KeyframeInterpolation]) -> None:
    if not interpolations:
        return
    track.shared_interpolation = interpolations[0]
    if any(interpolation != interpolations[0] for interpolation in interpolations):
        track.interpolations = list(interpolations)


def _continue_hemisphere(rotations: list) -> None:
    for index in range(1, len(rotations)):
        before, now = rotations[index - 1], rotations[index]
        if _dot32(before, now) < 0:
            rotations[index] = tuple(-component for component in now)


def _plays_differently(start: FbxEngineTransform, end: FbxEngineTransform, along: float, truth: FbxEngineTransform) -> bool:
    def lerp(first: float, second: float) -> float:
        return first + float(np.float32(second) - np.float32(first)) * along

    played_position = [lerp(start.position[axis], end.position[axis]) for axis in range(3)]
    played_scale = [lerp(start.scale[axis], end.scale[axis]) for axis in range(3)]
    for axis in range(3):
        if (abs(played_position[axis] - truth.position[axis]) > _VALUE_NOISE * (1 + abs(truth.position[axis]))
                or abs(played_scale[axis] - truth.scale[axis]) > _VALUE_NOISE * (1 + abs(truth.scale[axis]))):
            return True
    sign = -1 if _dot32(start.rotation, end.rotation) < 0 else 1
    blended = [lerp(start.rotation[axis], to_float32(sign * end.rotation[axis])) for axis in range(4)]
    norm = math.sqrt(sum(component * component for component in blended))
    dot = min(1.0, abs(sum(blended[axis] * truth.rotation[axis] for axis in range(4)) / norm))
    return 2 * math.acos(dot) > NLERP_NOISE_RADIANS * 10


class FbxAnimationConverter:
    def __init__(self, file, options: FbxAnimationOptions):
        self._file = file
        self._options = options
        self._ledger = LossLedger(ANIMATION_LOSS_NAMES, options.allowed_losses)
        self._tracks: list[AnimationTrack] = []
        self._targets: list[FbxAnimationTarget] = []
        self._warnings: list[str] = []
        self._cubic_keys = 0

    def convert(self) -> FbxAnimationConversion:
        scene = self._file.scene
        stack = self._select_stack()
        layers = [child for child in scene.children(stack) if child.name == "AnimationLayer"]
        if len(layers) != 1:
            raise NotImplementedError(f"fbx-animation-layers: stack '{object_name(stack)}' has {len(layers)} layers, "
                                      "and only one layer plays without a blend this format cannot hold.")
        curve_nodes = []
        unsupported = 0
        for node in (child for child in scene.children(layers[0]) if child.name == "AnimationCurveNode"):
            identifier = self._identifier(node)
            owner, property_name = self._owner(identifier)
            model = next((candidate for candidate in self._file.models if candidate.node is owner), None) if owner is not None else None
            if model is not None and property_name in (_TRANSLATION_PROPERTY, _ROTATION_PROPERTY, _SCALING_PROPERTY):
                curve_nodes.append((node, identifier, model, property_name, None))
            elif owner is not None and owner.name == "Deformer" and property_name == "DeformPercent":
                curve_nodes.append((node, identifier, None, property_name, owner))
            else:
                unsupported += 1
        self._ledger.add(UNSUPPORTED_CURVE_NODES, unsupported)
        earliest = 0.0
        curves: dict[int, list[_Curve | None]] = {}
        for _, identifier, _, property_name, _ in curve_nodes:
            names = (_DEFORM_COMPONENT,) if property_name == "DeformPercent" else _COMPONENT_NAMES
            transform = property_name != "DeformPercent"
            components = [self._component(identifier, name, transform) for name in names] + [None] * (3 - len(names))
            curves[identifier] = components
            for curve in components:
                if curve is not None and curve.ticks:
                    earliest = min(earliest, curve.ticks[0] / _TICKS_PER_SECOND)
        shift = 0.0
        if earliest < 0:
            self._ledger.add(NEGATIVE_KEY_TIMES)
            shift = -earliest
        per_model: dict[FbxModel, dict[str, tuple[FbxNode, list[_Curve | None]]]] = {}
        for node, identifier, model, property_name, channel in curve_nodes:
            if model is None:
                self._add_blend_shape(channel, curves[identifier], shift)
                continue
            per_model.setdefault(model, {})[property_name] = (node, curves[identifier])
        for model, properties in per_model.items():
            self._add_model(model, properties, shift)
        if self._cubic_keys > 0:
            self._ledger.add(CUBIC_TANGENTS, self._cubic_keys)
        losses = self._ledger.require_allowed()
        if not self._tracks:
            raise AssetFormatError(f"Animation stack '{object_name(stack)}' has no curve this conversion can hold.")
        animation = Animation(name=object_name(stack), tracks=self._tracks)
        animation.global_duration = animation.max_track_duration
        if shift > 0:
            self._warnings.append(f"Keys start at {_format_seconds(-shift)} seconds; every time is moved later by "
                                  f"{_format_seconds(shift)} so the first is 0, as the engine's import does.")
        if self._cubic_keys > 0:
            subject = "cubic key" if self._cubic_keys == 1 else "cubic keys"
            self._warnings.append(f"{self._cubic_keys} {subject} play as linear: the FBX tangent modes are not evaluated here.")
        return FbxAnimationConversion(animation, self._targets, losses, self._warnings)

    def _identifier(self, node: FbxNode) -> int:
        identifier = as_integer(node.properties[0].value) if node.properties else None
        if identifier is None:
            raise AssetFormatError(f"An {node.name} has no id.")
        return identifier

    def _select_stack(self) -> FbxNode:
        stacks = [node for node in self._file.scene.objects if node.name == "AnimationStack"]
        if not stacks:
            raise AssetFormatError("The file has no animation stack.")
        options = self._options
        if options.stack_index is not None:
            if 0 <= options.stack_index < len(stacks):
                return stacks[options.stack_index]
            raise ValueError(f"Stack {options.stack_index} does not exist; the file has {len(stacks)}.")
        if options.stack_name is not None:
            matches = [stack for stack in stacks if object_name(stack) == options.stack_name]
            if len(matches) == 1:
                return matches[0]
            raise ValueError(f"{len(matches)} animation stacks are named '{options.stack_name}'.")
        if len(stacks) == 1:
            return stacks[0]
        names = ", ".join(f"'{object_name(stack)}'" for stack in stacks)
        raise ValueError(f"The file has {len(stacks)} animation stacks ({names}); choose one by index or name.")

    def _connections(self) -> list[FbxNode]:
        connections = self._file.document.node("Connections")
        return connections.children if connections is not None else []

    # The object a curve node animates and the property of it, from the node's own OP connection.
    def _owner(self, curve_node_id: int) -> tuple[FbxNode | None, str | None]:
        for connection in self._connections():
            if (connection.name != "C" or len(connection.properties) < 4 or as_text(connection.properties[0].value) != "OP"
                    or as_integer(connection.properties[1].value) != curve_node_id):
                continue
            owner = as_integer(connection.properties[2].value)
            if owner is None:
                raise AssetFormatError("A connection names no owner.")
            return self._file.scene.find(owner), as_text(connection.properties[3].value)
        return None, None

    def _component(self, curve_node_id: int, component: str, transform: bool) -> _Curve | None:
        for connection in self._connections():
            if (connection.name != "C" or len(connection.properties) < 4 or as_text(connection.properties[0].value) != "OP"
                    or as_integer(connection.properties[2].value) != curve_node_id or as_text(connection.properties[3].value) != component):
                continue
            curve_id = as_integer(connection.properties[1].value)
            node = self._file.scene.find(curve_id) if curve_id is not None else None
            if node is not None and node.name == "AnimationCurve":
                return self._read_curve(node, transform)
        return None

    def _read_curve(self, node: FbxNode, transform: bool) -> _Curve:
        ticks = self._key_ticks(node.child("KeyTime"))
        values_array = node_doubles(node.child("KeyValueFloat"), "KeyValueFloat")
        values = [float(value) for value in values_array] if values_array is not None else []
        if len(ticks) != len(values):
            raise AssetFormatError(f"Curve '{object_name(node)}' has {len(ticks)} times and {len(values)} values.")
        for key, value in enumerate(values if transform else ()):
            transforms.require_usable((value,), f"Curve '{object_name(node)}' key {key}")
        if any(ticks[index] < ticks[index - 1] for index in range(1, len(ticks))):
            raise AssetFormatError(f"Curve '{object_name(node)}' has key times that go backwards.")
        flags = node_ints(node.child("KeyAttrFlags"), "KeyAttrFlags")
        flags = [int(flag) for flag in flags] if flags is not None else []
        reference_counts = node_ints(node.child("KeyAttrRefCount"), "KeyAttrRefCount")
        reference_counts = [int(count) for count in reference_counts] if reference_counts is not None else []
        interpolations: list[KeyframeInterpolation] = []
        for group, shared in enumerate(reference_counts):
            if len(interpolations) >= len(ticks):
                break
            flag = flags[group] if group < len(flags) else _LINEAR_INTERPOLATION
            for _ in range(min(shared, len(ticks) - len(interpolations))):
                interpolations.append(self._interpolation(flag))
        if len(interpolations) < len(ticks):
            raise AssetFormatError(f"Curve '{object_name(node)}' describes the interpolation of {len(interpolations)} of its {len(ticks)} keys.")
        return _Curve(ticks, values, interpolations)

    # Key times are 64-bit ticks, so they are not read through the 32-bit integer reader.
    def _key_ticks(self, key_time: FbxNode | None) -> list[int]:
        if key_time is None:
            return []
        listed = key_time.properties[0].value if key_time.properties else None
        if not isinstance(listed, np.ndarray) or listed.dtype.kind != "i":
            raise AssetFormatError("KeyTime is not an integer array.")
        return [int(tick) for tick in listed]

    def _interpolation(self, flag: int) -> KeyframeInterpolation:
        if flag & _CONSTANT_INTERPOLATION:
            return KeyframeInterpolation.Hold
        if flag & _LINEAR_INTERPOLATION:
            return KeyframeInterpolation.Linear
        if flag & _CUBIC_INTERPOLATION:
            self._cubic_keys += 1
            return KeyframeInterpolation.Linear
        raise AssetFormatError(f"Key attribute flags 0x{flag:x} name no interpolation.")

    def _union(self, components: list[_Curve | None]) -> tuple[list[int], list[KeyframeInterpolation], int]:
        present = [curve for curve in components if curve is not None]
        ticks = sorted({tick for curve in present for tick in curve.ticks})
        interpolations: list[KeyframeInterpolation] = []
        mixed = 0
        for index, tick in enumerate(ticks):
            used = [_interpolation_after(curve, tick) for curve in present if curve.ticks]
            interpolations.append(used[0] if used else KeyframeInterpolation.Linear)
            if index + 1 < len(ticks) and len(set(used)) > 1:
                mixed += 1
        return ticks, interpolations, mixed

    def _values_at(self, model: FbxModel, properties: dict, property_name: str, tick: int) -> list[float]:
        if property_name not in properties:
            return list(_static_value(model, property_name))
        node, components = properties[property_name]
        defaults = _defaults_of(node, model, property_name)
        return [_evaluate(components[axis] or _EMPTY_CURVE, tick, defaults[axis]) for axis in range(3)]

    # Each key is the model's whole local transform at a key time of any of its curves.
    def _add_model(self, model: FbxModel, properties: dict, shift: float) -> None:
        every_component = [curve for _, components in properties.values() for curve in components]
        if all(curve is None or not curve.ticks for curve in every_component):
            return
        ticks, interpolations, mixed = self._union(every_component)
        self._ledger.add(MIXED_INTERPOLATION, mixed)
        keys = []
        sheared = 0
        for tick in ticks:
            sampled = _with_animated(model.transform, *(self._values_at(model, properties, name, tick)
                                                        for name in (_TRANSLATION_PROPERTY, _ROTATION_PROPERTY, _SCALING_PROPERTY)))
            key, key_sheared = _engine_local(sampled)
            keys.append(key)
            sheared += key_sheared
        self._ledger.add(SHEARED_KEYS, sheared)
        rotations = [key.rotation for key in keys]
        _continue_hemisphere(rotations)
        keys = [replace(key, rotation=rotation) for key, rotation in zip(keys, rotations)]
        times = [to_float32(tick / _TICKS_PER_SECOND + shift) for tick in ticks]
        rest = model.transform
        coupled = any(value != 0 for vector in (rest.rotation_offset, rest.rotation_pivot, rest.scaling_offset, rest.scaling_pivot) for value in vector)
        rotation_animated, scale_animated = _ROTATION_PROPERTY in properties, _SCALING_PROPERTY in properties
        if _TRANSLATION_PROPERTY in properties or (coupled and (rotation_animated or scale_animated)):
            self._add_track(model, FbxAnimationProperty.TRANSLATION, POSITION_PROPERTY, ElementType.FLOAT3, times, [key.position for key in keys], interpolations)
        if rotation_animated:
            self._add_track(model, FbxAnimationProperty.ROTATION, ROTATION_PROPERTY, ElementType.FLOATQ, times, [key.rotation for key in keys], interpolations)
        if scale_animated:
            self._add_track(model, FbxAnimationProperty.SCALE, SCALE_PROPERTY, ElementType.FLOAT3, times, [key.scale for key in keys], interpolations)
        self._count_between_key_motion(model, properties, ticks, interpolations, keys)

    def _add_track(self, model: FbxModel, target_property: FbxAnimationProperty, property_name: str, element_type: ElementType,
                   times: list[float], values: list, interpolations: list[KeyframeInterpolation]) -> None:
        track = CurveTrack(element_type, node=model.name, property_name=property_name)
        track.keyframes = [Keyframe(time, value) for time, value in zip(times, values)]
        _share(track, interpolations)
        self._targets.append(FbxAnimationTarget(len(self._tracks), model, target_property))
        self._tracks.append(track)

    # Euler and pivot curves can part from the engine's lerp and nlerp between two keys.
    def _count_between_key_motion(self, model: FbxModel, properties: dict, ticks: list[int], interpolations: list[KeyframeInterpolation],
                                  keys: list[FbxEngineTransform]) -> None:
        segments = 0
        for index in range(len(keys) - 1):
            if interpolations[index] != KeyframeInterpolation.Linear:
                continue
            differs = False
            sample = 1
            while sample < _BETWEEN_KEY_SAMPLES and not differs:
                along = sample / _BETWEEN_KEY_SAMPLES
                sample += 1

                def blend(property_name: str) -> list[float]:
                    start = self._values_at(model, properties, property_name, ticks[index])
                    end = self._values_at(model, properties, property_name, ticks[index + 1])
                    return [value + (end[axis] - value) * along for axis, value in enumerate(start)]

                truth, _ = _engine_local(_with_animated(model.transform, blend(_TRANSLATION_PROPERTY), blend(_ROTATION_PROPERTY), blend(_SCALING_PROPERTY)))
                differs = _plays_differently(keys[index], keys[index + 1], along, truth)
            if differs:
                segments += 1
        self._ledger.add(BETWEEN_KEY_MOTION, segments)

    def _add_blend_shape(self, channel: FbxNode, components: list[_Curve | None], shift: float) -> None:
        curve = components[0]
        if curve is None or not curve.ticks:
            return
        scene = self._file.scene
        deformer = next((node for node in scene.objects if node.name == "Deformer" and object_kind(node) == "BlendShape"
                         and any(child is channel for child in scene.children(node))), None)
        geometry = None if deformer is None else next((node for node in scene.objects if node.name == "Geometry"
                                                       and any(child is deformer for child in scene.children(node))), None)
        if geometry is None:
            raise AssetFormatError(f"Blendshape channel '{object_name(channel)}' belongs to no mesh.")
        geometry_id = as_integer(geometry.properties[0].value)
        model = next((candidate for candidate in self._file.models if candidate.geometry is not None and candidate.geometry.id == geometry_id), None)
        if model is None:
            raise AssetFormatError(f"Blendshape channel '{object_name(channel)}' belongs to no model.")
        channels = [child for child in scene.children(deformer) if child.name == "Deformer" and object_kind(child) == "BlendShapeChannel"]
        index = next(position for position, child in enumerate(channels) if child is channel)
        track = CurveTrack(ElementType.FLOAT, node=model.name, property_name=f"{BLEND_SHAPE_PROPERTY_PREFIX}{index}")
        for tick, value in zip(curve.ticks, curve.values):
            track.keyframes.append(Keyframe(to_float32(tick / _TICKS_PER_SECOND + shift), to_float32(value / 100.0)))
        _share(track, list(curve.interpolations))
        self._targets.append(FbxAnimationTarget(len(self._tracks), model, FbxAnimationProperty.BLEND_SHAPE, index, object_name(channel)))
        self._tracks.append(track)
