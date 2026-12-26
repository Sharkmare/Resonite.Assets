from __future__ import annotations

import enum
from dataclasses import dataclass, field
from typing import Any

import numpy as np

from .binary import Reader, Writer, to_float32
from .values import NULLABLE_STRING, ElementType, ValueCodec

FLOAT_MAX = float(np.finfo(np.float32).max)

_PER_KEYFRAME_INTERPOLATION_FLAG = 1
_TANGENTS_FLAG = 2


# Elements.Assets.TrackType, where Bezier exists in the enum although AnimX.GetTrackType refuses it.
class TrackKind(enum.IntEnum):
    Raw = 0
    Discrete = 1
    Curve = 2
    Bezier = 3


class KeyframeInterpolation(enum.IntEnum):
    Hold = 0
    Linear = 1
    Tangent = 2
    CubicBezier = 3

    @property
    def requires_tangents(self) -> bool:
        return self in (KeyframeInterpolation.Tangent, KeyframeInterpolation.CubicBezier)


@dataclass
class Keyframe:
    time: float
    value: Any


@dataclass
class Tangents:
    left: Any
    right: Any


@dataclass
class AnimationTrack:
    element_type: ElementType
    node: str = ""
    property_name: str = ""

    kind = TrackKind.Raw

    @property
    def codec(self) -> ValueCodec:
        return self.element_type.codec

    # Raw and discrete tracks store strings as nullable, unlike curve tracks.
    @property
    def nullable_codec(self) -> ValueCodec:
        return NULLABLE_STRING if self.element_type == ElementType.STRING else self.element_type.codec

    @property
    def frame_count(self) -> int:
        raise NotImplementedError

    @property
    def duration(self) -> float:
        raise NotImplementedError

    def write_frames(self, writer: Writer) -> None:
        raise NotImplementedError

    def read_frames(self, reader: Reader, count: int) -> None:
        raise NotImplementedError


@dataclass
class RawTrack(AnimationTrack):
    interval: float = 0.0
    frames: list = field(default_factory=list)

    kind = TrackKind.Raw

    @property
    def frame_count(self) -> int:
        return len(self.frames)

    @property
    def duration(self) -> float:
        return float(np.float32(len(self.frames)) * np.float32(self.interval))

    def write_frames(self, writer: Writer) -> None:
        writer.float32(self.interval)
        codec = self.nullable_codec
        for frame in self.frames:
            codec.write(writer, frame)

    def read_frames(self, reader: Reader, count: int) -> None:
        self.interval = reader.float32()
        codec = self.nullable_codec
        self.frames = [codec.read(reader) for _ in range(count)]


# KeyframeOrder.InsertionIndex appends at or past the last key, else before the first key not earlier.
def insertion_index(keyframes: list[Keyframe], time: float) -> int:
    if not keyframes or time >= keyframes[-1].time:
        return len(keyframes)
    index = 0
    while index < len(keyframes) and keyframes[index].time < time:
        index += 1
    return index


def _require_non_negative(time: float) -> None:
    if time < 0:
        raise ValueError(f"Keyframe time {time:.9g} is negative.")


@dataclass
class DiscreteTrack(AnimationTrack):
    keyframes: list[Keyframe] = field(default_factory=list)

    kind = TrackKind.Discrete

    @property
    def frame_count(self) -> int:
        return len(self.keyframes)

    @property
    def duration(self) -> float:
        return self.keyframes[-1].time if self.keyframes else 0.0

    def insert(self, time: float, value) -> int:
        _require_non_negative(time)
        time = to_float32(time)
        index = insertion_index(self.keyframes, time)
        self.keyframes.insert(index, Keyframe(time, value))
        return index

    def write_frames(self, writer: Writer) -> None:
        codec = self.nullable_codec
        for keyframe in self.keyframes:
            writer.float32(keyframe.time)
            codec.write(writer, keyframe.value)

    def read_frames(self, reader: Reader, count: int) -> None:
        codec = self.nullable_codec
        self.keyframes = []
        for _ in range(count):
            time = reader.float32()
            self.keyframes.append(Keyframe(time, codec.read(reader)))


