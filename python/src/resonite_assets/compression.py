from __future__ import annotations

import enum
import lzma

import lz4.block

from . import lz4_high_compression
from .binary import AssetFormatError, Reader, Writer

LZ4_CHUNK_BYTES = 1 << 20
LZ4_HIGH_COMPRESSION_LEVEL = 9

_CHUNK_COMPRESSED = 1
_CHUNK_HIGH_COMPRESSION = 2
_CHUNK_KNOWN_FLAGS = _CHUNK_COMPRESSED | _CHUNK_HIGH_COMPRESSION

# Elements.Core LZMAHelper's coder settings: 2 MiB dictionary, lc 3, lp 0, pb 2, bt4, 32 fast bytes.
_LZMA_FILTERS = [{
    "id": lzma.FILTER_LZMA1, "dict_size": 1 << 21, "lc": 3, "lp": 0, "pb": 2,
    "mode": lzma.MODE_NORMAL, "nice_len": 32, "mf": lzma.MF_BT4,
}]
_LZMA_PROPERTY_BYTES = 5
_LZMA_ALONE_HEADER_BYTES = _LZMA_PROPERTY_BYTES + 8
_UNKNOWN_SIZE = b"\xff" * 8


class AssetEncoding(enum.IntEnum):
    PLAIN = 0
    LZ4 = 1
    LZMA = 2


# Flags above bit 1 ask for multiple passes, which LZ4Stream does not read.
def lz4_decompress(reader: Reader) -> bytes:
    output = bytearray()
    while reader.remaining:
        flags = reader.var_uint()
        if flags & ~_CHUNK_KNOWN_FLAGS:
            raise AssetFormatError(f"LZ4 chunk flags {flags} ask for multiple passes, which LZ4Stream does not read.")
        raw_length = reader.var_count()
        compressed = bool(flags & _CHUNK_COMPRESSED)
        stored_length = reader.var_count() if compressed else raw_length
        if stored_length > reader.remaining:
            raise AssetFormatError("LZ4 chunk is cut short.")
        stored = reader.take(stored_length)
        if not compressed:
            output += stored
            continue
        try:
            raw = lz4.block.decompress(stored, uncompressed_size=raw_length)
        except lz4.block.LZ4BlockError as error:
            raise AssetFormatError(f"LZ4 chunk does not decode: {error}") from error
        if len(raw) != raw_length:
            raise AssetFormatError(f"LZ4 chunk decodes to {len(raw)} bytes, its header says {raw_length}.")
        output += raw
    return bytes(output)


# LZ4Stream gives the encoder an output as long as the chunk and stores the chunk raw when it does not fit.
def lz4_compress(raw: bytes, writer: Writer, *, lz4_not_engine_identical: bool = False) -> None:
    """Writes the engine's bytes; lz4_not_engine_identical trades them for liblz4, about 50 times faster."""
    view = memoryview(raw)
    for start in range(0, len(raw), LZ4_CHUNK_BYTES):
        chunk = bytes(view[start:start + LZ4_CHUNK_BYTES])
        if lz4_not_engine_identical:
            packed = lz4.block.compress(chunk, mode="high_compression", compression=LZ4_HIGH_COMPRESSION_LEVEL, store_size=False)
        else:
            packed = lz4_high_compression.encode(chunk, len(chunk))
        if packed and len(packed) < len(chunk):
            writer.var_uint(_CHUNK_HIGH_COMPRESSION | _CHUNK_COMPRESSED)
            writer.var_uint(len(chunk))
            writer.var_uint(len(packed))
            writer.raw(packed)
        else:
            writer.var_uint(_CHUNK_HIGH_COMPRESSION)
            writer.var_uint(len(chunk))
            writer.raw(chunk)


# The engine writes no end marker, and liblzma refuses a stream without one when the size is known, so it is decoded as an "alone" stream of unknown size cut at the raw length.
def lzma_decompress(reader: Reader) -> bytes:
    properties = reader.take(_LZMA_PROPERTY_BYTES)
    raw_length = reader.int64()
    stored_length = reader.int64()
    if raw_length < 0 or stored_length < 0:
        raise AssetFormatError(f"LZMA raw length {raw_length} is out of range.")
    stored = reader.take(min(stored_length, reader.remaining))
    decoder = lzma.LZMADecompressor(format=lzma.FORMAT_ALONE)
    try:
        raw = decoder.decompress(properties + _UNKNOWN_SIZE + stored, max_length=raw_length)
    except lzma.LZMAError as error:
        raise AssetFormatError(f"LZMA stream does not decode: {error}") from error
    if len(raw) != raw_length:
        raise AssetFormatError(f"LZMA stream decodes to {len(raw)} bytes, its header says {raw_length}.")
    return raw


# liblzma's alone encoder always ends with an end marker. The engine's decoder stops at the raw length and leaves the marker unread, so the stream stays readable; its bytes differ from the engine's own.
def lzma_compress(raw: bytes, writer: Writer) -> None:
    alone = lzma.compress(raw, format=lzma.FORMAT_ALONE, filters=_LZMA_FILTERS)
    stream = alone[_LZMA_ALONE_HEADER_BYTES:]
    writer.raw(alone[:_LZMA_PROPERTY_BYTES])
    writer.int64(len(raw))
    writer.int64(len(stream))
    writer.raw(stream)


def write_payload(writer: Writer, body: bytes, encoding: AssetEncoding, *, lz4_not_engine_identical: bool = False) -> None:
    if encoding == AssetEncoding.PLAIN:
        writer.raw(body)
    elif encoding == AssetEncoding.LZ4:
        lz4_compress(body, writer, lz4_not_engine_identical=lz4_not_engine_identical)
    elif encoding == AssetEncoding.LZMA:
        lzma_compress(body, writer)
    else:
        raise ValueError(f"Unknown body encoding {encoding}.")


def read_payload(reader: Reader, encoding: int) -> bytes:
    if encoding == AssetEncoding.PLAIN:
        return reader.rest()
    if encoding == AssetEncoding.LZ4:
        return lz4_decompress(reader)
    if encoding == AssetEncoding.LZMA:
        return lzma_decompress(reader)
    raise AssetFormatError(f"Unknown body encoding {encoding}.")
