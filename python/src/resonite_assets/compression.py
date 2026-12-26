from __future__ import annotations

import enum
import lzma

import lz4.block

from . import lz4_high_compression
from .binary import AssetFormatError, Reader, Writer

LZ4_CHUNK_BYTES = 1 << 20
LZ4_HIGH_COMPRESSION_LEVEL = 9

# One LZ4 sequence byte adds at most 255 bytes of output.
_LZ4_MAX_EXPANSION = 255
_LZ4_EXPANSION_SLACK = 64
# System.Array.MaxLength: the largest buffer the engine can decode into.
_LZMA_MAX_RAW_LENGTH = 0x7FFF_FFC7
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
    chunk_index = -1
    while reader.remaining:
        chunk_index += 1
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
        if raw_length > _LZ4_MAX_EXPANSION * stored_length + _LZ4_EXPANSION_SLACK:
            raise AssetFormatError(f"LZ4 chunk {chunk_index} of {stored_length} stored bytes cannot decode to {raw_length} bytes.")
        try:
            raw = lz4.block.decompress(stored, uncompressed_size=raw_length)
        except lz4.block.LZ4BlockError as error:
            raise AssetFormatError(f"LZ4 chunk does not decode: {error}") from error
        if len(raw) != raw_length:
            raise AssetFormatError(f"LZ4 chunk decodes to {len(raw)} bytes, its header says {raw_length}.")
        output += raw
    return bytes(output)


# LZ4Stream stores a chunk raw when its encoding does not fit in the chunk's own length.
def lz4_compress(raw: bytes, writer: Writer, *, lz4_not_engine_identical: bool = False) -> None:
    """lz4_not_engine_identical trades the engine's bytes for liblz4, about 50 times faster."""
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


# liblzma refuses a stream with no end marker at a known size, so it is decoded as unknown size.
def lzma_decompress(reader: Reader) -> bytes:
    properties = reader.take(_LZMA_PROPERTY_BYTES)
    raw_length = reader.int64()
    stored_length = reader.int64()
    if not 0 <= raw_length <= _LZMA_MAX_RAW_LENGTH:
        raise AssetFormatError(f"LZMA raw length {raw_length} is out of range.")
    if not 0 <= stored_length <= reader.remaining:
        raise AssetFormatError(f"LZMA stored length {stored_length} does not fit the {reader.remaining} bytes that follow.")
    stored = reader.take(stored_length)
    decoder = lzma.LZMADecompressor(format=lzma.FORMAT_ALONE)
    try:
        raw = decoder.decompress(properties + _UNKNOWN_SIZE + stored, max_length=raw_length)
    except lzma.LZMAError as error:
        raise AssetFormatError(f"LZMA stream does not decode: {error}") from error
    if len(raw) != raw_length:
        raise AssetFormatError(f"LZMA stream decodes to {len(raw)} bytes, its header says {raw_length}.")
    return raw


# The engine stops at the raw length, before liblzma's end marker (docs/formats/compression.md).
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
    # MeshX.Encoding is an int enum, so only the low 32 bits of the stored varint count.
    encoding &= 0xFFFF_FFFF
    if encoding == AssetEncoding.PLAIN:
        return reader.rest()
    if encoding == AssetEncoding.LZ4:
        return lz4_decompress(reader)
    if encoding == AssetEncoding.LZMA:
        return lzma_decompress(reader)
    raise AssetFormatError(f"Unknown body encoding {encoding}.")
