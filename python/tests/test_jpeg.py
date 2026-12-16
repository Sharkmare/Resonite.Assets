import json

import numpy as np
import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets.binary import AssetFormatError
from resonite_assets.textures import jpeg
from resonite_assets.textures.jpeg import JpegColourTransform
from resonite_assets.textures.pixel_image import PixelLayout, UnsupportedImageError

# T.83's 1 step of IDCT error grows to 3 through the colour equations (1 + 1.772 for blue).
GRAY_TOLERANCE = 1
COLOUR_TOLERANCE = 3

CASES = json.loads(fixture_path("jpeg/cases.json").read_text())["cases"]


def fixture(name: str) -> bytes:
    return fixture_bytes(f"jpeg/{name}")


@pytest.mark.parametrize("case", CASES, ids=[case["file"] for case in CASES])
def test_each_fixture_decodes_within_the_idct_tolerance_of_libjpeg_turbo(case):
    decoded = jpeg.read(fixture(case["file"]))
    expected = np.frombuffer(fixture(case["expected"]), dtype=np.uint8).astype(np.int64)
    components = case["components"]
    assert decoded.pixels.width == case["width"]
    assert decoded.pixels.height == case["height"]
    assert decoded.pixels.layout == (PixelLayout.GRAY if components == 1 else PixelLayout.RGB)
    assert len(decoded.pixels.samples) == len(expected)

    tolerance = GRAY_TOLERANCE if components == 1 else COLOUR_TOLERANCE
    gaps = np.abs(expected - np.frombuffer(bytes(decoded.pixels.samples), dtype=np.uint8).astype(np.int64))
    largest, differing = int(gaps.max()), int((gaps != 0).sum())
    assert largest <= tolerance, f"{case['file']}: largest difference {largest}, {differing} of {len(expected)} samples differ"
    # The tolerance covers rounding, not a shifted image: most samples agree exactly.
    assert differing * 4 < len(expected), f"{case['file']}: {differing} of {len(expected)} samples differ"

    assert decoded.info.progressive == case["progressive"]
    assert (decoded.info.restart_interval > 0) == case["restarts"]
    assert decoded.info.orientation == case["orientation"]
    transform = JpegColourTransform.NONE if components == 1 else JpegColourTransform.RGB if case["rgb"] else JpegColourTransform.YCBCR
    assert decoded.info.colour_transform == transform


def test_sampling_is_reported_per_component():
    assert jpeg.read(fixture("colour_420.jpg")).info.sampling == "2x2,1x1,1x1"
    assert jpeg.read(fixture("colour_422.jpg")).info.sampling == "2x1,1x1,1x1"
    assert jpeg.read(fixture("colour_444.jpg")).info.sampling == "1x1,1x1,1x1"


def index_of_marker(file: bytes, code: int) -> int:
    for index in range(2, len(file) - 1):
        if file[index] == 0xFF and file[index + 1] == code:
            return index
    raise AssertionError(f"No marker {code:02X}.")


def with_frame_marker(name: str, frame_code: int) -> bytes:
    file = bytearray(fixture(name))
    file[index_of_marker(bytes(file), 0xC0) + 1] = frame_code
    return bytes(file)


@pytest.mark.parametrize("frame_code, name", [(0xC9, "arithmetic coding"), (0xCA, "arithmetic coding"), (0xC3, "lossless JPEG"), (0xC5, "hierarchical JPEG")])
def test_a_coding_this_reader_does_not_decode_is_refused_by_name(frame_code, name):
    with pytest.raises(UnsupportedImageError, match=name):
        jpeg.read(with_frame_marker("colour_420.jpg", frame_code))


def test_twelve_bit_samples_are_refused_by_name():
    file = bytearray(fixture("gray_baseline.jpg"))
    file[index_of_marker(bytes(file), 0xC0) + 4] = 12
    with pytest.raises(UnsupportedImageError, match="12-bit"):
        jpeg.read(bytes(file))


def test_the_list_of_what_is_refused_names_each_refusal():
    for name in ("arithmetic coding", "12-bit", "lossless JPEG", "hierarchical JPEG", "CMYK"):
        assert any(name in entry for entry in jpeg.UNSUPPORTED), name


