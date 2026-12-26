from __future__ import annotations

import base64
import datetime as dt
import enum
import json
import math
import mmap
import os
import re
import struct
import sys
from dataclasses import dataclass
from pathlib import Path

import brotli

from . import base64_text, jsontext
from .binary import AssetFormatError, Reader, Writer, write_whole
from .compression import lz4_compress, lz4_decompress, lzma_compress, lzma_decompress

FRDT_MAGIC = b"FrDT"
FRDT_VERSION = 0
BROTLI_QUALITY = 9
INT64_MIN, INT64_MAX = -(1 << 63), (1 << 63) - 1
# DataTreeJson.MaxDepth, above the 256 levels the contract asks for.
JSON_MAX_DEPTH = 1024
# The engine reads BSON with no depth limit, so this goes as deep as the stack allows.
BSON_MAX_DEPTH = 2 * JSON_MAX_DEPTH


class Int32(int):
    __slots__ = ()

    def __new__(cls, value: int):
        if not -(1 << 31) <= value < (1 << 31):
            raise ValueError(f"{value} does not fit a 32-bit integer.")
        return super().__new__(cls, value)

    def __repr__(self) -> str:
        return f"Int32({int(self)})"


_TICKS_PER_SECOND = 10_000_000
_TICKS_PER_MILLISECOND = 10_000
_UNIX_EPOCH_TICKS = 621_355_968_000_000_000
_MAX_TICKS = 3_155_378_975_999_999_999


# System.DateTime ticks, since Python's datetime would lose the seventh fraction digit.
@dataclass(frozen=True, order=True)
class Timestamp:
    ticks: int

    def __post_init__(self) -> None:
        if not 0 <= self.ticks <= _MAX_TICKS:
            raise ValueError(f"{self.ticks} ticks is outside the range of a DateTime.")

    @classmethod
    def from_unix_milliseconds(cls, milliseconds: int) -> Timestamp:
        return cls(_UNIX_EPOCH_TICKS + milliseconds * _TICKS_PER_MILLISECOND)

    # Newtonsoft's BSON writer turns ticks into a double before dividing, then truncates toward zero.
    @property
    def unix_milliseconds(self) -> int:
        since = self.ticks - _UNIX_EPOCH_TICKS
        rounded = int(float(since) / _TICKS_PER_MILLISECOND)
        # The double rounds the last tick of year 9999 up into a date nothing reads.
        latest = (_MAX_TICKS - _UNIX_EPOCH_TICKS) // _TICKS_PER_MILLISECOND
        return rounded if rounded <= latest else since // _TICKS_PER_MILLISECOND

    # DateTime.ToString("O") for a UTC time.
    def isoformat(self) -> str:
        seconds, fraction = divmod(self.ticks, _TICKS_PER_SECOND)
        moment = dt.datetime(1, 1, 1) + dt.timedelta(seconds=seconds)
        return f"{moment:%Y-%m-%dT%H:%M:%S}.{fraction:07d}Z"

    # A time with no zone is UTC.
    @classmethod
    def parse(cls, text: str) -> Timestamp:
        refusal = f"'{text}' is not an ISO 8601 date and time."
        match = _ISO_TIME.fullmatch(text)
        if not match:
            raise AssetFormatError(refusal)
        year, month, day, hour, minute, second, fraction, sign, offset_hours, offset_minutes = match.groups()
        try:
            moment = dt.datetime(int(year), int(month), int(day), int(hour or 0), int(minute or 0), int(second or 0))
        except ValueError as error:
            raise AssetFormatError(refusal) from error
        offset_hours, offset_minutes = int(offset_hours or 0), int(offset_minutes or 0)
        if offset_hours > 14 or offset_minutes > 59:
            raise AssetFormatError(refusal)
        offset = (offset_hours * 3600 + offset_minutes * 60) * _TICKS_PER_SECOND * (-1 if sign == "-" else 1)
        local = (moment - dt.datetime(1, 1, 1)) // dt.timedelta(microseconds=1) * 10 + int((fraction or "").ljust(7, "0"))
        if not 0 <= local - offset <= _MAX_TICKS:
            raise AssetFormatError(f"'{text}' is outside the range of DateTime.")
        return cls(local - offset)


# A date, an optional time with optional seconds and fraction, and after a time an optional zone.
_ISO_TIME = re.compile(r"([0-9]{4})-([0-9]{2})-([0-9]{2})(?:T([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,7}))?)?(?:Z|([+-])([0-9]{2}):([0-9]{2}))?)?")


