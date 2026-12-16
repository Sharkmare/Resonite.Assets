import json
import struct
import zlib

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import png
from resonite_assets.textures.animated_image import FrameDelay
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout

CASES = json.loads(fixture_path("apng/cases.json").read_text())["cases"]


def read_sample(samples: bytes, start: int, sample: int, bytes_per_sample: int) -> int:
    if bytes_per_sample == 1:
        return samples[start + sample]
    return samples[start + sample * 2] << 8 | samples[start + sample * 2 + 1]


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_every_fixture_frame_matches_its_expected_composite(case):
    apng = png.read_animated(fixture_bytes(f"apng/{case['file']}"))
    animation = apng.animation
    assert len(animation.frames) == case["frames"]
    assert animation.loop_count == case["plays"]
    assert (animation.still_fallback is None) == case["default_image_is_frame"]
    assert [FrameDelay(delay[0], delay[1]) for delay in case["delays"]] == [frame.delay for frame in animation.frames]
    expected = fixture_bytes(f"apng/{case['expected']}")
    bytes_per_sample = case["bit_depth"] // 8
    frame_bytes = case["width"] * case["height"] * 4 * bytes_per_sample
    assert len(expected) == frame_bytes * case["frames"]
    for index in range(case["frames"]):
        canvas = animation.frames[index].canvas
        assert (canvas.width, canvas.height, canvas.layout, canvas.bit_depth) == (case["width"], case["height"], PixelLayout.RGBA, case["bit_depth"])
        largest = max(
            abs(read_sample(expected, index * frame_bytes, sample, bytes_per_sample) - read_sample(canvas.samples, 0, sample, bytes_per_sample))
            for sample in range(frame_bytes // bytes_per_sample))
        assert largest <= case["tolerance"], f"frame {index} differs by up to {largest}; {case['source']} allows {case['tolerance']}"


def test_the_still_reader_returns_the_default_image_and_names_the_animation_chunks():
    file = fixture_bytes("apng/rgba8_every_operation_fallback.png")
    assert png.is_animated(file)
    still = png.read(file)
    animated = png.read_animated(file)
    assert still.pixels.same_samples(animated.animation.still_fallback)
    assert "acTL" in still.info.skipped_chunks
    assert "fdAT" in still.info.skipped_chunks


def test_a_still_png_is_not_animated_and_the_animated_reader_says_so():
    file = png.write(PixelImage(2, 2, PixelLayout.RGBA, 8))
    assert not png.is_animated(file)
    with pytest.raises(AssetFormatError, match="still PNG"):
        png.read_animated(file)


def find_chunk(file: bytes, name: str, occurrence: int) -> tuple[int, int]:
    position, seen = 8, 0
    while position < len(file):
        length = struct.unpack_from(">I", file, position)[0]
        if file[position + 4:position + 8].decode("ascii") == name:
            if seen == occurrence:
                return position, length
            seen += 1
        position += 12 + length
    raise AssertionError(f"No {name} number {occurrence}.")


def rewrite_chunk(file: bytearray, name: str, occurrence: int, edit) -> None:
    start, length = find_chunk(bytes(file), name, occurrence)
    data = bytearray(file[start + 8:start + 8 + length])
    edit(data)
    file[start + 8:start + 8 + length] = data
    struct.pack_into(">I", file, start + 8 + length, zlib.crc32(bytes(file[start + 4:start + 8 + length])))


def fixture_copy(name: str) -> bytearray:
    return bytearray(fixture_bytes(f"apng/{name}"))


def set_uint32(data: bytearray, offset: int, value: int) -> None:
    struct.pack_into(">I", data, offset, value)


def test_a_sequence_number_out_of_order_is_refused():
    file = fixture_copy("rgba16_every_operation.png")
    rewrite_chunk(file, "fdAT", 0, lambda data: set_uint32(data, 0, 99))
    with pytest.raises(AssetFormatError, match="sequence number 99"):
        png.read_animated(bytes(file))


def test_a_frame_outside_the_canvas_is_refused():
    file = fixture_copy("rgba16_every_operation.png")
    rewrite_chunk(file, "fcTL", 1, lambda data: set_uint32(data, 12, 6))
    with pytest.raises(AssetFormatError, match="outside the 12x10 image"):
        png.read_animated(bytes(file))


def test_a_frame_count_other_than_actl_declares_is_refused():
    file = fixture_copy("rgba16_every_operation.png")
    rewrite_chunk(file, "acTL", 0, lambda data: set_uint32(data, 0, 6))
    with pytest.raises(AssetFormatError, match="declares 6 frames; the file has 5"):
        png.read_animated(bytes(file))


def test_a_default_image_frame_smaller_than_the_canvas_is_refused():
    file = fixture_copy("rgba16_every_operation.png")
    rewrite_chunk(file, "fcTL", 0, lambda data: set_uint32(data, 4, 11))
    with pytest.raises(AssetFormatError, match="whole 12x10 image"):
        png.read_animated(bytes(file))


def test_a_damaged_animation_chunk_refuses_the_animation_but_not_the_still_image():
    file = fixture_copy("rgba16_every_operation.png")
    start, length = find_chunk(bytes(file), "fcTL", 2)
    file[start + 8 + length] ^= 0xFF
    assert "fcTL" in png.read(bytes(file)).info.damaged_chunks
    with pytest.raises(AssetFormatError, match="fails its CRC"):
        png.read_animated(bytes(file))


def test_a_dispose_operation_past_previous_is_refused():
    file = fixture_copy("rgba16_every_operation.png")

    def set_dispose(data: bytearray) -> None:
        data[24] = 3

    rewrite_chunk(file, "fcTL", 1, set_dispose)
    with pytest.raises(AssetFormatError, match="dispose operation 3"):
        png.read_animated(bytes(file))