def test_a_file_cut_inside_its_scan_is_refused():
    file = fixture("colour_420.jpg")
    scan = index_of_marker(file, 0xDA)
    with pytest.raises(AssetFormatError):
        jpeg.read(file[:scan + (len(file) - scan) // 2])


def test_a_restart_marker_out_of_sequence_is_refused():
    file = bytearray(fixture("colour_420_restarts.jpg"))
    file[index_of_marker(bytes(file), 0xD0) + 1] = 0xD3
    with pytest.raises(AssetFormatError, match="restart marker D0"):
        jpeg.read(bytes(file))


def test_a_missing_huffman_table_is_refused():
    file = bytearray(fixture("gray_baseline.jpg"))
    file[index_of_marker(bytes(file), 0xC4) + 1] = 0xFE
    with pytest.raises(AssetFormatError):
        jpeg.read(bytes(file))


def test_a_file_without_the_jpeg_signature_is_refused():
    with pytest.raises(AssetFormatError):
        jpeg.read(b"\x00" * 64)


def test_a_truncated_progressive_file_is_refused():
    file = fixture("colour_420_progressive.jpg")
    with pytest.raises(AssetFormatError):
        jpeg.read(file[:len(file) * 2 // 3])


def test_ycbcr_converts_by_the_jfif_equations():
    """Values within 0.01 of a half are skipped: the 16-bit fixed point may round them either way."""
    blue, red = np.meshgrid(np.arange(256), np.arange(256), indexing="ij")
    blue, red = blue.reshape(-1), red.reshape(-1)
    checked_samples = 0
    for luma in range(256):
        converted = jpeg.ycbcr_to_rgb_arrays(np.full_like(blue, luma), blue, red)
        exact = [luma + 1.402 * (red - 128), luma - 0.344136 * (blue - 128) - 0.714136 * (red - 128), luma + 1.772 * (blue - 128)]
        for channel in range(3):
            fraction = exact[channel] - np.floor(exact[channel])
            away_from_tie = np.abs(fraction - 0.5) >= 0.01
            expected = np.clip(np.floor(exact[channel] + 0.5), 0, 255).astype(np.int64)
            wrong = away_from_tie & (expected != converted[channel])
            assert not wrong.any(), f"Y {luma} Cb {blue[wrong][0]} Cr {red[wrong][0]} channel {channel}"
            checked_samples += int(away_from_tie.sum())
    assert checked_samples > 49_000_000, f"only {checked_samples} samples were away from a tie"


def test_the_scalar_conversion_agrees_with_the_array_conversion():
    assert jpeg.ycbcr_to_rgb(76, 85, 255) == tuple(int(channel[0]) for channel in jpeg.ycbcr_to_rgb_arrays(np.array([76]), np.array([85]), np.array([255])))
    assert jpeg.ycbcr_to_rgb(128, 128, 128) == (128, 128, 128)
    assert jpeg.ycbcr_to_rgb(0, 0, 255) == (178, 0, 0)


def scalar_block(coefficients: np.ndarray, quant: np.ndarray) -> np.ndarray:
    """One block through the butterflies one float32 at a time, so no broadcasting hides an axis."""
    f32 = np.float32
    scaled = jpeg.scaled_quant(quant)
    dequantised = [[f32(coefficients[row, column]) * f32(scaled[row, column]) for column in range(8)] for row in range(8)]
    workspace = [[f32(0)] * 8 for _ in range(8)]
    for column in range(8):
        outputs = jpeg.butterfly(*(dequantised[row][column] for row in range(8)))
        for row in range(8):
            workspace[row][column] = outputs[row]
    block = np.zeros((8, 8), dtype=np.uint8)
    for row in range(8):
        outputs = jpeg.butterfly(*workspace[row])
        for column in range(8):
            block[row, column] = int(min(max(outputs[column] + jpeg.SAMPLE_BIAS, f32(0)), f32(255)))
    return block


def test_the_batched_inverse_dct_gives_the_one_block_at_a_time_bytes():
    """Coefficients that clamp at both ends, in batches of different sizes."""
    generator = np.random.RandomState(8)
    blocks, quants = [], []
    for block in range(600):
        non_zero = 1 + block % 64
        magnitude = 2047 if block % 3 == 0 else 64
        values = generator.randint(-magnitude, magnitude + 1, 64)
        keep = (np.arange(64) < non_zero) | (generator.randint(0, 4, 64) == 0)
        blocks.append((values * keep).reshape(8, 8))
        quants.append(generator.randint(1, 8 if block % 2 == 0 else 100, 64).astype(np.uint16))
    for index in range(len(blocks)):
        batched = jpeg.inverse_dct_blocks(blocks[index][None], jpeg.scaled_quant(quants[index]))[0]
        assert np.array_equal(batched, scalar_block(blocks[index], quants[index])), f"block {index} differs"
        assert jpeg.transform_block(list(blocks[index].reshape(-1)), list(quants[index])) == batched.tobytes()


def test_one_batch_equals_the_blocks_done_alone():
    generator = np.random.RandomState(9)
    blocks = generator.randint(-300, 301, (500, 8, 8))
    scaled = jpeg.scaled_quant(generator.randint(1, 30, 64).astype(np.uint16))
    together = jpeg.inverse_dct_blocks(blocks, scaled)
    for index in range(len(blocks)):
        assert np.array_equal(together[index], jpeg.inverse_dct_blocks(blocks[index:index + 1], scaled)[0])


@pytest.mark.parametrize("low, high, sign", [(-128, 127, 1), (-5, 5, 2), (-128, 127, -3)])
def test_the_inverse_dct_meets_ieee_1180_accuracy(low, high, sign):
    """IEEE 1180-1990, the accuracy test T.83 points to."""
    block_count = 10000
    generator = np.random.RandomState(1180 + low * sign)
    positions = np.arange(8)
    basis = np.array([[(np.sqrt(0.125) if frequency == 0 else 0.5) * np.cos((2 * position + 1) * frequency * np.pi / 16) for position in positions] for frequency in range(8)])
    samples = sign * generator.randint(low, high + 1, (block_count, 8, 8)).astype(np.float64)
    coefficients = np.clip(np.round(np.einsum("nyx,vy,ux->nvu", samples, basis, basis)), -2048, 2047)
    ours = jpeg.inverse_dct_blocks(coefficients.astype(np.int32), jpeg.scaled_quant(np.ones(64, dtype=np.uint16))).astype(np.int64)
    reference = np.clip(np.round(np.einsum("nvu,vy,ux->nyx", coefficients, basis, basis) + 128), 0, 255).astype(np.int64)
    error = ours - reference
    squared_error = (error * error).sum(axis=0).reshape(64)
    signed_error = error.sum(axis=0).reshape(64)
    assert np.abs(error).max() <= 1, f"peak error {np.abs(error).max()}"
    assert squared_error.max() / block_count <= 0.06, f"worst position mean square error {squared_error.max() / block_count}"
    assert squared_error.sum() / block_count / 64 <= 0.02
    assert np.abs(signed_error).max() / block_count <= 0.015
    assert abs(signed_error.sum()) / block_count / 64 <= 0.0015