class DataTreeCompression(enum.IntEnum):
    NONE = 0
    LZ4 = 1
    LZMA = 2
    BROTLI = 3


# Files with no FrDT header are told apart by extension.
HEADERLESS_COMPRESSION = {".lz4bson": DataTreeCompression.LZ4, ".7zbson": DataTreeCompression.LZMA, ".brson": DataTreeCompression.BROTLI}


def headerless_compression_for(path: str | Path) -> DataTreeCompression | None:
    return HEADERLESS_COMPRESSION.get(Path(path).suffix.lower())


class _Kind(enum.IntEnum):
    DOUBLE = 0x01
    STRING = 0x02
    DOCUMENT = 0x03
    ARRAY = 0x04
    BINARY = 0x05
    BOOLEAN = 0x08
    DATE_TIME = 0x09
    NULL = 0x0A
    INT32 = 0x10
    INT64 = 0x12


_I32 = struct.Struct("<i")
_I64 = struct.Struct("<q")
_F64 = struct.Struct("<d")


# Keyed per type so 1, 1.0 and True stay apart, doubles by their bytes.
class _SharedLeaves:
    __slots__ = ("int32", "int64", "doubles")

    def __init__(self) -> None:
        self.int32: dict = {}
        self.int64: dict = {}
        self.doubles: dict = {}


_SHARE_LIMIT = 1 << 20


def _shared(cache: dict, key, make):
    value = cache.get(key)
    if value is None:
        value = make(key)
        if len(cache) < _SHARE_LIMIT:
            cache[key] = value
    return value


def bson_read(data: bytes) -> dict:
    try:
        with jsontext.recursion_allowance(BSON_MAX_DEPTH):
            root, position = _read_document(data, 0, False, _SharedLeaves())
    except (IndexError, struct.error) as error:
        raise AssetFormatError("Unable to read beyond the end of the BSON document.") from error
    if position != len(data):
        raise AssetFormatError(f"{len(data) - position} bytes follow the BSON document.")
    return root


def _strict_utf8(raw: bytes) -> str:
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise AssetFormatError(f"BSON text is not valid UTF-8: {error}") from error


def _read_document(data: bytes, start: int, as_list: bool, leaves: _SharedLeaves):
    if start + 4 > len(data):
        raise AssetFormatError(f"BSON document at {start} is cut short.")
    length = _I32.unpack_from(data, start)[0]
    end = start + length
    if length < 5 or end > len(data):
        raise AssetFormatError(f"BSON document at {start} claims {length} bytes.")
    container: dict | list = [] if as_list else {}
    position = start + 4
    while True:
        kind = data[position]
        position += 1
        if kind == 0:
            break
        terminator = data.find(b"\0", position)
        if terminator < 0:
            raise AssetFormatError("BSON key is not null terminated.")
        key = _strict_utf8(data[position:terminator])
        value, position = _read_element(data, terminator + 1, kind, leaves)
        if as_list:
            container.append(value)
        elif key in container:
            raise AssetFormatError(f"BSON document repeats the key '{key}'.")
        else:
            container[key] = value
    if position != end:
        raise AssetFormatError(f"BSON document at {start} ends at {position}, its length says {end}.")
    return container, position


def _read_element(data: bytes, position: int, kind: int, leaves: _SharedLeaves):
    if kind == _Kind.INT32:
        value = _I32.unpack_from(data, position)[0]
        shared = leaves.int32.get(value)
        return (shared if shared is not None else _shared(leaves.int32, value, Int32)), position + 4
    if kind == _Kind.DOUBLE:
        raw = bytes(data[position:position + 8])
        shared = leaves.doubles.get(raw)
        return (shared if shared is not None else _shared(leaves.doubles, raw, _double_from_bytes)), position + 8
    if kind == _Kind.STRING:
        byte_length = _I32.unpack_from(data, position)[0]
        position += 4
        if byte_length < 1 or position + byte_length > len(data):
            raise AssetFormatError(f"BSON string at byte {position - 4} claims {byte_length} bytes.")
        if data[position + byte_length - 1] != 0:
            raise AssetFormatError("BSON string is not null terminated.")
        return _strict_utf8(data[position:position + byte_length - 1]), position + byte_length
    if kind == _Kind.DOCUMENT:
        return _read_document(data, position, False, leaves)
    if kind == _Kind.ARRAY:
        return _read_document(data, position, True, leaves)
    if kind == _Kind.BINARY:
        binary_length = _I32.unpack_from(data, position)[0]
        position += 5
        if binary_length < 0 or position + binary_length > len(data):
            raise AssetFormatError(f"BSON binary at byte {position - 5} claims {binary_length} bytes.")
        return bytes(data[position:position + binary_length]), position + binary_length
    if kind == _Kind.BOOLEAN:
        return data[position] != 0, position + 1
    if kind == _Kind.DATE_TIME:
        milliseconds = _I64.unpack_from(data, position)[0]
        try:
            return Timestamp.from_unix_milliseconds(milliseconds), position + 8
        except ValueError as error:
            raise AssetFormatError(f"BSON date {milliseconds} ms at byte {position} is outside the range of DateTime.") from error
    if kind == _Kind.NULL:
        return None, position
    if kind == _Kind.INT64:
        return _shared(leaves.int64, _I64.unpack_from(data, position)[0], int), position + 8
    raise AssetFormatError(f"BSON element type 0x{kind:02X} does not occur in a data tree.")


