import json

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import gif
from resonite_assets.textures.animated_image import FrameDelay
from resonite_assets.textures.animation_atlas import AnimationAtlas
from resonite_assets.textures.gif import GifDispose
from resonite_assets.textures.pixel_image import PixelLayout

CASES = json.loads(fixture_path("gif/cases.json").read_text())["cases"]


def fixture(name: str) -> bytes:
    return fixture_bytes(f"gif/{name}")


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_every_fixture_frame_matches_its_expected_canvas_exactly(case):
    image = gif.read(fixture(case["file"]))
    animation = image.animation
    assert (animation.width, animation.height, len(animation.frames)) == (case["width"], case["height"], case["frames"])
    assert animation.loop_count == case["plays"]
    assert image.info.version == case["version"]
    assert [FrameDelay.from_centiseconds(delay) for delay in case["delays"]] == [frame.delay for frame in animation.frames]
    expected = fixture(case["expected"])
    frame_bytes = case["width"] * case["height"] * 4
    assert len(expected) == frame_bytes * case["frames"]
    for index in range(case["frames"]):
        canvas = animation.frames[index].canvas
        assert (canvas.layout, canvas.bit_depth) == (PixelLayout.RGBA, 8)
        assert expected[index * frame_bytes:(index + 1) * frame_bytes] == bytes(canvas.samples), f"{case['file']} frame {index}"


def test_controls_report_each_frame_as_the_file_stores_it():
    image = gif.read(fixture("all_dispose_and_transparency.gif"))
    controls = image.controls
    assert [control.dispose for control in controls] == [
        GifDispose.UNSPECIFIED, GifDispose.RESTORE_TO_PREVIOUS, GifDispose.RESTORE_TO_BACKGROUND, GifDispose.DO_NOT_DISPOSE, GifDispose.UNSPECIFIED]
    assert controls[4].dispose_value == 5
    assert [control.transparent_index for control in controls] == [None, 3, 0, 7, 1]
    assert (controls[1].x, controls[1].y, controls[1].width, controls[1].height) == (3, 2, 9, 7)
    assert image.info.netscape_loop_count == 3
    assert controls[3].delay_centiseconds == 65535
    assert gif.read(fixture("interlaced_thirteen_rows.gif")).controls[0].interlaced
    assert gif.read(fixture("local_palettes.gif")).controls[1].local_palette


def test_comments_and_the_screen_descriptor_are_kept_as_metadata():
    info = gif.read(fixture("extensions_are_skipped.gif")).info
    assert info.comments == ["hello"]
    assert info.netscape_loop_count == 1
    assert (info.width, info.height) == (8, 8)
    assert gif.read(fixture("no_global_table.gif")).info.global_palette is None


def test_a_file_without_a_trailer_still_reads_when_it_ends_between_blocks():
    file = fixture("single_global_palette.gif")
    assert file[-1] == 0x3B
    assert len(gif.read(file[:-1]).animation.frames) == 1


def test_a_wrong_signature_is_refused():
    file = bytearray(fixture("single_global_palette.gif"))
    file[0:6] = b"GIF89b"
    with pytest.raises(AssetFormatError, match="does not start with"):
        gif.read(bytes(file))


def test_a_file_cut_inside_its_image_data_is_refused():
    file = fixture("noise_fills_the_code_table.gif")
    with pytest.raises(AssetFormatError, match="ends inside"):
        gif.read(file[:len(file) // 2])


def test_image_data_that_stops_early_is_refused_with_its_pixel_counts():
    file = bytearray(fixture("runs_use_the_repeat_code.gif"))
    end_of_data = file.rindex(0x3B) - 1
    file[end_of_data - 2] = 0x01
    with pytest.raises(AssetFormatError, match="of its 4096 pixels"):
        gif.read(bytes(file))


@pytest.mark.parametrize("shifted_left", [1, 15])
def test_a_frame_outside_the_logical_screen_is_refused(shifted_left):
    file = bytearray(fixture("all_dispose_and_transparency.gif"))
    descriptor = file.index(0x2C, 6 + 7 + 24)
    file[descriptor + 1] = shifted_left
    with pytest.raises(AssetFormatError, match="outside the 20x14 logical screen"):
        gif.read(bytes(file))


def test_a_colour_past_the_table_is_refused():
    file = b"GIF89a" + bytes([2, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x2C, 0, 0, 0, 0, 2, 0, 1, 0, 0, 3, 2, 0x58, 0x90, 0, 0x3B])
    with pytest.raises(AssetFormatError, match="uses colour 5, and its table holds 2"):
        gif.read(file)


def test_a_file_with_no_image_is_refused():
    header = fixture("single_global_palette.gif")[:6 + 7 + 3 * 16]
    with pytest.raises(AssetFormatError, match="holds no image"):
        gif.read(header + bytes([0x3B]))


def test_a_byte_that_starts_no_block_is_refused():
    header = fixture("single_global_palette.gif")[:6 + 7 + 3 * 16]
    with pytest.raises(AssetFormatError, match="not a block introducer"):
        gif.read(header + bytes([0x55]))


def test_a_decoded_gif_packs_into_an_atlas_with_its_own_delays():
    atlas = AnimationAtlas.pack(gif.read(fixture("pillow_four_frames.gif")).animation)
    assert atlas.timing.total == FrameDelay.from_centiseconds(24)
    assert atlas.frame_count == 4
