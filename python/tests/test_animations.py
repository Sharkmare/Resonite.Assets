import struct
from pathlib import Path

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import animj, animx
from resonite_assets.animations import (Animation, CurveTrack, DiscreteTrack, KeyframeInterpolation, RawTrack,
                                        Tangents, TrackKind, create_track)
from resonite_assets.binary import AssetFormatError, Float32Layout, Writer
from resonite_assets.compression import AssetEncoding
from resonite_assets.values import FLOAT4X4_IDENTITY, ElementType


def test_curve_insert_follows_the_engine_order_and_array_rules():
    animation = animj.read_file(fixture_path("animj/curve_interpolations.animj"))
    mixed = animation.tracks[1]
    assert [keyframe.time for keyframe in mixed.keyframes] == [0.0, 0.5, 1.0, 1.0]
    assert mixed.keyframes[3].value == (4.0, 5.0, 6.0)
    assert mixed.interpolations == [KeyframeInterpolation.Linear, KeyframeInterpolation.Hold,
                                    KeyframeInterpolation.Tangent, KeyframeInterpolation.CubicBezier]
    assert mixed.tangents[0] == Tangents((0.0, 0.0, 0.0), (0.0, 0.0, 0.0))
    assert animation.tracks[2].interpolations is None


# KeyframeOrder.InsertionIndex puts a time before equal times unless it is at or past the last key.
def test_insert_appends_at_the_end_and_otherwise_goes_before_equal_times():
    track = DiscreteTrack(ElementType.INT)
    for time, value in ((1, 10), (3, 30), (1, 11), (2, 20), (0, 0), (3, 31)):
        track.insert(time, value)
    assert [keyframe.value for keyframe in track.keyframes] == [0, 11, 10, 20, 30, 31]
    with pytest.raises(ValueError):
        track.insert(-1, 5)


def test_first_curve_key_sets_the_shared_interpolation_and_a_different_one_splits_it():
    track = CurveTrack(ElementType.FLOAT)
    track.insert(0, 1.0, KeyframeInterpolation.Hold)
    assert track.shared_interpolation == KeyframeInterpolation.Hold and track.interpolations is None
    track.insert(1, 2.0, KeyframeInterpolation.Hold)
    assert track.interpolations is None
    track.insert(2, 3.0, KeyframeInterpolation.Tangent, 0.5, 0.25)
    assert track.interpolations == [KeyframeInterpolation.Hold, KeyframeInterpolation.Hold, KeyframeInterpolation.Tangent]
    assert track.tangents == [Tangents(0.0, 0.0), Tangents(0.0, 0.0), Tangents(0.5, 0.25)]


def test_version_0_packs_kind_and_element_type_into_one_byte():
    writer = Writer()
    writer.string("AnimX")
    writer.int32(0)
    writer.var_uint(1)
    writer.float32(1)
    writer.string("Old")
    writer.byte(AssetEncoding.PLAIN)
    writer.byte((ElementType.FLOAT << 1) | 1)
    writer.string("Node")
    writer.string("Property")
    writer.var_uint(1)
    writer.byte(0)
    writer.byte(KeyframeInterpolation.Linear)
    writer.float32(0.5)
    writer.float32(0)
    animation = animx.read(writer.getvalue())
    (track,) = animation.tracks
    assert isinstance(track, CurveTrack) and track.element_type == ElementType.FLOAT
    assert track.shared_interpolation == KeyframeInterpolation.Linear
    assert (track.keyframes[0].time, track.keyframes[0].value) == (0.0, 0.5)


def test_animj_refuses_a_track_whose_properties_are_out_of_order():
    with pytest.raises(AssetFormatError):
        animj.parse('{"tracks":[{"valueType":"float","trackType":"Raw","data":{}}]}')


def test_animj_refuses_a_track_with_an_extra_property():
    with pytest.raises(AssetFormatError):
        animj.parse('{"tracks":[{"trackType":"Raw","valueType":"float","data":{},"extra":1}]}')


