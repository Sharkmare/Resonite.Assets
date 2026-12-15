"""The node tree of an FBX file, binary or ASCII, as Assimp's FBX tokenizers read it (code/AssetLib/FBX/FBXBinaryTokenizer.cpp
and FBXTokenizer.cpp). Nothing is interpreted: objects, connections and properties are left to the caller.

A property carries its type code. Binary documents keep the code they were written with: Y short, C bool, I int, F float,
D double, L long, S str, R bytes, and arrays f float32, d float64, l int64, i int32, b bool (numpy arrays). ASCII documents
carry no types, so an integer is L, any other number D, quoted or bare text S, and an array l or d.
"""
from __future__ import annotations

import struct
import zlib
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError

_BINARY_MAGIC = b"Kaydara FBX Binary  \x00"
_MAGIC_LENGTH = 23
_HEADER_LENGTH = _MAGIC_LENGTH + 4
_WIDE_RECORDS_FROM = 7500
_MAXIMUM_DEPTH = 256
_RAW_ENCODING = 0
_DEFLATE_ENCODING = 1
# The most bytes one array may claim, so a hostile count is refused before anything is allocated.
_MAXIMUM_ARRAY_BYTES = 0x7FFFFFC7
# Deflate cannot expand data by more than 1032 to 1, so a count beyond that is refused before its buffer is made.
_MAXIMUM_DEFLATE_RATIO = 1032
_DEFLATE_SLACK = 64
_SCALARS = {"Y": "<h", "C": "<?", "I": "<i", "F": "<f", "D": "<d", "L": "<q"}
_ARRAYS = {"f": np.dtype("<f4"), "d": np.dtype("<f8"), "l": np.dtype("<i8"), "i": np.dtype("<i4"), "b": np.dtype("u1")}
_SEPARATORS = ",:{}*;\""


@dataclass
class FbxProperty:
    type: str
    value: object


@dataclass
class FbxNode:
    name: str
    properties: list[FbxProperty] = field(default_factory=list)
    children: list["FbxNode"] = field(default_factory=list)

    def child(self, name: str) -> "FbxNode | None":
        return next((child for child in self.children if child.name == name), None)


@dataclass
class FbxDocument:
    is_binary: bool
    # The binary header's version; for ASCII, FBXHeaderExtension/FBXVersion, or 0 when the file has none.
    version: int
    nodes: list[FbxNode]

    def node(self, name: str) -> FbxNode | None:
        return next((node for node in self.nodes if node.name == name), None)

    @staticmethod
    def read_file(path: str | Path) -> "FbxDocument":
        return FbxDocument.read(Path(path).read_bytes())

    @staticmethod
    def read(data: bytes) -> "FbxDocument":
        if data[:len(_BINARY_MAGIC)] == _BINARY_MAGIC:
            return _BinaryTokenizer(data).document()
        if data[:len(b"Kaydara")] == b"Kaydara":
            raise AssetFormatError("The file starts like a binary FBX but its header is not 'Kaydara FBX Binary  '.")
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError as error:
            raise AssetFormatError(f"An ASCII FBX is not UTF-8: {error}.") from error
        nodes = _AsciiTokenizer(text).document()
        return FbxDocument(False, _ascii_version(nodes), nodes)


def _ascii_version(nodes: list[FbxNode]) -> int:
    header = next((node for node in nodes if node.name == "FBXHeaderExtension"), None)
    version = header.child("FBXVersion") if header else None
    if version and version.properties and version.properties[0].type == "L" and 0 <= version.properties[0].value <= 0x7FFFFFFF:
        return version.properties[0].value
    return 0


