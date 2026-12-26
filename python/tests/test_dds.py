import json

import numpy as np
import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import dds, mip_chain
from resonite_assets.textures.dds import DdsStorage
from resonite_assets.textures.mip_chain import ChainSettings, ColourSpace, EdgeMode, MipFilter

CASES = json.loads(fixture_bytes("dds/cases.json"))["cases"]


def settings_of(case, file):
    return ChainSettings(
        filter=MipFilter(case["filter"]),
        level_filters={int(level): MipFilter(name) for level, name in case["level_filters"].items()},
        edge=EdgeMode(case["edge"]),
        colour_space=ColourSpace(case["colour_space"]),
        normal_map=case["normal_map"],
        alpha_cutoff=case["alpha_cutoff"],
        supplied_levels={level: file.levels[level] for level in case["supplied_levels"]},
    )


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_each_fixture_is_rebuilt_from_its_level_zero_byte_for_byte(case):
    data = fixture_bytes(f"dds/{case['file']}")
    file = dds.decode(data)
    assert file.storage.value == case["storage"]
    assert len(file.levels) == case["levels"]

    rebuilt = mip_chain.build_dds(file.levels[0], settings_of(case, file))

    assert rebuilt.storage is file.storage
    assert dds.encode(rebuilt.storage, rebuilt.levels) == data
    assert dds.encode(file.storage, file.levels) == data


def test_mip_sizes_follow_the_engine_rule():
    assert dds.mip_sizes(100, 60) == [(100, 60), (50, 30), (25, 15), (12, 7), (6, 3), (3, 1), (1, 1)]
    assert dds.mip_sizes(64, 16)[-3:] == [(4, 1), (2, 1), (1, 1)]
    assert dds.mip_sizes(1, 1) == [(1, 1)]


def test_a_partial_chain_or_a_wrong_size_is_refused():
    levels = [dds.image(width, height) for width, height in dds.mip_sizes(8, 8)]
    with pytest.raises(ValueError):
        dds.encode(DdsStorage.BGRA8, levels[:2])
    levels[2] = np.zeros((3, 2, 4), dtype=np.float32)
    with pytest.raises(ValueError):
        dds.encode(DdsStorage.BGRA8, levels)


def test_bgra8_is_stored_blue_first():
    level = np.array([[[10 / 255, 20 / 255, 30 / 255, 40 / 255]]], dtype=np.float32)
    assert dds.encode(DdsStorage.BGRA8, [level])[-4:] == bytes([30, 20, 10, 40])


def test_the_smallest_exact_storage_is_chosen_and_a_smaller_request_is_refused():
    as_image = lambda values: np.array([[values]], dtype=np.float32)  # noqa: E731
    eight_bit, halves, floats = as_image([0, 1, 128 / 255, 1]), as_image([0.5, -2, 1000, 1]), as_image([0.1, 0, 0, 1])
    assert dds.choose_storage([eight_bit]) is DdsStorage.BGRA8
    assert dds.choose_storage([halves]) is DdsStorage.RGBA16F
    assert dds.choose_storage([eight_bit, halves]) is DdsStorage.RGBA32F
    assert dds.choose_storage([floats]) is DdsStorage.RGBA32F
    assert dds.choose_storage([eight_bit], DdsStorage.RGBA32F) is DdsStorage.RGBA32F
    with pytest.raises(ValueError):
        dds.choose_storage([halves], DdsStorage.BGRA8)


# The bits .NET's Half gives: a NaN is made quiet both ways and keeps its sign and top payload bits.
QUIET_NAN, SIGNALLING_NAN, NEGATIVE_ZERO, WIDENED_HALF_NAN = 0x7FC00000, 0x7F802000, 0x80000000, 0x7FC02000
STORED_SIGNALLING_NAN, SIGNALLING_HALF_NAN = 0x7E01, 0x7C01
PAYLOAD_OFFSET = 128


def _pixel(bits: int) -> np.ndarray:
    pixel = np.array([[[0, 0, 0, 1]]], dtype=np.float32)
    pixel.view(np.uint32)[0, 0, 0] = bits
    return pixel


def test_a_storage_holds_a_value_only_bit_for_bit():
    assert dds.choose_storage([_pixel(QUIET_NAN)]) is DdsStorage.RGBA16F
    assert dds.choose_storage([_pixel(SIGNALLING_NAN)]) is DdsStorage.RGBA32F
    assert dds.choose_storage([_pixel(NEGATIVE_ZERO)]) is DdsStorage.RGBA16F
    assert dds.choose_storage([_pixel(0)]) is DdsStorage.BGRA8


def test_half_nan_keeps_its_payload_and_is_made_quiet():
    data = bytearray(dds.encode(DdsStorage.RGBA16F, [_pixel(SIGNALLING_NAN)]))
    assert int.from_bytes(data[PAYLOAD_OFFSET:PAYLOAD_OFFSET + 2], "little") == STORED_SIGNALLING_NAN
    data[PAYLOAD_OFFSET:PAYLOAD_OFFSET + 2] = SIGNALLING_HALF_NAN.to_bytes(2, "little")
    assert int(dds.decode(bytes(data)).levels[0].view(np.uint32)[0, 0, 0]) == WIDENED_HALF_NAN


def test_a_size_whose_payload_overflows_is_refused():
    data = bytearray(dds.encode(DdsStorage.RGBA32F, [dds.image(1, 1)]))
    data[12:20] = (0x7FFFFFFF).to_bytes(4, "little") * 2
    with pytest.raises(AssetFormatError):
        dds.decode(bytes(data))


