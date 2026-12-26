import random
import struct
import zlib

import numpy as np
import pytest

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import png
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout, UnsupportedImageError
from resonite_assets.textures.png import PngColourType, PngFilterChoice, PngInfo, PngWriteOptions

SIZES = [(1, 1), (2, 3), (7, 5), (9, 9), (33, 17)]


def noise(width: int, height: int, layout: PixelLayout, bit_depth: int, seed: int) -> PixelImage:
    generator = random.Random(seed)
    image = PixelImage(width, height, layout, bit_depth)
    image.samples[:] = bytes(generator.randrange(256) for _ in range(len(image.samples)))
    return image


def chunk(chunk_type: str, data: bytes) -> bytes:
    type_bytes = chunk_type.encode("ascii")
    return struct.pack(">I", len(data)) + type_bytes + data + struct.pack(">I", zlib.crc32(data, zlib.crc32(type_bytes)))


def build_png(width, height, bit_depth, colour_type, filtered_rows: bytes, interlaced=False, before_data=()) -> bytes:
    """Built chunk by chunk, so a test says exactly what the file holds, even what a writer refuses."""
    header = struct.pack(">IIBBBBB", width, height, bit_depth, int(colour_type), 0, 0, 1 if interlaced else 0)
    parts = [png.SIGNATURE, chunk("IHDR", header)]
    parts.extend(chunk(kind, data) for kind, data in before_data)
    parts.append(chunk("IDAT", zlib.compress(filtered_rows)))
    parts.append(chunk("IEND", b""))
    return b"".join(parts)


def chunk_offset(file: bytes, chunk_type: str) -> int:
    position = len(png.SIGNATURE)
    while position < len(file):
        length = struct.unpack_from(">I", file, position)[0]
        if file[position + 4:position + 8].decode("ascii") == chunk_type:
            return position
        position += 12 + length
    raise AssertionError(f"No {chunk_type} chunk.")


def refix_crc(file: bytearray, chunk_start: int) -> None:
    length = struct.unpack_from(">I", file, chunk_start)[0]
    crc = zlib.crc32(bytes(file[chunk_start + 4:chunk_start + 8 + length]))
    struct.pack_into(">I", file, chunk_start + 8 + length, crc)


def test_the_standard_crc_check_value_is_what_chunks_carry():
    assert zlib.crc32(b"123456789") == 0xCBF43926
    file = build_png(1, 1, 8, PngColourType.GRAY, b"\x00\x07")
    header_start = chunk_offset(file, "IHDR")
    assert struct.unpack_from(">I", file, header_start + 8 + 13)[0] == zlib.crc32(file[header_start + 4:header_start + 8 + 13])


@pytest.mark.parametrize("layout", list(PixelLayout))
@pytest.mark.parametrize("bit_depth", [8, 16])
@pytest.mark.parametrize("filter_choice, interlaced", [(choice, False) for choice in PngFilterChoice] + [(PngFilterChoice.ADAPTIVE, True)])
def test_read_of_write_gives_back_every_sample(layout, bit_depth, filter_choice, interlaced):
    for width, height in SIZES:
        image = noise(width, height, layout, bit_depth, width * 31 + height)
        file = png.write(image, PngWriteOptions(filter=filter_choice, interlaced=interlaced))
        read = png.read(file)
        assert image.same_samples(read.pixels), f"{width}x{height} {layout} {bit_depth}-bit {filter_choice}"
        assert read.info.interlaced == interlaced
        assert read.info.bit_depth == bit_depth


def test_adaptive_filtering_uses_more_than_one_filter_on_a_mixed_image():
    image = PixelImage(64, 64, PixelLayout.RGB, 8)
    generator = random.Random(7)
    for y in range(64):
        for x in range(64 * 3):
            image.samples[y * 192 + x] = (x + y) & 0xFF if y < 32 else generator.randrange(256)
    file = png.write(image)
    idat = chunk_offset(file, "IDAT")
    length = struct.unpack_from(">I", file, idat)[0]
    raw = zlib.decompress(file[idat + 8:idat + 8 + length])
    filters = {raw[row * 193] for row in range(64)}
    assert len(filters) > 1, f"Every row used filter {filters}."
    assert image.same_samples(png.read(file).pixels)


@pytest.mark.parametrize("level", [0, 1, 6, 9])
def test_every_compression_level_reads_back_the_same_samples(level):
    image = noise(33, 17, PixelLayout.RGBA, 8, level)
    assert image.same_samples(png.read(png.write(image, PngWriteOptions(compression=level))).pixels)


@pytest.mark.parametrize("level", [-1, 10])
def test_a_compression_level_outside_zero_to_nine_is_refused(level):
    with pytest.raises(ValueError, match="compression level is 0 to 9"):
        png.write(noise(2, 2, PixelLayout.GRAY, 8, 1), PngWriteOptions(compression=level))