def _double_from_bytes(raw: bytes) -> float:
    return _F64.unpack(raw)[0]


def bson_write(root: dict | list) -> bytes:
    if not isinstance(root, (dict, list)):
        raise TypeError("A BSON document root must be a dictionary or a list.")
    output = bytearray()
    with jsontext.recursion_allowance(BSON_MAX_DEPTH):
        _write_document(output, root)
    return bytes(output)


def _write_document(output: bytearray, node: dict | list) -> None:
    start = len(output)
    output += b"\0\0\0\0"
    items = node.items() if isinstance(node, dict) else ((str(index), child) for index, child in enumerate(node))
    for key, child in items:
        _write_element(output, key, child)
    output.append(0)
    _I32.pack_into(output, start, len(output) - start)


def _write_header(output: bytearray, kind: _Kind, key: str) -> None:
    if "\0" in key:
        raise ValueError(f"BSON keys cannot contain a null character: '{key}'.")
    output.append(kind)
    output += key.encode("utf-8")
    output.append(0)


def _write_element(output: bytearray, key: str, value) -> None:
    if isinstance(value, dict):
        _write_header(output, _Kind.DOCUMENT, key)
        _write_document(output, value)
    elif isinstance(value, list):
        _write_header(output, _Kind.ARRAY, key)
        _write_document(output, value)
    elif value is None:
        _write_header(output, _Kind.NULL, key)
    elif isinstance(value, bool):
        _write_header(output, _Kind.BOOLEAN, key)
        output.append(1 if value else 0)
    elif isinstance(value, Int32):
        _write_header(output, _Kind.INT32, key)
        output += _I32.pack(value)
    elif isinstance(value, int):
        if not INT64_MIN <= value <= INT64_MAX:
            raise ValueError(f"{value} does not fit a 64-bit integer.")
        _write_header(output, _Kind.INT64, key)
        output += _I64.pack(value)
    elif isinstance(value, float):
        _write_header(output, _Kind.DOUBLE, key)
        output += _F64.pack(value)
    elif isinstance(value, str):
        _write_header(output, _Kind.STRING, key)
        encoded = value.encode("utf-8")
        output += _I32.pack(len(encoded) + 1)
        output += encoded
        output.append(0)
    elif isinstance(value, Timestamp):
        _write_header(output, _Kind.DATE_TIME, key)
        output += _I64.pack(value.unix_milliseconds)
    elif isinstance(value, (bytes, bytearray)):
        _write_header(output, _Kind.BINARY, key)
        output += _I32.pack(len(value))
        output.append(0)
        output += value
    else:
        raise TypeError(f"{type(value).__name__} is not a data tree value type.")


def read_bson(data: bytes, headerless_compression: DataTreeCompression | None = None) -> bytes:
    reader = Reader(data)
    if data[:len(FRDT_MAGIC)] == FRDT_MAGIC:
        reader.position = len(FRDT_MAGIC)
        version = reader.int32()
        if version > FRDT_VERSION:
            raise AssetFormatError(f"FrDT version {version} is newer than the supported {FRDT_VERSION}.")
        if version < FRDT_VERSION:
            raise AssetFormatError(f"FrDT version {version} at byte {len(FRDT_MAGIC)} is not the supported {FRDT_VERSION}.")
        compression = reader.var_uint()
    elif headerless_compression is not None:
        compression = headerless_compression
    else:
        raise AssetFormatError("No FrDT header, and no compression was given for a headerless file.")
    if compression == DataTreeCompression.LZ4:
        return lz4_decompress(reader)
    if compression == DataTreeCompression.LZMA:
        return lzma_decompress(reader)
    if compression == DataTreeCompression.BROTLI:
        return _decompress_brotli(reader.rest())
    raise AssetFormatError(f"The engine reads no data tree stored as {_compression_name(compression)}.")