@dataclass
class CurveTrack(AnimationTrack):
    keyframes: list[Keyframe] = field(default_factory=list)
    shared_interpolation: KeyframeInterpolation = KeyframeInterpolation.Hold
    interpolations: list[KeyframeInterpolation] | None = None
    tangents: list[Tangents] | None = None

    kind = TrackKind.Curve

    @property
    def frame_count(self) -> int:
        return len(self.keyframes)

    @property
    def duration(self) -> float:
        return self.keyframes[-1].time if self.keyframes else 0.0

    def interpolation_at(self, index: int) -> KeyframeInterpolation:
        return self.interpolations[index] if self.interpolations is not None else self.shared_interpolation

    # Follows CurveAnimationTrack.InsertKeyFrame and its EnsureArrays (docs/formats/animj.md).
    def insert(self, time: float, value, interpolation: KeyframeInterpolation = KeyframeInterpolation.Linear,
               left_tangent=None, right_tangent=None) -> int:
        _require_non_negative(time)
        time = to_float32(time)
        default = self.codec.default
        # An interpolation the enum does not name is kept, as AnimX stores the byte.
        if interpolation in (KeyframeInterpolation.Tangent, KeyframeInterpolation.CubicBezier) and self.tangents is None:
            self.tangents = [Tangents(default, default) for _ in self.keyframes]
        if self.interpolations is None and interpolation != self.shared_interpolation:
            if not self.keyframes:
                self.shared_interpolation = interpolation
            else:
                self.interpolations = [self.shared_interpolation] * len(self.keyframes)

        index = insertion_index(self.keyframes, time)
        if self.interpolations is not None:
            self.interpolations.insert(index, interpolation)
        if self.tangents is not None:
            self.tangents.insert(index, Tangents(default if left_tangent is None else left_tangent,
                                                 default if right_tangent is None else right_tangent))
        self.keyframes.insert(index, Keyframe(time, value))
        return index

    def write_frames(self, writer: Writer) -> None:
        self._validate()
        codec = self.codec
        flags = (0 if self.interpolations is None else _PER_KEYFRAME_INTERPOLATION_FLAG) | (0 if self.tangents is None else _TANGENTS_FLAG)
        writer.byte(flags)
        if self.interpolations is None:
            writer.byte(self.shared_interpolation)
        else:
            for interpolation in self.interpolations:
                writer.byte(interpolation)
        for keyframe in self.keyframes:
            codec.write(writer, keyframe.value)
            writer.float32(keyframe.time)
        for pair in self.tangents or ():
            codec.write(writer, pair.left)
            codec.write(writer, pair.right)

    def read_frames(self, reader: Reader, count: int) -> None:
        codec = self.codec
        flags = reader.byte()
        if flags & _PER_KEYFRAME_INTERPOLATION_FLAG:
            self.interpolations = [_interpolation(reader.byte()) for _ in range(count)]
        else:
            self.shared_interpolation = _interpolation(reader.byte())
        self.keyframes = []
        for _ in range(count):
            value = codec.read(reader)
            self.keyframes.append(Keyframe(reader.float32(), value))
        if flags & _TANGENTS_FLAG:
            self.tangents = []
            for _ in range(count):
                left = codec.read(reader)
                self.tangents.append(Tangents(left, codec.read(reader)))

    def _validate(self) -> None:
        for name, values in (("interpolations", self.interpolations), ("tangent pairs", self.tangents)):
            if values is not None and len(values) != len(self.keyframes):
                raise ValueError(f"Track {self.node}.{self.property_name} has {len(values)} {name} for {len(self.keyframes)} keyframes.")


# The engine casts the stored byte unchecked, so an unknown interpolation survives a round trip.
def _interpolation(value: int) -> KeyframeInterpolation | int:
    return KeyframeInterpolation(value) if value in KeyframeInterpolation._value2member_map_ else value


_TRACK_TYPES = {TrackKind.Raw: RawTrack, TrackKind.Discrete: DiscreteTrack, TrackKind.Curve: CurveTrack}


def create_track(kind: TrackKind, element_type: ElementType) -> AnimationTrack:
    if kind not in _TRACK_TYPES:
        raise NotImplementedError(f"Track kind {kind} has no AnimX implementation.")
    return _TRACK_TYPES[kind](element_type)


@dataclass
class Animation:
    name: str = ""
    # AnimX defaults the global duration to float.MaxValue, which plays until the longest track ends.
    global_duration: float = FLOAT_MAX
    tracks: list[AnimationTrack] = field(default_factory=list)

    @property
    def max_track_duration(self) -> float:
        durations = [track.duration for track in self.tracks]
        # As Enumerable.Max, a NaN duration counts only when every duration is NaN.
        return max((duration for duration in durations if duration == duration), default=durations[0] if durations else 0.0)

    def find_track(self, node: str, property_name: str) -> AnimationTrack | None:
        return next((track for track in self.tracks if track.node == node and track.property_name == property_name), None)