def test_metadata_is_read_and_written_back_without_being_applied():
    image = noise(5, 4, PixelLayout.RGB, 16, 3)
    profile = b"not a real profile, only bytes to carry"
    metadata = PngInfo(
        colour_type=PngColourType.RGB, bit_depth=16, gamma=45455, srgb_intent=1, icc_profile_name="Test profile",
        icc_profile=profile, transparent_colour=(1, 2, 3))
    read = png.read(png.write(image, PngWriteOptions(metadata=metadata)))
    assert image.same_samples(read.pixels)
    assert read.info.gamma == 45455
    assert read.info.srgb_intent == 1
    assert read.info.icc_profile_name == "Test profile"
    assert read.info.icc_profile == profile
    assert tuple(read.info.transparent_colour) == (1, 2, 3)


@pytest.mark.parametrize("bit_depth, row, expected", [
    (1, bytes([0b1010_0000]), bytes([255, 0, 255])),
    (2, bytes([0b0001_1011]), bytes([0, 85, 170])),
    (4, bytes([0x0F, 0x80]), bytes([0, 255, 136])),
])
def test_gray_below_8_bits_is_scaled_by_repeating_its_bits(bit_depth, row, expected):
    read = png.read(build_png(3, 1, bit_depth, PngColourType.GRAY, b"\x00" + row))
    assert read.pixels.layout == PixelLayout.GRAY
    assert read.pixels.bit_depth == 8
    assert bytes(read.pixels.samples) == expected


def test_a_palette_image_with_trns_becomes_rgba_and_entries_past_trns_are_opaque():
    palette = bytes([10, 20, 30, 40, 50, 60, 70, 80, 90])
    file = build_png(3, 1, 2, PngColourType.PALETTE, bytes([0, 0b0001_1000]), False, [("PLTE", palette), ("tRNS", bytes([128]))])
    read = png.read(file)
    assert read.pixels.layout == PixelLayout.RGBA
    assert bytes(read.pixels.samples) == bytes([10, 20, 30, 128, 40, 50, 60, 255, 70, 80, 90, 255])


def test_a_palette_index_past_the_palette_is_refused():
    file = build_png(1, 1, 8, PngColourType.PALETTE, bytes([0, 2]), False, [("PLTE", bytes([1, 2, 3, 4, 5, 6]))])
    with pytest.raises(AssetFormatError, match="palette index 2"):
        png.read(file)


def test_a_trns_colour_becomes_alpha_only_when_asked():
    file = build_png(3, 1, 4, PngColourType.GRAY, bytes([0, 0x5F, 0x50]), False, [("tRNS", bytes([0, 5]))])
    read = png.read(file)
    assert read.pixels.layout == PixelLayout.GRAY
    assert bytes(read.pixels.samples) == bytes([85, 255, 85])
    assert bytes(read.with_transparent_colour_as_alpha().samples) == bytes([85, 0, 255, 255, 85, 0])


def test_adam7_with_empty_passes_reads_the_same_as_plain():
    for width, height in [(1, 1), (1, 9), (9, 1), (3, 2), (8, 8)]:
        image = noise(width, height, PixelLayout.RGBA, 8, width + height)
        plain = png.read(png.write(image)).pixels
        interlaced = png.read(png.write(image, PngWriteOptions(interlaced=True))).pixels
        assert plain.same_samples(interlaced), f"{width}x{height}"


def test_a_damaged_chunk_fails_its_crc():
    file = bytearray(png.write(noise(8, 8, PixelLayout.RGB, 8, 1)))
    file[chunk_offset(bytes(file), "IDAT") + 10] ^= 0x01
    with pytest.raises(AssetFormatError) as refusal:
        png.read(bytes(file))
    assert "IDAT" in str(refusal.value)
    assert "CRC" in str(refusal.value)


def test_a_damaged_ancillary_chunk_is_dropped_by_name_and_the_image_kept():
    image = noise(3, 3, PixelLayout.RGB, 8, 2)
    metadata = PngInfo(colour_type=PngColourType.RGB, bit_depth=8, gamma=45455)
    file = bytearray(png.write(image, PngWriteOptions(metadata=metadata)))
    file[chunk_offset(bytes(file), "gAMA") + 8] ^= 0x01
    read = png.read(bytes(file))
    assert image.same_samples(read.pixels)
    assert read.info.gamma is None
    assert read.info.damaged_chunks == ["gAMA"]


def test_damaged_image_data_with_a_valid_crc_fails_the_zlib_check():
    file = bytearray(build_png(4, 4, 8, PngColourType.GRAY, bytes(4 * 5)))
    idat = chunk_offset(bytes(file), "IDAT")
    length = struct.unpack_from(">I", file, idat)[0]
    file[idat + 8 + length - 1] ^= 0xFF
    refix_crc(file, idat)
    with pytest.raises(AssetFormatError):
        png.read(bytes(file))


