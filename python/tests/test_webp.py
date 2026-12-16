import json

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import webp
from resonite_assets.textures.animated_image import FrameDelay
from resonite_assets.textures.animation_atlas import AnimationAtlas
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout
from resonite_assets.textures.webp import WebPCompression

CASES = json.loads(fixture_path("webp/cases.json").read_text())["cases"]
SYNTHETIC_CHUNK_START = 20
SYNTHETIC_LOSSY = "synthetic_16x16_1_partitions_normal_filter.webp"


def fixture(name: str) -> bytes:
    return fixture_bytes(f"webp/{name}")


def as_rgba(image: PixelImage) -> bytes:
    if image.layout == PixelLayout.RGBA:
        return bytes(image.samples)
    rgba = bytearray(image.width * image.height * 4)
    for pixel in range(image.width * image.height):
        rgba[pixel * 4:pixel * 4 + 3] = image.samples[pixel * 3:pixel * 3 + 3]
        rgba[pixel * 4 + 3] = 255
    return bytes(rgba)


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_every_fixture_decodes_to_its_expected_pixels_exactly(case):
    decoded = webp.read(fixture(case["file"]))
    expected = fixture(case["expected"])
    frame_bytes = case["width"] * case["height"] * 4
    assert len(expected) == frame_bytes * case["frames"]
    if case["frames"] == 1 and decoded.animation is None:
        still = decoded.still
        assert (still.width, still.height) == (case["width"], case["height"])
        assert still.has_alpha == case["alpha"]
        assert expected == as_rgba(still), f"{case['file']} differs from its expected pixels"
        return
    animation = decoded.animation
    assert (animation.width, animation.height, len(animation.frames)) == (case["width"], case["height"], case["frames"])
    assert animation.loop_count == case["loop_count"]
    assert [FrameDelay.from_milliseconds(delay) for delay in case["delays"]] == [frame.delay for frame in animation.frames]
    for index in range(case["frames"]):
        assert expected[index * frame_bytes:(index + 1) * frame_bytes] == bytes(animation.frames[index].canvas.samples), f"{case['file']} frame {index}"


def test_a_still_reports_that_it_is_lossless_and_has_no_controls():
    decoded = webp.read(fixture("gradient_method_6.webp"))
    assert decoded.still_compression == WebPCompression.LOSSLESS
    assert decoded.controls == []
    assert not decoded.info.is_animated


def test_metadata_chunks_are_kept_as_stored():
    info = webp.read(fixture("metadata.webp")).info
    assert info.icc_profile == b"profile bytes"
    assert info.exif == b"exif bytes"
    assert info.xmp == b"<x:xmpmeta/>"
    assert (info.canvas_width, info.canvas_height) == (32, 32)


def test_an_animation_reports_each_frame_as_the_file_stores_it():
    decoded = webp.read(fixture("animation_with_alpha.webp"))
    assert decoded.info.is_animated
    assert decoded.info.background_bgra is not None
    assert len(decoded.controls) == len(decoded.animation.frames)
    assert all(control.compression == WebPCompression.LOSSLESS for control in decoded.controls)
    assert all(control.x % 2 == 0 and control.y % 2 == 0 for control in decoded.controls)
    assert [control.duration_milliseconds for control in decoded.controls] == [30, 30, 60, 90, 120]


def test_a_file_that_is_not_riff_webp_is_refused():
    assert not webp.is_webp(b"RIFF\0\0\0\0WAVE")
    with pytest.raises(AssetFormatError):
        webp.read(b"RIFF\0\0\0\0WAVEdata")


def test_a_truncated_lossless_stream_is_refused_rather_than_padded():
    file = fixture("noise_rgb.webp")
    with pytest.raises(AssetFormatError):
        webp.read(file[:len(file) // 2])


def test_a_wrong_lossless_signature_or_version_is_refused():
    file = fixture("one_by_one.webp")
    start = 20
    assert file[start] == 0x2F
    bad_signature = bytearray(file)
    bad_signature[start] = 0x2E
    with pytest.raises(AssetFormatError):
        webp.read(bytes(bad_signature))
    bad_version = bytearray(file)
    bad_version[start + 4] |= 0x20
    with pytest.raises(AssetFormatError):
        webp.read(bytes(bad_version))


def test_a_lossy_still_reports_that_it_is_lossy_and_alpha_comes_from_its_chunk():
    assert webp.read(fixture("lossy_gradient_quality_90.webp")).still_compression == WebPCompression.LOSSY
    assert webp.read(fixture("lossy_gradient_quality_90.webp")).still.layout == PixelLayout.RGB
    assert webp.read(fixture("lossy_with_alpha.webp")).still.layout == PixelLayout.RGBA
    animation = webp.read(fixture("animation_lossy_with_alpha.webp"))
    assert all(control.has_alpha_chunk and control.compression == WebPCompression.LOSSY for control in animation.controls)


def damaged_synthetic(position: int, *values: int, merge_or: bool = False) -> bytes:
    file = bytearray(fixture(SYNTHETIC_LOSSY))
    for offset, value in enumerate(values):
        if merge_or:
            file[position + offset] |= value
        else:
            file[position + offset] = value
    return bytes(file)


def test_a_lossy_frame_that_is_not_a_key_frame_is_refused():
    with pytest.raises(AssetFormatError):
        webp.read(damaged_synthetic(SYNTHETIC_CHUNK_START, 1, merge_or=True))


def test_a_lossy_frame_without_its_start_code_is_refused():
    with pytest.raises(AssetFormatError):
        webp.read(damaged_synthetic(SYNTHETIC_CHUNK_START + 3, 0x00))


def test_a_lossy_frame_of_size_zero_is_refused():
    with pytest.raises(AssetFormatError):
        webp.read(damaged_synthetic(SYNTHETIC_CHUNK_START + 6, 0x00, 0x00))


def test_a_first_partition_longer_than_the_chunk_is_refused():
    with pytest.raises(AssetFormatError):
        webp.read(damaged_synthetic(SYNTHETIC_CHUNK_START + 2, 0xFF))


def test_a_truncated_lossy_stream_is_refused():
    file = fixture("lossy_noise_quality_75.webp")
    with pytest.raises(AssetFormatError):
        webp.read(file[:len(file) // 2])


def test_an_alpha_chunk_with_an_unknown_compression_or_too_few_bytes_is_refused():
    raw = fixture("synthetic_alpha_filter_0_raw.webp")
    alpha_header = raw.index(b"ALPH", 12)
    unknown = bytearray(raw)
    unknown[alpha_header + 8] = 0x02
    with pytest.raises(AssetFormatError):
        webp.read(bytes(unknown))
    shortened = bytearray(raw)
    shortened[alpha_header + 4] = 10
    with pytest.raises(AssetFormatError):
        webp.read(bytes(shortened))


def test_an_animation_atlas_packs_from_the_decoded_frames():
    decoded = webp.read(fixture("animation_opaque.webp"))
    assert AnimationAtlas.pack(decoded.animation).frame_count == 5