class _BinaryTokenizer:
    def __init__(self, data: bytes):
        self._data = data
        self._wide = False

    def document(self) -> FbxDocument:
        data = self._data
        if len(data) < _HEADER_LENGTH or data[_MAGIC_LENGTH - 2] != 0x1A or data[_MAGIC_LENGTH - 1] != 0:
            raise AssetFormatError("The binary FBX header is cut short.")
        version = struct.unpack_from("<i", data, _MAGIC_LENGTH)[0]
        self._wide = version >= _WIDE_RECORDS_FROM
        nodes = []
        offset = _HEADER_LENGTH
        while True:
            node, offset = self._record(offset, len(data), 0)
            if node is None:
                break
            nodes.append(node)
        return FbxDocument(True, version, nodes)

    def _require(self, offset: int, length: int, limit: int, what: str) -> None:
        if length < 0 or offset + length > limit:
            raise AssetFormatError(f"{what} at {offset} needs {length} bytes, past {limit}.")

    def _count(self, at: int) -> int:
        return struct.unpack_from("<Q" if self._wide else "<I", self._data, at)[0]

    # None at the zero record that ends a list, or at the end of the file for the top level of a file with no footer.
    def _record(self, offset: int, limit: int, depth: int) -> tuple[FbxNode | None, int]:
        data = self._data
        if depth == 0 and offset == len(data):
            return None, offset
        if depth > _MAXIMUM_DEPTH:
            raise AssetFormatError(f"Nodes nest deeper than {_MAXIMUM_DEPTH}.")
        count_size = 8 if self._wide else 4
        self._require(offset, 3 * count_size + 1, limit, "a node record")
        end = self._count(offset)
        property_count = self._count(offset + count_size)
        property_length = self._count(offset + 2 * count_size)
        name_length = data[offset + 3 * count_size]
        offset += 3 * count_size + 1
        if end == 0 and property_count == 0 and property_length == 0 and name_length == 0:
            return None, offset
        if end < offset or end > limit:
            raise AssetFormatError(f"A node ends at {end}, outside {offset}..{limit}.")
        self._require(offset, name_length, end, "a node name")
        name = data[offset:offset + name_length].decode("ascii", errors="replace")
        offset += name_length
        properties_end = offset + property_length
        if properties_end > end:
            raise AssetFormatError(f"Node '{name}' has {property_length} bytes of properties, past its end.")
        properties = []
        for _ in range(property_count):
            prop, offset = self._property(offset, properties_end, name)
            properties.append(prop)
        if offset != properties_end:
            raise AssetFormatError(f"Node '{name}' says {property_length} bytes of properties but they take a different length.")
        children = []
        while offset < end:
            child, offset = self._record(offset, end, depth + 1)
            if child is None:
                break
            children.append(child)
        if offset != end:
            raise AssetFormatError(f"Node '{name}' says it ends at {end} but its children end at {offset}.")
        return FbxNode(name, properties, children), offset

    def _property(self, offset: int, limit: int, node: str) -> tuple[FbxProperty, int]:
        data = self._data
        self._require(offset, 1, limit, f"a property of '{node}'")
        code = chr(data[offset])
        offset += 1
        if code in _SCALARS:
            size = struct.calcsize(_SCALARS[code])
            self._require(offset, size, limit, "a scalar")
            value = struct.unpack_from(_SCALARS[code], data, offset)[0]
            return FbxProperty(code, value), offset + size
        if code in ("S", "R"):
            self._require(offset, 4, limit, "a length")
            length = struct.unpack_from("<I", data, offset)[0]
            self._require(offset + 4, length, limit, "a string" if code == "S" else "raw bytes")
            raw = bytes(data[offset + 4:offset + 4 + length])
            if code == "S":
                try:
                    return FbxProperty("S", raw.decode("utf-8")), offset + 4 + length
                except UnicodeDecodeError as error:
                    raise AssetFormatError(f"A string of '{node}' is not UTF-8: {error}.") from error
            return FbxProperty("R", raw), offset + 4 + length
        if code in _ARRAYS:
            return self._array(code, offset, limit)
        raise AssetFormatError(f"Node '{node}' has a property of unknown type '{code}' (0x{ord(code):02X}).")

    def _array(self, code: str, offset: int, limit: int) -> tuple[FbxProperty, int]:
        self._require(offset, 12, limit, "an array header")
        count, encoding, stored = struct.unpack_from("<III", self._data, offset)
        offset += 12
        self._require(offset, stored, limit, "array data")
        dtype = _ARRAYS[code]
        expected = count * dtype.itemsize
        if expected > _MAXIMUM_ARRAY_BYTES:
            raise AssetFormatError(f"An array of {count} elements is larger than {_MAXIMUM_ARRAY_BYTES} bytes.")
        payload = bytes(self._data[offset:offset + stored])
        if encoding == _RAW_ENCODING:
            raw = payload
        elif encoding == _DEFLATE_ENCODING:
            if expected > stored * _MAXIMUM_DEFLATE_RATIO + _DEFLATE_SLACK:
                raise AssetFormatError(f"An array claims {count} elements from {stored} compressed bytes, more than deflate can hold.")
            raw = _inflate(payload, expected)
        else:
            raise AssetFormatError(f"An array has unknown encoding {encoding}.")
        if len(raw) != expected:
            raise AssetFormatError(f"An array says {count} elements ({expected} bytes) but holds {len(raw)} bytes.")
        values = np.frombuffer(raw, dtype).copy()
        if code == "b":
            values = values != 0
        return FbxProperty(code, values), offset + stored


# At most one byte past what the count promises is read, so a mismatch is seen without inflating a bomb.
def _inflate(payload: bytes, expected: int) -> bytes:
    try:
        return zlib.decompressobj().decompress(payload, expected + 1)
    except zlib.error as error:
        raise AssetFormatError(f"An array's zlib data is corrupt: {error}.") from error