def test_image_data_is_read_through_to_the_zlib_checksum_past_extra_bytes():
    file = bytearray(build_png(2, 2, 8, PngColourType.GRAY, bytes(2 * 3 + 4096)))
    assert bytes(png.read(bytes(file)).pixels.samples) == bytes(4)
    idat = chunk_offset(bytes(file), "IDAT")
    length = struct.unpack_from(">I", file, idat)[0]
    file[idat + 8 + length - 1] ^= 0xFF
    refix_crc(file, idat)
    with pytest.raises(AssetFormatError):
        png.read(bytes(file))


def test_image_data_cut_short_of_its_checksum_still_reads_as_dotnet_does():
    stream = zlib.compress(bytes([0, 1, 2, 3, 4, 5, 6, 7]))[:-4]
    header = struct.pack(">IIBBBBB", 2, 2, 8, 0, 0, 0, 0)
    file = png.SIGNATURE + chunk("IHDR", header) + chunk("IDAT", stream) + chunk("IEND", b"")
    assert bytes(png.read(file).pixels.samples) == bytes([1, 2, 4, 8])


def test_paeth_breaks_a_tie_between_above_and_upper_left_towards_above():
    file = build_png(2, 2, 8, PngColourType.GRAY, bytes([0, 10, 8, 4, 1, 0]))
    assert bytes(png.read(file).pixels.samples) == bytes([10, 8, 11, 8])


@pytest.mark.parametrize("colour_type, channels", [(PngColourType.RGB, 3), (PngColourType.RGBA, 4)])
def test_paeth_breaks_the_same_tie_on_whole_pixels(colour_type, channels):
    def pixels(*values: int) -> bytes:
        return b"".join(bytes([value]) * channels for value in values)

    rows = bytes([0]) + pixels(10, 8, 8) + bytes([4]) + pixels(1, 0, 0)
    file = build_png(3, 2, 8, colour_type, rows)
    assert bytes(png.read(file).pixels.samples) == pixels(10, 8, 8, 11, 8, 8)


def test_too_little_image_data_is_refused():
    file = build_png(4, 4, 8, PngColourType.GRAY, bytes(3 * 5))
    with pytest.raises(AssetFormatError, match="fewer than"):
        png.read(file)


def test_a_filter_type_past_4_is_refused():
    file = build_png(1, 1, 8, PngColourType.GRAY, bytes([5, 0]))
    with pytest.raises(AssetFormatError, match="filter type 5"):
        png.read(file)


def test_an_unknown_critical_chunk_is_refused_by_name_and_an_unknown_ancillary_one_is_skipped():
    critical = build_png(1, 1, 8, PngColourType.GRAY, bytes([0, 7]), False, [("ZZZZ", bytes([1]))])
    with pytest.raises(UnsupportedImageError, match="ZZZZ"):
        png.read(critical)

    read = png.read(build_png(1, 1, 8, PngColourType.GRAY, bytes([0, 7]), False, [("zzZz", bytes([1]))]))
    assert read.info.skipped_chunks == ["zzZz"]
    assert bytes(read.pixels.samples) == bytes([7])


@pytest.mark.parametrize("colour_type, bit_depth", [(PngColourType.RGB, 4), (PngColourType.PALETTE, 16), (PngColourType.GRAY, 3)])
def test_a_depth_the_colour_type_does_not_allow_is_refused(colour_type, bit_depth):
    file = build_png(1, 1, bit_depth, colour_type, bytes(7))
    with pytest.raises(AssetFormatError, match=f"bit depth {bit_depth}"):
        png.read(file)


def test_a_wrong_signature_is_refused():
    file = bytearray(png.write(noise(2, 2, PixelLayout.GRAY, 8, 1)))
    file[4] = ord("\n")
    with pytest.raises(AssetFormatError):
        png.read(bytes(file))


def test_sixteen_bit_samples_keep_their_low_byte_in_rgba_floats():
    image = PixelImage(1, 1, PixelLayout.GRAY, 16, bytes([0x12, 0x34]))
    floats = png.read(png.write(image)).pixels.to_rgba_image()
    assert floats[0, 0, 0] == float(np.float32(0x1234) / np.float32(65535))
    assert floats[0, 0, 3] == 1.0


@pytest.mark.parametrize(("length", "refused"), [(64 << 20, False), ((64 << 20) + 1, True)])
def test_an_icc_profile_is_inflated_only_to_its_limit(length, refused):
    info = PngInfo(colour_type=PngColourType.GRAY, bit_depth=8, icc_profile=bytes(length))
    file = png.write(PixelImage(1, 1, PixelLayout.GRAY, 8), PngWriteOptions(metadata=info))
    if not refused:
        assert len(png.read(file).info.icc_profile) == length
        return
    with pytest.raises(AssetFormatError, match="iCCP profile inflates past"):
        png.read(file)