def _compression_name(compression: int) -> str:
    return DataTreeCompression(compression).name if compression in DataTreeCompression._value2member_map_ else str(compression)


def _decompress_brotli(stored: bytes) -> bytes:
    try:
        raw = brotli.decompress(stored)
    except brotli.error as error:
        raise AssetFormatError(f"Brotli stream does not decode: {error}") from error
    if len(raw) < 4:
        raise AssetFormatError("Unable to read beyond the end of the stream.")
    length = _I32.unpack_from(raw, 0)[0]
    if length < 4:
        raise AssetFormatError(f"BSON document length {length} is shorter than its own prefix.")
    if length > len(raw):
        raise AssetFormatError(f"BSON document length {length} runs past the {len(raw)} bytes the Brotli stream holds.")
    if length < len(raw):
        raise AssetFormatError(f"{len(raw) - length} bytes follow the BSON document.")
    return raw


def write_bson(bson: bytes, compression: DataTreeCompression, *, lz4_not_engine_identical: bool = False) -> bytes:
    writer = Writer()
    writer.raw(FRDT_MAGIC)
    writer.int32(FRDT_VERSION)
    writer.var_uint(compression)
    if compression == DataTreeCompression.LZ4:
        lz4_compress(bson, writer, lz4_not_engine_identical=lz4_not_engine_identical)
    elif compression == DataTreeCompression.LZMA:
        lzma_compress(bson, writer)
    elif compression == DataTreeCompression.BROTLI:
        writer.raw(brotli.compress(bson, quality=BROTLI_QUALITY))
    else:
        raise AssetFormatError(f"The engine reads no data tree stored as {_compression_name(compression)}.")
    return writer.getvalue()


def _require_dictionary(node) -> dict:
    if not isinstance(node, dict):
        raise AssetFormatError("The root of a data tree is a dictionary.")
    return node


def read(data: bytes, headerless_compression: DataTreeCompression | None = None) -> dict:
    return _require_dictionary(bson_read(read_bson(data, headerless_compression)))


def read_file(path: str | Path) -> dict:
    return read(Path(path).read_bytes(), headerless_compression_for(path))


def to_bytes(root: dict, compression: DataTreeCompression = DataTreeCompression.BROTLI, *, lz4_not_engine_identical: bool = False) -> bytes:
    return write_bson(bson_write(root), compression, lz4_not_engine_identical=lz4_not_engine_identical)


def write_file(path: str | Path, root: dict, compression: DataTreeCompression = DataTreeCompression.BROTLI, *, lz4_not_engine_identical: bool = False) -> None:
    Path(path).write_bytes(to_bytes(root, compression, lz4_not_engine_identical=lz4_not_engine_identical))


# Tags for values JSON cannot tell apart, so the JSON form converts back to identical BSON.
_INT32_TAG, _DATE_TAG, _BINARY_TAG, _DOUBLE_TAG = "$int32", "$date", "$binary", "$double"
# .NET's double.NaN, which the engine writes, has the sign bit set.
_NAN = -math.nan
# double.Parse, invariant culture: named values in any case, commas before the point.
_NAMED_DOUBLES = {"nan": _NAN, "+nan": _NAN, "-nan": _NAN, "infinity": math.inf, "+infinity": math.inf, "-infinity": -math.inf}
_DOUBLE_TEXT = re.compile(r"[\t-\r ]*([+-]?(?:[0-9][0-9,]*(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)[\t-\r ]*")


def json_dumps(node, indented: bool = True) -> str:
    parts: list[str] = []
    json_write(node, parts.append, indented)
    return "".join(parts)


def _require_canonical_nans(node, path: str, depth: int = 0) -> None:
    if isinstance(node, dict) and depth <= JSON_MAX_DEPTH:
        for key, child in node.items():
            _require_canonical_nans(child, f"{path}.{key}", depth + 1)
    elif isinstance(node, list) and depth <= JSON_MAX_DEPTH:
        for index, child in enumerate(node):
            _require_canonical_nans(child, f"{path}[{index}]", depth + 1)
    elif isinstance(node, float) and node != node and _F64.pack(node) != _F64.pack(_NAN):
        bits = int.from_bytes(_F64.pack(node), "little")
        raise AssetFormatError(f"{path}: typed JSON holds no NaN but the engine's FFF8000000000000, and this one has the bits {bits:016X}.")