def test_animj_track_type_is_case_sensitive_but_takes_its_number():
    with pytest.raises(AssetFormatError):
        animj.parse('{"tracks":[{"trackType":"raw","valueType":"float","data":{}}]}')
    animation = animj.parse('{"tracks":[{"trackType":"1","valueType":"float","data":{}}]}')
    assert animation.tracks[0].kind == TrackKind.Discrete


def test_animj_applies_the_importer_defaults():
    text = """
        {"name":"Defaults","tracks":[
          {"trackType":"Curve","valueType":"color","data":{"node":"N","property":"Tint","keyframes":[
            {"time":2,"value":{"r":1,"g":0,"b":0}},{"time":1,"value":{"r":0,"g":1,"b":0},"interpolation":"linear"}]}},
          {"trackType":"Raw","valueType":"float","data":{"node":"N","property":"Raw","interval":4,"keyframes":[1,2,3]}}]}
        """
    animation = animj.parse(text)
    tint = animation.tracks[0]
    assert tint.keyframes[0].value == (0.0, 1.0, 0.0, 1.0)
    assert tint.interpolation_at(0) == KeyframeInterpolation.Linear
    assert tint.interpolation_at(1) == KeyframeInterpolation.Hold
    # A zero global duration takes the longest track, and a raw track reports its interval.
    assert animation.global_duration == 4.0


def test_animj_cannot_write_a_matrix_track():
    animation = Animation(tracks=[RawTrack(ElementType.FLOAT4X4, interval=1, frames=[FLOAT4X4_IDENTITY])])
    with pytest.raises(NotImplementedError):
        animj.dumps(animation)


def test_bezier_tracks_are_refused():
    with pytest.raises(NotImplementedError):
        create_track(TrackKind.Bezier, ElementType.FLOAT)


def test_negative_global_duration_is_refused():
    with pytest.raises(ValueError):
        animx.to_bytes(Animation(global_duration=-1))


def test_raw_string_tracks_keep_nulls():
    track = RawTrack(ElementType.STRING, "N", "Text", 0.5, ["a", None, ""])
    read = animx.read(animx.to_bytes(Animation(tracks=[track]), AssetEncoding.PLAIN))
    assert read.tracks[0].frames == ["a", None, ""]


def test_every_value_type_round_trips_through_animj():
    for name in ("curve_all_types", "discrete_all_types", "raw_all_types"):
        plain = fixture_bytes(f"animx/{name}.plain.animx")
        written = animx.read(plain)
        written.tracks = [track for track in written.tracks if track.element_type.has_json_form]
        through_json = animj.parse(animj.dumps(written))
        through_json.global_duration = written.global_duration
        assert animx.to_bytes(through_json, AssetEncoding.PLAIN) == animx.to_bytes(written, AssetEncoding.PLAIN)


def test_nan_times_and_values_keep_their_bits():
    def single(bits):
        return Float32Layout(1).unpack_from(bits.to_bytes(4, "little"))[0]

    raw = RawTrack(ElementType.FLOAT, "n", "raw", single(0x7FC00001), [0.5, single(0x7F800001), single(0xFFC00000)])
    discrete = DiscreteTrack(ElementType.FLOAT3, "n", "discrete")
    discrete.insert(1.0, (single(0x7FA00000), -0.0, float("inf")))
    discrete.insert(single(0x7FC00002), (1.0, 2.0, 3.0))
    curve = CurveTrack(ElementType.DOUBLE, "n", "curve")
    curve.insert(1.0, struct.unpack("<d", (0x7FF0000000000001).to_bytes(8, "little"))[0])
    curve.insert(single(0x7FC00004), 2.0)
    curve.insert(2.0, 3.0)
    built = Animation("nan", single(0x7FC00003), [raw, discrete, curve])
    expected = (Path(__file__).parents[2] / "fixtures/number_edges/containers/nan.animx").read_bytes()
    assert animx.to_bytes(built, AssetEncoding.PLAIN) == expected
    assert animx.to_bytes(animx.read(expected), AssetEncoding.PLAIN) == expected
    assert built.max_track_duration == 2.0