def test_channel_extremes_fold_as_math_min_and_max():
    for first, second in ((-0.0, 0.0), (0.0, -0.0)):
        minimum, maximum = mip_chain.channel_extremes(np.array([[[first] * 4, [second] * 4]], dtype=np.float32))
        assert np.signbit(minimum).all() and not np.signbit(maximum).any()
    minimum, maximum = mip_chain.channel_extremes(np.array([[[-0.0] * 4, [-0.0] * 4]], dtype=np.float32))
    assert np.signbit(maximum).all()
    minimum, maximum = mip_chain.channel_extremes(np.array([[[np.nan, 1, 1, 1], [0, 2, 2, 2]]], dtype=np.float32))
    assert np.isnan(minimum[0]) and np.isnan(maximum[0]) and minimum[1] == 1 and maximum[1] == 2


def test_compressed_and_dx10_layouts_are_refused_as_unsupported():
    data = dds.encode(DdsStorage.RGBA32F, [dds.image(1, 1)])
    for four_cc in (b"DXT1", b"DX10"):
        with pytest.raises(NotImplementedError):
            dds.decode(data[:84] + four_cc + data[88:])
    with pytest.raises(AssetFormatError):
        dds.decode(data[:100])
    with pytest.raises(AssetFormatError):
        dds.decode(data[:-1])


def test_each_level_uses_its_own_filter():
    source = dds.read_file(fixture_path("dds/box_srgb.dds")).levels[0]
    level_filters = {2: MipFilter.NEAREST, 3: MipFilter.LANCZOS}
    mixed = mip_chain.build(source, ChainSettings(level_filters=level_filters))
    whole = {each: mip_chain.build(source, ChainSettings(filter=each)) for each in MipFilter}
    for level in range(1, len(mixed)):
        assert np.array_equal(mixed[level], whole[level_filters.get(level, MipFilter.BOX)][level])
    assert not np.array_equal(mixed[2], whole[MipFilter.BOX][2])


def test_box_is_the_exact_area_average_on_odd_sizes():
    row = dds.image(5, 1)
    row[0, :, 0] = [1, 2, 3, 4, 5]
    level = mip_chain.resample(row, 2, 1, MipFilter.BOX, EdgeMode.CLAMP)
    assert level[0, 0, 0] == pytest.approx((1 + 2 + 0.5 * 3) / 2.5, abs=1e-5)
    assert level[0, 1, 0] == pytest.approx((0.5 * 3 + 4 + 5) / 2.5, abs=1e-5)


def test_wrap_reaches_across_the_edge_and_clamp_does_not():
    source = dds.image(16, 1)
    source[0, 0] = 1
    wrapped = mip_chain.resample(source, 8, 1, MipFilter.LANCZOS, EdgeMode.WRAP)
    clamped = mip_chain.resample(source, 8, 1, MipFilter.LANCZOS, EdgeMode.CLAMP)
    assert wrapped[0, 7, 0] > clamped[0, 7, 0]


def test_colour_curves_follow_the_engine_formulas():
    assert float(mip_chain.srgb_to_linear(0.5)) == ((0.5 + 0.055) / 1.055) ** 2.4
    assert float(mip_chain.linear_to_srgb(-0.0)) == 0.0
    assert np.signbit(mip_chain.linear_to_srgb(-0.0)) == np.False_


def test_a_bad_supplied_level_or_level_filter_is_refused():
    source = dds.image(16, 16)
    for supplied in ({2: np.zeros((5, 4, 4), np.float32)}, {0: source}, {9: dds.image(1, 1)}):
        with pytest.raises(ValueError):
            mip_chain.build(source, ChainSettings(supplied_levels=supplied))
    for level in (0, 5):
        with pytest.raises(ValueError):
            mip_chain.build(source, ChainSettings(level_filters={level: MipFilter.NEAREST}))
    with pytest.raises(ValueError):
        mip_chain.build(source, ChainSettings(alpha_cutoff=1.0))


@pytest.mark.parametrize(("space", "mip_filter", "channel", "value", "named"), [
    (ColourSpace.SRGB, MipFilter.BOX, 0, -4.0, "channel R is -4"),
    (ColourSpace.SRGB, MipFilter.BOX, 2, -np.inf, "channel B is -infinity"),
    (ColourSpace.LINEAR, MipFilter.LANCZOS, 1, np.inf, "channel G is infinity"),
    (ColourSpace.LINEAR, MipFilter.MITCHELL, 3, -np.inf, "channel A is -infinity"),
    (ColourSpace.LINEAR, MipFilter.BOX, 0, -4.0, None),
    (ColourSpace.SRGB, MipFilter.NEAREST, 0, -4.0, None),
    (ColourSpace.LINEAR, MipFilter.BOX, 1, np.inf, None),
    (ColourSpace.SRGB, MipFilter.LANCZOS, 0, np.nan, None),
])
def test_a_value_mip_generation_would_change_is_refused_by_texel_and_channel(space, mip_filter, channel, value, named):
    source = np.zeros((4, 4, 4), np.float32)
    source[1, 1, channel] = value
    settings = ChainSettings(colour_space=space, filter=mip_filter)
    if named is None:
        assert len(mip_chain.build(source, settings)) == 3
        return
    with pytest.raises(ValueError) as refusal:
        mip_chain.build(source, settings)
    assert f"texel (1, 1) {named}" in str(refusal.value)