def json_write(node, append, indented: bool = True) -> None:
    with jsontext.recursion_allowance(JSON_MAX_DEPTH):
        _require_canonical_nans(node, "$")
        jsontext.dump(node, append, indented, convert=_to_json)


def json_write_file(path: str | Path, node) -> None:
    def write(staged: Path) -> None:
        with open(staged, "w", encoding="utf-8", newline="") as output:
            json_write(node, output.write)

    write_whole(path, write)


def _require_json_depth(depth: int) -> None:
    if depth > JSON_MAX_DEPTH:
        raise AssetFormatError(f"Typed JSON nests at most {JSON_MAX_DEPTH} levels deep.")


# depth counts the containers already open around node, as Utf8JsonWriter does.
def _to_json(node, depth: int):
    kind = type(node)
    if kind is str or kind is bool or node is None:
        return node
    if kind is int:
        return node
    if kind is dict or kind is list:
        _require_json_depth(depth + 1)
        return node
    if kind is float and math.isfinite(node):
        digits = jsontext.double_text(node)
        return jsontext.JsonRaw(digits if "." in digits or "E" in digits else digits + ".0")
    return _to_json_other(node, depth)


def _to_json_other(node, depth: int):
    if isinstance(node, (dict, list)):
        _require_json_depth(depth + 1)
        return node
    if isinstance(node, (Int32, Timestamp, bytes, bytearray)) or (isinstance(node, float) and not math.isfinite(node)):
        _require_json_depth(depth + 1)
    if node is None or isinstance(node, (bool, str)):
        return node
    if isinstance(node, Int32):
        return {_INT32_TAG: int(node)}
    if isinstance(node, int):
        return int(node)
    if isinstance(node, float):
        if math.isfinite(node):
            digits = jsontext.double_text(node)
            return jsontext.JsonRaw(digits if any(marker in digits for marker in ".E") else digits + ".0")
        return {_DOUBLE_TAG: "NaN" if math.isnan(node) else ("Infinity" if node > 0 else "-Infinity")}
    if isinstance(node, Timestamp):
        return {_DATE_TAG: node.isoformat()}
    if isinstance(node, (bytes, bytearray)):
        return {_BINARY_TAG: base64.b64encode(node).decode("ascii")}
    raise TypeError(f"{type(node).__name__} is not a data tree value type.")


def json_loads(text: str | bytes):
    if isinstance(text, str):
        data = text.encode("utf-8", "surrogatepass")
        tree = _parse_typed_json(jsontext.checked_text(text), from_latin1=False)
    else:
        data = text
        tree = _read_typed_json(data)
    _require_json_depth(jsontext.nesting_depth(data))
    return tree


# json_loads of a file, holding one copy of its text.
def json_read_file(path: str | Path):
    with open(path, "rb") as source:
        if os.fstat(source.fileno()).st_size == 0:
            return json_loads(b"")
        with mmap.mmap(source.fileno(), 0, access=mmap.ACCESS_READ) as mapped:
            return json_loads(mapped)


def _read_typed_json(data):
    if jsontext.fits_latin1_reading(data):
        try:
            return _parse_typed_json(jsontext.checked_text(str(data, "latin-1")), from_latin1=True)
        except AssetFormatError:
            # Read again as UTF-8 so the message names the text as it is.
            pass
    try:
        text = str(data, "utf-8")
    except UnicodeDecodeError as error:
        raise AssetFormatError(f"JSON is not valid UTF-8: {error}") from error
    return _parse_typed_json(jsontext.checked_text(text), from_latin1=False)


# json.loads with hooks that hand back the finished values, so no second tree is built.
def _parse_typed_json(text: str, from_latin1: bool):
    builder = _TypedJsonBuilder(from_latin1)
    with jsontext.recursion_allowance(JSON_MAX_DEPTH):
        try:
            value = json.loads(text, object_pairs_hook=builder.object, parse_int=builder.integer, parse_float=builder.double, parse_constant=builder.constant)
            return builder.value(value)
        except json.JSONDecodeError as error:
            raise AssetFormatError(f"Invalid JSON: {error}") from error
        except AssetFormatError:
            # A syntax error further on is reported first.
            path = _failing_path(jsontext.loads(text), "$")
            if path is None:
                raise
            raise AssetFormatError(f"{path}: {sys.exc_info()[1]}") from None


