import random
import struct

import pytest
from conftest import fixture_bytes

from resonite_assets.binary import AssetFormatError, Reader, Writer
from resonite_assets.compression import lz4_compress, lz4_decompress, lzma_compress, lzma_decompress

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
def test_signed_varint_writes_minus_one_as_ten_bytes_and_truncates_on_read():
    writer = Writer()
    writer.var_int32(-1)
    assert writer.getvalue() == b"\xff" * 9 + b"\x01"
    assert Reader(writer.getvalue()).var_int32() == -1
    assert Reader(b"\xff\xff\xff\xff\x1f").var_int32() == -1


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


# The engine's coder writes no end marker; this body was written by .NET with the engine's own LZMA.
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
