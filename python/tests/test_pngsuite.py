import pytest
from conftest import fixture_bytes, fixture_names

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import png
from resonite_assets.textures.png import PngColourType
from resonite_assets.textures.pixel_image import UnsupportedImageError

NAMES = [name[:-4] for name in fixture_names("pngsuite", "*.png") if name != "PngSuite.png"]
CORRUPT = [name for name in NAMES if name.startswith("x")]
VALID = [name for name in NAMES if not name.startswith("x")]


def read(name: str) -> png.PngImage:
    return png.read(fixture_bytes(f"pngsuite/{name}.png"))


@pytest.mark.parametrize("name", CORRUPT)
def test_every_corrupt_file_is_refused(name):
    with pytest.raises((AssetFormatError, UnsupportedImageError)):
        read(name)


@pytest.mark.parametrize("name", VALID)
def test_every_valid_file_reads_with_the_header_its_name_gives(name):
    info = read(name).info
    assert info.interlaced == (name[3] == "i")
    assert info.colour_type == PngColourType(int(name[4]))
    assert info.bit_depth == int(name[6:8])


def same_image_pairs() -> list[tuple[str, str]]:
    pairs = []
    for name in NAMES:
        if name.startswith("basi"):
            pairs.append((name, "basn" + name[4:]))
        if name.startswith("oi"):
            pairs.append((name, "basn" + name[4:]))
        if name[0] == "s" and name[3] == "i":
            pairs.append((name, name[:3] + "n" + name[4:]))
        if name.startswith("z") and name != "z00n2c08":
            pairs.append((name, "z00n2c08"))
    return pairs


def test_the_suite_is_all_there():
    assert len(CORRUPT) >= 10 and len(VALID) >= 150 and len(same_image_pairs()) >= 40


@pytest.mark.parametrize("name, reference", same_image_pairs())
def test_one_image_stored_two_ways_reads_the_same(name, reference):
    assert read(name).pixels.same_samples(read(reference).pixels), f"{name} differs from {reference}"
