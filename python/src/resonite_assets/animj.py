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
        global_duration=_at("globalDuration", _number, root.get("globalDuration")) if "globalDuration" in root else 0.0,
    )
    longest_track = 0.0
    tracks = root.get("tracks")
    if isinstance(tracks, list):
        for track_json in tracks:
            track, track_duration = _read_track(len(animation.tracks), *_read_envelope(track_json))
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
        "globalDuration": _at("globalDuration", _number_json, animation.global_duration),
        "tracks": [_track_json(index, track) for index, track in enumerate(animation.tracks)],
    }
    return jsontext.dumps(document, indented, jsontext.Escaping.DEFAULT)


def _number(value) -> float:
    return ElementType.FLOAT.codec.from_json(value)


def _number_json(value: float):
    return ElementType.FLOAT.codec.to_json(value)


# Names the track, keyframe and field in a refusal, which the value alone does not place.
def _at(where: str, convert, *arguments):
    try:
        return convert(*arguments)
    except (ValueError, NotImplementedError) as error:
        raise type(error)(f"{where}: {error}") from error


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


def _read_track(track_index: int, kind: TrackKind, element_type: ElementType, data: JsonObject):
    codec = element_type.codec
    node = _optional_string(data, "node")
    property_name = _optional_string(data, "property")
    keyframes = data.get("keyframes") if "keyframes" in data else []
    keyframes = jsontext.require_kind(keyframes, list, "a keyframe array")

    here = f"track {track_index} ({node}.{property_name})"
    if kind == TrackKind.Raw:
        interval = _at(f"{here}, interval", _number, data.get("interval")) if "interval" in data else 0.0
        frames = [_at(f"{here}, keyframe {index}, value", codec.from_json, frame) for index, frame in enumerate(keyframes)]
        raw = RawTrack(element_type, node, property_name, interval, frames)
        # RawAnimationTrackData.AddTo reports its interval as the track's duration.
        return raw, raw.interval
    if kind == TrackKind.Discrete:
        discrete = DiscreteTrack(element_type, node, property_name)
        for index, keyframe in enumerate(keyframes):
            at = f"{here}, keyframe {index}"
            time = _at(f"{at}, time", _time_of, keyframe)
            _at(f"{at}, time", discrete.insert, time, _value_of(keyframe, at, "value", codec))
        return discrete, discrete.duration
    curve = CurveTrack(element_type, node, property_name)
    for index, keyframe in enumerate(keyframes):
        at = f"{here}, keyframe {index}"
        time = _at(f"{at}, time", _time_of, keyframe)
        value = _value_of(keyframe, at, "value", codec)
        interpolation = _at(f"{at}, interpolation", _interpolation_of, keyframe)
        _at(f"{at}, time", curve.insert, time, value, interpolation,
            _value_of(keyframe, at, "leftTangent", codec), _value_of(keyframe, at, "rightTangent", codec))
    return curve, curve.duration


def _optional_string(data: JsonObject, name: str) -> str:
    if name not in data or data.get(name) is None:
        return ""
    return jsontext.require_kind(data.get(name), str, "a string")


def _time_of(keyframe) -> float:
    keyframe = jsontext.require_kind(keyframe, JsonObject, "a keyframe object")
    return _number(keyframe.get("time")) if "time" in keyframe else 0.0


def _value_of(keyframe: JsonObject, at: str, name: str, codec):
    value = keyframe.get(name)
    return codec.default if value is None else _at(f"{at}, {name}", codec.from_json, value)


# JsonStringEnumConverter takes a name in any case or the number.
def _interpolation_of(keyframe: JsonObject) -> KeyframeInterpolation:
    if "interpolation" not in keyframe:
        return KeyframeInterpolation.Hold
    value = keyframe.get("interpolation")
    if isinstance(value, jsontext.JsonNumber):
        return _known_interpolation(ElementType.BYTE.codec.from_json(value))
    text = jsontext.require_kind(value, str, "an interpolation")
    stripped = text.strip()
    if stripped.lstrip("+-").isdigit() and 0 <= int(stripped) <= 0xFF:
        return _known_interpolation(int(stripped))
    interpolation = _parse_enum(KeyframeInterpolation, text, ignore_case=True)
    if interpolation is None:
        raise AssetFormatError(f"'{text}' is not a keyframe interpolation.")
    return interpolation


def _known_interpolation(value: int):
    return KeyframeInterpolation(value) if value in KeyframeInterpolation._value2member_map_ else value


def _interpolation_name(value: int) -> str:
    return KeyframeInterpolation(value).name if value in KeyframeInterpolation._value2member_map_ else str(value)


def _track_json(track_index: int, track) -> dict:
    codec = track.codec
    if not codec.has_json_form:
        raise NotImplementedError(f"Track {track.node}.{track.property_name} holds {track.element_type.engine_name}, which AnimJ cannot carry.")
    data: dict = {"node": track.node, "property": track.property_name}
    here = f"track {track_index} ({track.node}.{track.property_name})"

    def time_json(index: int, keyframe):
        return _at(f"{here}, keyframe {index}, time", _number_json, keyframe.time)

    def value_json(index: int, field: str, value):
        return _at(f"{here}, keyframe {index}, {field}", codec.to_json, value)

    if isinstance(track, RawTrack):
        data["interval"] = _at(f"{here}, interval", _number_json, track.interval)
        data["keyframes"] = [value_json(index, "value", frame) for index, frame in enumerate(track.frames)]
    elif isinstance(track, DiscreteTrack):
        data["keyframes"] = [{"time": time_json(index, keyframe), "value": value_json(index, "value", keyframe.value)}
                             for index, keyframe in enumerate(track.keyframes)]
    else:
        keyframes = []
        for index, keyframe in enumerate(track.keyframes):
            entry = {"time": time_json(index, keyframe), "value": value_json(index, "value", keyframe.value),
                     "interpolation": _interpolation_name(track.interpolation_at(index))}
            if track.tangents is not None:
                entry["leftTangent"] = value_json(index, "leftTangent", track.tangents[index].left)
                entry["rightTangent"] = value_json(index, "rightTangent", track.tangents[index].right)
            keyframes.append(entry)
        data["keyframes"] = keyframes
    return {"trackType": track.kind.name, "valueType": track.element_type.engine_name, "data": data}
