# Follows Elements.Assets.AnimJImporter, including its fixed track property order: trackType, valueType, data.
from __future__ import annotations

from pathlib import Path

from . import jsontext
from .animations import Animation, CurveTrack, DiscreteTrack, KeyframeInterpolation, RawTrack, TrackKind
from .binary import AssetFormatError
from .jsontext import JsonObject
from .values import ElementType

_ENVELOPE = ("trackType", "valueType", "data")


def read_file(path: str | Path) -> Animation:
    return parse(Path(path).read_bytes())


def parse(text: str | bytes) -> Animation:
    root = jsontext.require_kind(jsontext.loads(text), JsonObject, "an object")
    name = root.get("name")
    animation = Animation(
        name=name if isinstance(name, str) and not isinstance(name, jsontext.JsonNumber) else "",
        global_duration=jsontext.single(root.get("globalDuration")) if "globalDuration" in root else 0.0,
    )
    longest_track = 0.0
    tracks = root.get("tracks")
    if isinstance(tracks, list):
        for track_json in tracks:
            track, track_duration = _read_track(*_read_envelope(track_json))
            animation.tracks.append(track)
            longest_track = max(longest_track, track_duration)
    if animation.global_duration == 0.0:
        animation.global_duration = longest_track
    return animation


def write_file(path: str | Path, animation: Animation) -> None:
    Path(path).write_text(dumps(animation), encoding="utf-8", newline="")


def dumps(animation: Animation, indented: bool = True) -> str:
    document = {
        "name": animation.name,
        "globalDuration": jsontext.format_single(animation.global_duration),
        "tracks": [_track_json(track) for track in animation.tracks],
    }
    return jsontext.dumps(document, indented, jsontext.Escaping.DEFAULT)


def _read_envelope(track_json) -> tuple[TrackKind, ElementType, JsonObject]:
    track_json = jsontext.require_kind(track_json, JsonObject, "a track object")
    for index, expected in enumerate(_ENVELOPE):
        if index >= len(track_json) or track_json[index][0] != expected:
            raise AssetFormatError(f"An AnimJ track must list trackType, valueType and data in that order; property {index + 1} is not '{expected}'.")
    if len(track_json) > len(_ENVELOPE):
        raise AssetFormatError(f"An AnimJ track ends after data; found '{track_json[len(_ENVELOPE)][0]}'.")
    kind_text, value_type, data = (value for _, value in track_json)
    kind = _parse_track_kind(jsontext.require_kind(kind_text, str, "a track type"))
    if kind == TrackKind.Bezier:
        raise NotImplementedError("AnimJ has no Bezier track data.")
    element_type = ElementType.from_engine_name(jsontext.require_kind(value_type, str, "a value type"))
    return kind, element_type, jsontext.require_kind(data, JsonObject, "track data")


# Enum.Parse in AnimationTrackConverter is case sensitive and also takes the numeric value.
def _parse_track_kind(text: str) -> TrackKind:
    kind = _parse_enum(TrackKind, text, ignore_case=False)
    if kind is None:
        raise AssetFormatError(f"'{text}' is not a track type.")
    return kind


# Enum.TryParse: surrounding whitespace is ignored and a number stands for its value.
def _parse_enum(enum_type, text: str, ignore_case: bool):
    stripped = text.strip()
    for member in enum_type:
        if member.name == stripped or (ignore_case and member.name.lower() == stripped.lower()):
            return member
    if stripped.lstrip("+-").isdigit() and int(stripped) in enum_type._value2member_map_:
        return enum_type(int(stripped))
    return None


def _read_track(kind: TrackKind, element_type: ElementType, data: JsonObject):
    codec = element_type.codec
    node = _optional_string(data, "node")
    property_name = _optional_string(data, "property")
    keyframes = data.get("keyframes") if "keyframes" in data else []
    keyframes = jsontext.require_kind(keyframes, list, "a keyframe array")

    if kind == TrackKind.Raw:
        interval = jsontext.single(data.get("interval")) if "interval" in data else 0.0
        raw = RawTrack(element_type, node, property_name, interval, [codec.from_json(frame) for frame in keyframes])
        # RawAnimationTrackData.AddTo reports its interval as the track's duration.
        return raw, raw.interval
    if kind == TrackKind.Discrete:
        discrete = DiscreteTrack(element_type, node, property_name)
        for keyframe in keyframes:
            discrete.insert(_time_of(keyframe), _value_of(keyframe, "value", codec))
        return discrete, discrete.duration
    curve = CurveTrack(element_type, node, property_name)
    for keyframe in keyframes:
        curve.insert(_time_of(keyframe), _value_of(keyframe, "value", codec), _interpolation_of(keyframe),
                     _value_of(keyframe, "leftTangent", codec), _value_of(keyframe, "rightTangent", codec))
    return curve, curve.duration


def _optional_string(data: JsonObject, name: str) -> str:
    if name not in data or data.get(name) is None:
        return ""
    return jsontext.require_kind(data.get(name), str, "a string")


def _time_of(keyframe) -> float:
    keyframe = jsontext.require_kind(keyframe, JsonObject, "a keyframe object")
    return jsontext.single(keyframe.get("time")) if "time" in keyframe else 0.0


def _value_of(keyframe: JsonObject, name: str, codec):
    value = keyframe.get(name)
    return codec.default if value is None else codec.from_json(value)


# JsonStringEnumConverter: names in any case, or the number. A keyframe without one holds.
def _interpolation_of(keyframe: JsonObject) -> KeyframeInterpolation:
    if "interpolation" not in keyframe:
        return KeyframeInterpolation.Hold
    value = keyframe.get("interpolation")
    if isinstance(value, jsontext.JsonNumber):
        return KeyframeInterpolation(jsontext.integer(value, 0, len(KeyframeInterpolation) - 1))
    text = jsontext.require_kind(value, str, "an interpolation")
    interpolation = _parse_enum(KeyframeInterpolation, text, ignore_case=True)
    if interpolation is None:
        raise AssetFormatError(f"'{text}' is not a keyframe interpolation.")
    return interpolation


def _track_json(track) -> dict:
    codec = track.codec
    if not codec.has_json_form:
        raise NotImplementedError(f"Track {track.node}.{track.property_name} holds {track.element_type.engine_name}, which AnimJ cannot carry.")
    data: dict = {"node": track.node, "property": track.property_name}
    if isinstance(track, RawTrack):
        data["interval"] = jsontext.format_single(track.interval)
        data["keyframes"] = [codec.to_json(frame) for frame in track.frames]
    elif isinstance(track, DiscreteTrack):
        data["keyframes"] = [{"time": jsontext.format_single(keyframe.time), "value": codec.to_json(keyframe.value)}
                             for keyframe in track.keyframes]
    else:
        keyframes = []
        for index, keyframe in enumerate(track.keyframes):
            entry = {"time": jsontext.format_single(keyframe.time), "value": codec.to_json(keyframe.value),
                     "interpolation": KeyframeInterpolation(track.interpolation_at(index)).name}
            if track.tangents is not None:
                entry["leftTangent"] = codec.to_json(track.tangents[index].left)
                entry["rightTangent"] = codec.to_json(track.tangents[index].right)
            keyframes.append(entry)
        data["keyframes"] = keyframes
    return {"trackType": track.kind.name, "valueType": track.element_type.engine_name, "data": data}
