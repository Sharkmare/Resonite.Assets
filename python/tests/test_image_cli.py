import hashlib
import io
import json

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import cli
from resonite_assets.textures import png
from resonite_assets.textures.image_file import decode_frames
from resonite_assets.textures.pixel_image import PixelLayout

GOLDEN = json.loads(fixture_path("image_decode/golden.json").read_text())
REFUSED = [name for name, entry in GOLDEN.items() if entry.get("refused")]
ACCEPTED = [name for name, entry in GOLDEN.items() if not entry.get("refused")]
ATLASES = [name for name in ACCEPTED if "atlas" in GOLDEN[name]]


def run(*args) -> tuple[int, str, str]:
    output, errors = io.StringIO(), io.StringIO()
    code = cli.run([str(arg) for arg in args], output, errors)
    return code, output.getvalue(), errors.getvalue()


def test_the_golden_file_covers_every_kind_of_image():
    formats = {GOLDEN[name]["decode"]["format"] for name in ACCEPTED}
    assert formats == {"png", "jpeg", "gif", "webp", "dds"}
    assert len(ACCEPTED) > 150 and len(REFUSED) >= 10 and len(ATLASES) >= 10


@pytest.mark.parametrize("name", ACCEPTED)
def test_decode_prints_what_the_dotnet_command_prints(name):
    code, output, errors = run("image", "decode", fixture_path(name))
    assert code == cli.SUCCEEDED, errors
    assert json.loads(output) == GOLDEN[name]["decode"]
    keys = ["format", "width", "height", "storage", "engine_format", "levels"] if name.startswith("dds/") else ["format", "width", "height", "layout", "bit_depth", "animated", "loop_count", "frames"]
    assert output.endswith("\n") and list(json.loads(output)) == keys


@pytest.mark.parametrize("name", REFUSED)
def test_decode_of_a_file_the_reader_refuses_exits_1(name):
    code, output, errors = run("image", "decode", fixture_path(name))
    assert (code, output) == (cli.FAILED, "")
    assert errors.strip()


@pytest.mark.parametrize("name", ATLASES)
def test_atlas_prints_what_the_dotnet_command_prints(name):
    code, output, errors = run("image", "atlas", fixture_path(name))
    assert code == cli.SUCCEEDED, errors
    assert json.loads(output) == GOLDEN[name]["atlas"]


def test_atlas_of_a_still_exits_1_with_a_message():
    code, output, errors = run("image", "atlas", fixture_path("jpeg/colour_420.jpg"))
    assert (code, output) == (cli.FAILED, "")
    assert "no atlas" in errors


def test_a_still_png_is_one_frame_with_zero_delay():
    code, output, _ = run("image", "decode", fixture_path("pngsuite/basn2c08.png"))
    document = json.loads(output)
    assert code == cli.SUCCEEDED
    assert (document["animated"], document["loop_count"]) == (False, 0)
    assert document["frames"] == [{
        "sha256": hashlib.sha256(png.read(fixture_bytes("pngsuite/basn2c08.png")).pixels.samples).hexdigest(),
        "delay_numerator": 0, "delay_denominator": 1}]


def test_a_png_trns_colour_is_not_applied():
    code, output, _ = run("image", "decode", fixture_path("pngsuite/tbrn2c08.png"))
    assert code == cli.SUCCEEDED
    assert json.loads(output)["layout"] == "rgb"


@pytest.mark.parametrize("name", ["gif/pillow_four_frames.gif", "webp/animation_opaque.webp", "apng/rgb_three_frames.png", "jpeg/colour_444.jpg", "pngsuite/basn0g16.png"])
def test_to_png_writes_the_first_frame_exactly(scratch, name):
    target = scratch / "first.png"
    assert run("image", "to-png", fixture_path(name), target)[0] == cli.SUCCEEDED
    expected = decode_frames(fixture_bytes(name)).frames[0].canvas
    written = png.read(target.read_bytes()).pixels
    assert written.same_samples(expected)
    assert [path.name for path in scratch.iterdir()] == ["first.png"]


def test_to_png_of_a_refused_file_leaves_nothing_behind(scratch):
    target = scratch / "never.png"
    code, _, errors = run("image", "to-png", fixture_path(REFUSED[0]), target)
    assert (code, errors.strip() != "") == (cli.FAILED, True)
    assert list(scratch.iterdir()) == []


def test_a_file_that_is_no_image_exits_1(scratch):
    source = scratch / "notes.txt"
    source.write_bytes(b"hello")
    code, _, errors = run("image", "decode", source)
    assert code == cli.FAILED and "not a PNG, JPEG, GIF or WebP image" in errors


def test_a_missing_file_exits_1(scratch):
    assert run("image", "decode", scratch / "absent.png")[0] == cli.FAILED


@pytest.mark.parametrize("args", [
    ("image",),
    ("image", "decode"),
    ("image", "decode", "a.png", "b.png"),
    ("image", "to-png", "a.png"),
    ("image", "atlas"),
    ("image", "resize", "a.png"),
])
def test_misuse_exits_with_the_usage_code(args):
    code, output, errors = run(*args)
    assert (code, output) == (cli.MISUSED, "")
    assert "image takes" in errors


@pytest.mark.parametrize(("name", "layout"), [("trns_rgb.png", PixelLayout.RGBA), ("trns_gray4.png", PixelLayout.GRAY_ALPHA)])
def test_to_png_applies_the_transparent_colour(tmp_path, name, layout):
    target = tmp_path / "keyed.png"
    code, _, errors = run("image", "to-png", fixture_path(f"number_edges/images/{name}"), target)
    assert code == cli.SUCCEEDED, errors
    written = png.read(target.read_bytes()).pixels
    assert written.layout == layout
    assert 0 in bytes(written.samples)[int(layout) - 1::int(layout)]
