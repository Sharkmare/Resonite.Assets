import numpy as np
import pytest

from resonite_assets.textures import dds, metallic_map, png
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout, RgbaImage


def every_sample(bit_depth: int) -> PixelImage:
    """Every sample value of the depth once in each channel, read as RGBA."""
    count = 1 << bit_depth
    side = 16 if bit_depth == 8 else 256
    image = PixelImage(side, count // side, PixelLayout.RGBA, bit_depth)
    for index in range(count):
        put(image, index * 4, index, bit_depth)
        put(image, index * 4 + 1, count - 1 - index, bit_depth)
        put(image, index * 4 + 2, index * 7 % count, bit_depth)
        put(image, index * 4 + 3, index * 13 % count, bit_depth)
    return image


def put(image: PixelImage, sample_index: int, value: int, bit_depth: int) -> None:
    if bit_depth == 8:
        image.samples[sample_index] = value
        return
    image.samples[sample_index * 2] = value >> 8
    image.samples[sample_index * 2 + 1] = value & 0xFF


def only_sample(value, bit_depth: int) -> int:
    pixels = np.array([value, 0, 0, 0], dtype=np.float32)
    return PixelImage.from_rgba_image(RgbaImage(1, 1, pixels), bit_depth).sample(0, 0, 0)


@pytest.mark.parametrize("bit_depth", [8, 16])
def test_every_sample_comes_back_from_floats_unchanged(bit_depth):
    original = every_sample(bit_depth)
    back = PixelImage.from_rgba_image(original.to_rgba_image(), bit_depth)
    assert back.same_samples(original)


def test_eight_bit_samples_become_floats_that_bgra8_holds_exactly():
    floats = every_sample(8).to_rgba_image()
    assert dds.holds_exactly(floats.pixels.reshape(floats.height, floats.width, 4), dds.DdsStorage.BGRA8)


@pytest.mark.parametrize("value, bit_depth, expected", [(0.0, 8, 0), (1.0, 8, 255), (0.5, 8, 128), (0.5, 16, 32768), (1.0, 16, 65535)])
def test_values_round_to_the_nearest_sample_with_halves_up(value, bit_depth, expected):
    assert only_sample(np.float32(value), bit_depth) == expected


@pytest.mark.parametrize("bit_depth, expected", [(8, 127), (16, 32767)])
def test_just_below_a_half_rounds_down(bit_depth, expected):
    assert only_sample(np.nextafter(np.float32(0.5), np.float32(0)), bit_depth) == expected


@pytest.mark.parametrize("bit_depth", [8, 16])
def test_a_value_a_hair_inside_a_step_stays_on_its_sample(bit_depth):
    maximum = (1 << bit_depth) - 1
    step = np.float32(3) / np.float32(maximum)
    assert only_sample(np.nextafter(step, np.float32(0)), bit_depth) == 3
    assert only_sample(np.nextafter(step, np.float32(1)), bit_depth) == 3


def test_negative_zero_is_zero():
    assert only_sample(np.float32(-0.0), 8) == 0


@pytest.mark.parametrize("value", [-1e-7, 1.0000001, float("nan"), float("inf"), float("-inf")])
def test_a_value_outside_zero_to_one_is_refused_not_clamped(value):
    image = RgbaImage(2, 1, np.array([0, 0, 0, 0, 0, 0, value, 0], dtype=np.float32))
    with pytest.raises(ValueError, match=r"Texel \(1, 0\) channel 2"):
        PixelImage.from_rgba_image(image, 8)


@pytest.mark.parametrize("bit_depth", [4, 32])
def test_depths_other_than_8_and_16_are_refused(bit_depth):
    with pytest.raises(ValueError):
        PixelImage.from_rgba_image(RgbaImage(1, 1), bit_depth)


@pytest.mark.parametrize("bit_depth", [8, 16])
def test_a_gltf_metallic_roughness_png_repacks_to_the_exact_map(bit_depth):
    count = 1 << bit_depth
    maximum = count - 1
    side = 16 if bit_depth == 8 else 256
    source = PixelImage(side, count // side, PixelLayout.RGB, bit_depth)
    expected = PixelImage(side, count // side, PixelLayout.RGBA, bit_depth)
    for index in range(count):
        roughness = maximum - index
        metallic = index
        put(source, index * 3, index * 5 % count, bit_depth)
        put(source, index * 3 + 1, roughness, bit_depth)
        put(source, index * 3 + 2, metallic, bit_depth)
        for channel in range(3):
            put(expected, index * 4 + channel, metallic, bit_depth)
        put(expected, index * 4 + 3, maximum - roughness, bit_depth)
    source_png = png.write(source)

    read = png.read(source_png)
    rgba = read.pixels.to_rgba_image()
    packed = metallic_map.from_gltf_metallic_roughness(rgba.pixels.reshape(rgba.height, rgba.width, 4))
    map_image = PixelImage.from_rgba_image(RgbaImage(rgba.width, rgba.height, packed.reshape(-1)), read.info.bit_depth)

    assert map_image.same_samples(expected)
    assert png.write(map_image) == png.write(expected)