# Where the first value typed JSON cannot hold sits, in the order the builder met them.
def _failing_path(value, path: str) -> str | None:
    builder = _TypedJsonBuilder(from_latin1=False)
    try:
        if isinstance(value, jsontext.JsonNumber):
            (builder.double if not value.is_integer_literal else builder.integer)(str(value))
        elif isinstance(value, jsontext.JsonObject) and len(value) == 1 and value[0][0] in _TAGS:
            content = value[0][1]
            if isinstance(content, jsontext.JsonNumber):
                content = (builder.double if not content.is_integer_literal else builder.integer)(str(content))
            builder.tagged(value[0][0], content)
        elif isinstance(value, jsontext.JsonObject):
            return next((found for key, child in value if (found := _failing_path(child, f"{path}.{key}"))), None)
        elif isinstance(value, list):
            return next((found for index, child in enumerate(value) if (found := _failing_path(child, f"{path}[{index}]"))), None)
    except AssetFormatError:
        return path
    return None


class _TypedJsonBuilder:
    def __init__(self, from_latin1: bool) -> None:
        self.from_latin1 = from_latin1
        self.leaves = _SharedLeaves()
        self.integers: dict = {}
        self.doubles: dict = {}

    def integer(self, text: str) -> int:
        value = self.integers.get(text)
        if value is None:
            value = int(text)
            if not INT64_MIN <= value <= INT64_MAX:
                raise AssetFormatError(f"{text} does not fit a 64-bit integer.")
            if len(self.integers) < _SHARE_LIMIT:
                self.integers[text] = value
        return value

    def double(self, text: str) -> float:
        value = _shared(self.doubles, text, float)
        if not math.isfinite(value):
            raise AssetFormatError(f"{text} is not a finite double.")
        return value

    def constant(self, name: str):
        raise AssetFormatError(f"'{name}' is not valid JSON.")

    # Strings and lists reach no hook of their own, so the object or document holding them finishes them.
    def value(self, value):
        if not self.from_latin1:
            return value
        if type(value) is str:
            return jsontext.decoded_from_latin1(value)
        if type(value) is list:
            value[:] = map(self.value, value)
        return value

    def object(self, pairs: list):
        if self.from_latin1:
            pairs = [(jsontext.decoded_from_latin1(key), self.value(value)) for key, value in pairs]
        if len(pairs) == 1:
            tagged = self.tagged(*pairs[0])
            if tagged is not _NOT_TAGGED:
                return tagged
        dictionary = dict(pairs)
        if len(dictionary) != len(pairs):
            seen: set = set()
            repeated = next(key for key, _ in pairs if key in seen or seen.add(key))
            raise AssetFormatError(f"The key '{repeated}' appears twice in one dictionary.")
        return dictionary

    def tagged(self, tag: str, content):
        if tag == _INT32_TAG:
            if type(content) is not int:
                raise AssetFormatError(f"{_INT32_TAG} does not hold an integer.")
            if not -(1 << 31) <= content < 1 << 31:
                raise AssetFormatError(f"{content} does not fit a 32-bit integer.")
            return _shared(self.leaves.int32, content, Int32)
        if tag == _DATE_TAG:
            return Timestamp.parse(jsontext.require_kind(content, str, "a date string"))
        if tag == _BINARY_TAG:
            try:
                return base64_text.decode(jsontext.require_kind(content, str, "base64 text"))
            except ValueError as error:
                raise AssetFormatError(f"Invalid base64: {error}") from error
        if tag == _DOUBLE_TAG:
            text = jsontext.require_kind(content, str, "a double as text")
            named = _NAMED_DOUBLES.get(text.strip().lower())
            if named is not None:
                return named
            number = _DOUBLE_TEXT.fullmatch(text)
            if number is None:
                raise AssetFormatError(f"'{text}' is not a double.")
            parsed = float(number[1].replace(",", ""))
            if not math.isfinite(parsed):
                raise AssetFormatError(f"'{text}' is not a finite double.")
            return parsed
        return _NOT_TAGGED


_NOT_TAGGED = object()
_TAGS = (_INT32_TAG, _DATE_TAG, _BINARY_TAG, _DOUBLE_TAG)
