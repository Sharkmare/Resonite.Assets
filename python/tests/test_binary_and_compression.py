import random
import struct

import pytest
from conftest import fixture_bytes, fixture_path

from resonite_assets import animx, datatrees, meshes
from resonite_assets.binary import AssetFormatError, Reader, Writer
from resonite_assets.compression import AssetEncoding, lz4_compress, lz4_decompress, lzma_compress, lzma_decompress

CHUNK_BYTES = 1 << 20


@pytest.mark.parametrize("value, encoded", [
    (0, b"\x00"),
    (127, b"\x7f"),
    (128, b"\x80\x01"),
    ((1 << 64) - 1, b"\xff" * 9 + b"\x01"),
])
def test_seven_bit_integers_match_the_engine_encoding(value, encoded):
    writer = Writer()
    writer.var_uint(value)
    assert writer.getvalue() == encoded
    assert Reader(encoded).var_uint() == value


# Bone indices go through WriteVarInt32 as (ulong)value, so the unused slot -1 takes ten bytes.
def test_signed_varint_writes_minus_one_as_ten_bytes_and_refuses_what_it_would_cut():
    writer = Writer()
    writer.var_int32(-1)
    assert writer.getvalue() == b"\xff" * 9 + b"\x01"
    assert Reader(writer.getvalue()).var_int32() == -1
    with pytest.raises(AssetFormatError, match="signed 32-bit integer"):
        Reader(b"\xff\xff\xff\xff\x1f").var_int32()


def test_a_count_above_int32_is_refused():
    with pytest.raises(AssetFormatError, match="32-bit index"):
        Reader(b"\x80\x80\x80\x80\x08").var_count()


def test_a_varint_longer_than_64_bits_is_refused():
    with pytest.raises(AssetFormatError):
        Reader(b"\xff" * 10 + b"\x01").var_uint()


def test_strings_are_length_prefixed_utf8_and_invalid_bytes_become_replacement_characters():
    writer = Writer()
    writer.string("Schlüssel 鍵")
    assert writer.getvalue()[0] == len("Schlüssel 鍵".encode("utf-8"))
    assert Reader(writer.getvalue()).string() == "Schlüssel 鍵"
    assert Reader(b"\x02\xc3\x28").string() == "�("


def test_reading_past_the_end_is_refused():
    with pytest.raises(AssetFormatError):
        Reader(b"\x01\x02").int32()


def test_lz4_stores_an_incompressible_chunk_raw():
    noise = random.Random(7).randbytes(4096)
    writer = Writer()
    lz4_compress(noise, writer)
    assert writer.getvalue()[0] == 2
    assert lz4_decompress(Reader(writer.getvalue())) == noise


def test_lz4_splits_into_one_mebibyte_chunks():
    data = bytes(index % 251 for index in range(CHUNK_BYTES + 1000))
    writer = Writer()
    lz4_compress(data, writer)
    packed = Reader(writer.getvalue())
    assert lz4_decompress(Reader(writer.getvalue())) == data
    assert packed.var_uint() == 3
    assert packed.var_uint() == CHUNK_BYTES


LZ4_FIXTURES = sorted(path.name for path in fixture_path("lz4").glob("*.lz4"))
ENGINE_LZ4_FIXTURES = [f"{folder}/{path.name}" for folder in ("meshx", "animx") for path in fixture_path(folder).glob("*.lz4.*")]


def _packed(raw: bytes, **options) -> bytes:
    writer = Writer()
    lz4_compress(raw, writer, **options)
    return writer.getvalue()


@pytest.mark.parametrize("name", LZ4_FIXTURES)
def test_lz4_writes_the_engine_chunks_of_every_fixture(name):
    packed = fixture_bytes(f"lz4/{name}")
    assert _packed(lz4_decompress(Reader(packed))) == packed


@pytest.mark.parametrize("relative_path", ENGINE_LZ4_FIXTURES)
def test_lz4_writes_the_engine_body_of_every_asset_fixture(relative_path):
    asset = meshes if relative_path.startswith("meshx/") else animx
    packed = fixture_bytes(relative_path)
    assert asset.to_bytes(asset.read(packed), AssetEncoding.LZ4) == packed


@pytest.mark.parametrize("name", sorted(path.name for path in fixture_path("datatree").glob("*.lz4bson")))
def test_lz4_writes_the_engine_bytes_of_every_data_tree_fixture(name):
    packed = fixture_bytes(f"datatree/{name}")
    assert datatrees.write_bson(datatrees.read_bson(packed), datatrees.DataTreeCompression.LZ4) == packed


def test_lz4_not_engine_identical_writes_other_bytes_that_decode_the_same():
    raw = lz4_decompress(Reader(fixture_bytes("lz4/text.lz4")))
    fast = _packed(raw, lz4_not_engine_identical=True)
    assert fast != fixture_bytes("lz4/text.lz4")
    assert lz4_decompress(Reader(fast)) == raw


def test_lz4_refuses_multi_pass_chunks():
    with pytest.raises(AssetFormatError):
        lz4_decompress(Reader(bytes([0x07, 0x01, 0x01, 0x00])))


def test_lzma_envelope_round_trips_and_records_both_lengths():
    data = ("Resonite " * 500).encode("utf-8")
    writer = Writer()
    lzma_compress(data, writer)
    packed = writer.getvalue()
    assert packed[:5] == bytes([0x5D, 0x00, 0x00, 0x20, 0x00])
    assert struct.unpack_from("<q", packed, 5)[0] == len(data)
    assert struct.unpack_from("<q", packed, 13)[0] == len(packed) - 21
    assert lzma_decompress(Reader(packed)) == data


# This body was written by .NET with the engine's own LZMA coder, which writes no end marker.
def test_lzma_written_by_the_engine_coder_decodes():
    engine_file = fixture_bytes("animx/curve_interpolations.lzma.animx")
    plain_file = fixture_bytes("animx/curve_interpolations.plain.animx")
    body_start = engine_file.index(b"Curve interpolations") + len("Curve interpolations") + 1
    body = lzma_decompress(Reader(engine_file, body_start))
    assert plain_file.endswith(body)


def test_lzma_refuses_a_stream_shorter_than_its_raw_length():
    writer = Writer()
    lzma_compress(b"abc" * 100, writer)
    damaged = bytearray(writer.getvalue())
    struct.pack_into("<q", damaged, 5, 10_000)
    with pytest.raises(AssetFormatError):
        lzma_decompress(Reader(bytes(damaged)))