class _AsciiTokenizer:
    """Assimp's ASCII tokenizer: ';' starts a comment to the end of the line, text in double quotes has no escapes, and
    ',' ':' '{' '}' '*' separate tokens. A property list ends at a line break that does not follow a comma."""

    def __init__(self, text: str):
        self._text = text
        self._position = 0

    def document(self) -> list[FbxNode]:
        nodes = self._nodes(0)
        self._skip_blank(True)
        if self._position < len(self._text):
            raise self._error(f"unexpected '{self._text[self._position]}'")
        return nodes

    def _nodes(self, depth: int) -> list[FbxNode]:
        if depth > _MAXIMUM_DEPTH:
            raise self._error(f"nodes nest deeper than {_MAXIMUM_DEPTH}")
        nodes = []
        while True:
            self._skip_blank(True)
            if self._position >= len(self._text) or self._peek() == "}":
                return nodes
            nodes.append(self._node(depth))

    def _node(self, depth: int) -> FbxNode:
        name = self._word()
        if not name:
            raise self._error("a node name was expected")
        self._skip_blank(False)
        self._expect(":")
        node = FbxNode(name)
        self._skip_blank(False)
        if self._peek() == "*":
            node.properties.append(self._array())
            return node
        while self._position < len(self._text) and self._peek() not in ("{", "\n", "\r", "}"):
            node.properties.append(self._value())
            self._skip_blank(False)
            if self._peek() != ",":
                break
            self._position += 1
            self._skip_blank(True)
        self._skip_blank(False)
        if self._peek() == "{":
            self._position += 1
            node.children = self._nodes(depth + 1)
            self._skip_blank(True)
            self._expect("}")
        return node

    def _array(self) -> FbxProperty:
        self._expect("*")
        count_text = self._word()
        if not count_text.isascii() or not count_text.isdigit():
            raise self._error(f"'{count_text}' is not an array length")
        count = int(count_text)
        self._skip_blank(True)
        self._expect("{")
        self._skip_blank(True)
        numbers = []
        if self._peek() != "}":
            if self._word() != "a":
                raise self._error("an array's values start with 'a:'")
            self._skip_blank(False)
            self._expect(":")
            self._skip_blank(True)
            while self._peek() != "}":
                if self._position >= len(self._text):
                    raise self._error("an array is not closed")
                numbers.append(self._word())
                self._skip_blank(True)
                if self._peek() == ",":
                    self._position += 1
                    self._skip_blank(True)
        self._expect("}")
        if len(numbers) != count:
            raise self._error(f"an array says {count} values but holds {len(numbers)}")
        if all(_is_integer(number) for number in numbers):
            return FbxProperty("l", np.array([self._integer(number) for number in numbers], np.int64))
        return FbxProperty("d", np.array([self._double(number) for number in numbers], np.float64))

    def _value(self) -> FbxProperty:
        if self._peek() == '"':
            close = self._text.find('"', self._position + 1)
            if close < 0:
                raise self._error("a string is not closed")
            value = self._text[self._position + 1:close]
            self._position = close + 1
            return FbxProperty("S", value)
        word = self._word()
        if not word:
            raise self._error("a property value was expected")
        if _is_integer(word):
            return FbxProperty("L", self._integer(word))
        number = _float_or_none(word)
        if number is not None:
            return FbxProperty("D", number)
        return FbxProperty("S", word)

    def _integer(self, word: str) -> int:
        value = int(word)
        if not -(2 ** 63) <= value < 2 ** 63:
            raise self._error(f"'{word}' is out of range")
        return value

    def _double(self, word: str) -> float:
        number = _float_or_none(word)
        if number is None:
            raise self._error(f"'{word}' is not a number")
        return number

    def _word(self) -> str:
        start = self._position
        text = self._text
        while self._position < len(text) and not text[self._position].isspace() and text[self._position] not in _SEPARATORS:
            self._position += 1
        return text[start:self._position]

    def _peek(self) -> str:
        return self._text[self._position] if self._position < len(self._text) else "\0"

    def _expect(self, expected: str) -> None:
        if self._peek() != expected:
            raise self._error(f"'{expected}' was expected")
        self._position += 1

    def _skip_blank(self, cross_lines: bool) -> None:
        text = self._text
        while self._position < len(text):
            current = text[self._position]
            if current == ";":
                while self._position < len(text) and text[self._position] != "\n":
                    self._position += 1
            elif current in " \t" or (cross_lines and current in "\r\n"):
                self._position += 1
            else:
                return

    def _error(self, message: str) -> AssetFormatError:
        line = 1 + self._text.count("\n", 0, min(self._position, len(self._text)))
        return AssetFormatError(f"ASCII FBX line {line}: {message}.")


def _is_integer(word: str) -> bool:
    digits = word[1:] if word[:1] in ("-", "+") else word
    return bool(digits) and digits.isascii() and digits.isdigit()


# .NET's double.TryParse with NumberStyles.Float: optional sign, digits with one point, optional exponent; no inf, nan or '_'.
def _float_or_none(word: str) -> float | None:
    body = word[1:] if word[:1] in ("-", "+") else word
    mantissa, _, exponent = body.lower().partition("e")
    whole, _, fraction = mantissa.partition(".")
    if not (whole + fraction) or not (whole + fraction).isascii() or not (whole + fraction).isdigit():
        return None
    if "e" in body.lower():
        exponent_digits = exponent[1:] if exponent[:1] in ("-", "+") else exponent
        if not exponent_digits or not exponent_digits.isascii() or not exponent_digits.isdigit():
            return None
    return float(word)
