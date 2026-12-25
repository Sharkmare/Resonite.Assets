from __future__ import annotations

import codecs
import enum
import json
import math
import re
import sys
import unicodedata
from contextlib import contextmanager
from decimal import Decimal
from fractions import Fraction

import numpy as np

from .binary import AssetFormatError

INDENT = "  "
# Every JSON file is written with "\n" on every platform (conformance/README.md).
NEWLINE = "\n"
# Python frames one nesting level costs at most, across the parser, readers and writers.
_FRAMES_PER_LEVEL = 4


# Kept to what the deepest supported tree needs, because past it the C stack overflows.
@contextmanager
def recursion_allowance(levels: int):
    previous = sys.getrecursionlimit()
    sys.setrecursionlimit(max(previous, previous + levels * _FRAMES_PER_LEVEL))
    try:
        yield
    except RecursionError as error:
        raise AssetFormatError(f"The tree is nested deeper than {levels} levels.") from error
    finally:
        sys.setrecursionlimit(previous)


class JsonNumber(str):
    @property
    def is_integer_literal(self) -> bool:
        return not any(marker in self for marker in ".eE")


class JsonObject(list):
    # JsonElement.TryGetProperty: when a name repeats, the last one wins.
    def get(self, name: str, default=None):
        for key, value in reversed(self):
            if key == name:
                return value
        return default

    def __contains__(self, name) -> bool:
        return any(key == name for key, _ in self)


class JsonRaw(str):
    pass


# Compares as the float it holds and writes back as its source text, as JsonNode does.
class JsonDecimal(float):
    def __new__(cls, text: str):
        instance = super().__new__(cls, float(text))
        instance.text = text
        return instance


def _refuse_constant(name: str):
    raise AssetFormatError(f"'{name}' is not valid JSON.")


_SURROGATE_ESCAPE_START = re.compile(r"\\u[dD][89a-fA-F]")
_ESCAPE = re.compile(r"\\(?:u([0-9a-fA-F]{4})|.)", re.DOTALL)
_HIGH_SURROGATES = range(0xD800, 0xDC00)
_LOW_SURROGATES = range(0xDC00, 0xE000)


def checked_text(text: str | bytes) -> str:
    """Decodes JSON as UTF-8 and refuses a lone surrogate escape, as the other languages do."""
    if isinstance(text, (bytes, bytearray)):
        try:
            text = bytes(text).decode("utf-8")
        except UnicodeDecodeError as error:
            raise AssetFormatError(f"JSON is not valid UTF-8: {error}") from error
    if _SURROGATE_ESCAPE_START.search(text):
        _require_paired_surrogate_escapes(text)
    return text


def _require_paired_surrogate_escapes(text: str) -> None:
    escapes = list(_ESCAPE.finditer(text))
    index = 0
    while index < len(escapes):
        escape = escapes[index]
        unit = int(escape.group(1), 16) if escape.group(1) else None
        index += 1
        if unit in _LOW_SURROGATES:
            raise AssetFormatError("JSON has a lone low surrogate escape.")
        if unit not in _HIGH_SURROGATES:
            continue
        following = escapes[index] if index < len(escapes) else None
        if following is None or following.start() != escape.end() or int(following.group(1) or "0", 16) not in _LOW_SURROGATES:
            raise AssetFormatError("JSON has a lone high surrogate escape.")
        index += 1


_DECODE_CHUNK_BYTES = 1 << 22
_BYTE_ORDER_MARK = codecs.BOM_UTF8
# Escapes for U+0080 to U+00FF look like UTF-8 bytes in a Latin-1 reading.
_HIGH_BYTE_ESCAPE = re.compile(rb"\\u00[89a-fA-F]")
_WIDER_THAN_A_BYTE = re.compile(r"([^\x00-\xff]+)")


# Whether decoded_from_latin1 can recover the strings.
def fits_latin1_reading(data) -> bool:
    if data[:len(_BYTE_ORDER_MARK)] == _BYTE_ORDER_MARK or _HIGH_BYTE_ESCAPE.search(data):
        return False
    decoder = codecs.getincrementaldecoder("utf-8")()
    try:
        for start in range(0, len(data), _DECODE_CHUNK_BYTES):
            decoder.decode(data[start:start + _DECODE_CHUNK_BYTES])
        decoder.decode(b"", True)
    except UnicodeDecodeError:
        return False
    return True


def decoded_from_latin1(text: str) -> str:
    if text.isascii():
        return text
    try:
        return text.encode("latin-1").decode("utf-8")
    except UnicodeEncodeError:
        # Escapes past U+00FF are characters already, so only the runs between them are bytes.
        pieces = _WIDER_THAN_A_BYTE.split(text)
        return "".join(piece if index & 1 else piece.encode("latin-1").decode("utf-8") for index, piece in enumerate(pieces))


# Objects and arrays open at once, for syntactically valid UTF-8 JSON.
def nesting_depth(data) -> int:
    depth = deepest = in_string = position = 0
    while position < len(data):
        end = min(position + _DECODE_CHUNK_BYTES, len(data))
        while end < len(data) and data[end - 1] == ord("\\"):
            end += 1
        chunk = data[position:end].replace(b"\\\\", b"__").replace(b'\\"', b"__")
        position = end
        codes = np.frombuffer(chunk, np.uint8)
        quote, opening, closing = codes == ord('"'), (codes == ord("[")) | (codes == ord("{")), (codes == ord("]")) | (codes == ord("}"))
        marks = np.flatnonzero(quote | opening | closing)
        if not marks.size:
            continue
        inside = (np.cumsum(quote[marks], dtype=np.int64) + in_string) & 1
        in_string = int(inside[-1])
        steps = np.where(inside, 0, opening[marks].astype(np.int8) - closing[marks].astype(np.int8))
        open_after = np.cumsum(steps, dtype=np.int64) + depth
        depth, deepest = int(open_after[-1]), max(deepest, int(open_after.max()))
    return deepest


def loads(text: str | bytes):
    text = checked_text(text)
    try:
        return json.loads(text, object_pairs_hook=JsonObject, parse_int=JsonNumber, parse_float=JsonNumber,
                          parse_constant=_refuse_constant)
    except json.JSONDecodeError as error:
        raise AssetFormatError(f"Invalid JSON: {error}") from error


# JsonNode.Parse, refusing a repeated property name and keeping non-canonical numbers as text.
def loads_nodes(text: str | bytes):
    return _as_nodes(loads(text))


def _as_nodes(value):
    if isinstance(value, JsonObject):
        node = {}
        for key, child in value:
            if key in node:
                raise AssetFormatError(f"The property '{key}' appears twice in one object.")
            node[key] = _as_nodes(child)
        return node
    if isinstance(value, list):
        return [_as_nodes(child) for child in value]
    if isinstance(value, JsonNumber):
        if value.is_integer_literal and str(int(value)) == value:
            return int(value)
        return JsonDecimal(value)
    return value


def require_kind(value, kind: type, what: str):
    mistaken = (kind is int and isinstance(value, bool)) or (kind is str and isinstance(value, JsonNumber))
    if not isinstance(value, kind) or mistaken:
        raise AssetFormatError(f"Expected {what} in JSON, found {type(value).__name__}.")
    return value


def integer(value, minimum: int, maximum: int) -> int:
    require_kind(value, JsonNumber, "a number")
    if not value.is_integer_literal:
        raise AssetFormatError(f"{value} is not an integer.")
    parsed = int(value)
    if not minimum <= parsed <= maximum:
        raise AssetFormatError(f"{value} is outside {minimum}..{maximum}.")
    return parsed


def double(value) -> float:
    require_kind(value, JsonNumber, "a number")
    return float(value)


# Utf8JsonReader.GetSingle rounds the text to float32 once, where a double first rounds twice.
def single(value) -> float:
    require_kind(value, JsonNumber, "a number")
    as_double = float(value)
    with np.errstate(over="ignore"):
        nearest = np.float32(as_double)
    # Measured against the .NET tool: a value past float.MaxValue reads as an infinity, not an error.
    if np.isinf(nearest):
        return float(nearest)
    with np.errstate(over="ignore"):
        neighbour = np.nextafter(nearest, np.float32(np.inf if as_double > float(nearest) else -np.inf), dtype=np.float32)
    if as_double != float(nearest) and as_double == (float(nearest) + float(neighbour)) / 2:
        exact = Fraction(str(value))
        candidates = sorted((nearest, neighbour), key=lambda candidate: (abs(Fraction(float(candidate)) - exact), int(candidate.view(np.uint32)) & 1))
        nearest = candidates[0]
    return float(nearest)


# .NET's round-trip number text, measured on Utf8JsonWriter (docs/formats/datatree.md).
_SINGLE_POSITIONAL_DIGITS = 9
_DOUBLE_POSITIONAL_DIGITS = 17
_SMALLEST_POSITIONAL_POINT = -3


def format_single(number: float) -> JsonRaw:
    return JsonRaw(single_text(number))


def format_double(number: float) -> JsonRaw:
    return JsonRaw(double_text(number))


def single_text(number: float) -> str:
    value = np.float32(number)
    if not np.isfinite(value):
        raise ValueError(f"{number} cannot be written as a JSON number.")
    if value == 0:
        return "-0" if np.signbit(value) else "0"
    digits, point = _shortest_single_digits(abs(value))
    return ("-" if value < 0 else "") + _layout(digits, point, _SINGLE_POSITIONAL_DIGITS)


def double_text(number: float) -> str:
    value = float(number)
    if not math.isfinite(value):
        raise ValueError(f"{number} cannot be written as a JSON number.")
    if value == 0:
        return "-0" if math.copysign(1.0, value) < 0 else "0"
    # repr is the shortest round-trip text with ties read as round-half-even, the same choice .NET makes.
    mantissa, _, exponent = repr(abs(value)).partition("e")
    whole, _, fraction = mantissa.partition(".")
    significant = (whole + fraction).lstrip("0")
    point = len(whole) + int(exponent or 0) - (len(whole) + len(fraction) - len(significant))
    return ("-" if value < 0 else "") + _layout(significant.rstrip("0"), point, _DOUBLE_POSITIONAL_DIGITS)


# numpy's shortest float32 text misses boundary values round-half-even reads back, unlike .NET.
def _shortest_single_digits(value: np.float32) -> tuple[str, int]:
    exact = Fraction(float(value))
    below = Fraction(float(np.nextafter(value, np.float32(0))))
    with np.errstate(over="ignore"):
        above_float = np.nextafter(value, np.float32(np.inf))
    above = Fraction(float(above_float)) if np.isfinite(above_float) else exact + (exact - below)
    low_bound, high_bound = (exact + below) / 2, (exact + above) / 2
    inclusive = int(value.view(np.uint32)) & 1 == 0
    first_digit_power = Decimal(float(value)).adjusted()
    for digit_count in range(1, _SINGLE_POSITIONAL_DIGITS + 1):
        unit = Fraction(10) ** (first_digit_power - digit_count + 1)
        floor_count = exact // unit
        best = None
        for count in (floor_count, floor_count + 1):
            candidate = count * unit
            within = low_bound <= candidate <= high_bound if inclusive else low_bound < candidate < high_bound
            if within and (best is None or abs(candidate - exact) < abs(best * unit - exact)):
                best = count
        if best is not None:
            text = str(best).rstrip("0")
            return text, first_digit_power + 1 + (len(str(best)) - digit_count)
    raise AssertionError(f"No shortest text found for {value}.")


def _layout(digits: str, point: int, positional_digits: int) -> str:
    if point > max(len(digits), positional_digits) or point < _SMALLEST_POSITIONAL_POINT:
        mantissa = digits[0] + ("." + digits[1:] if len(digits) > 1 else "")
        exponent = point - 1
        return f"{mantissa}E{'-' if exponent < 0 else '+'}{abs(exponent):02d}"
    if point <= 0:
        return "0." + "0" * -point + digits
    if point >= len(digits):
        return digits + "0" * (point - len(digits))
    return digits[:point] + "." + digits[point:]


class Escaping(enum.Enum):
    # JavaScriptEncoder.Default: only printable ASCII is kept, less the HTML-sensitive characters.
    DEFAULT = "default"
    # JavaScriptEncoder.UnsafeRelaxedJsonEscaping: most text is kept as it is.
    RELAXED = "relaxed"


_SHORT_ESCAPES = {"\b": "\\b", "\f": "\\f", "\n": "\\n", "\r": "\\r", "\t": "\\t"}
_HTML_SENSITIVE = set("\"&'+<>`")
# What the relaxed encoder still escapes, measured on .NET 11 (docs/formats/datatree.md).
_RELAXED_FORBIDDEN_CATEGORIES = {"Cc", "Cn", "Co", "Cs", "Zl", "Zp", "Zs"}
_RELAXED_FORBIDDEN_CODE_POINTS = {0xFEFF}
# Unassigned in Python's unicodedata 13.0 but defined in the .NET tables, so .NET keeps them raw.
_ASSIGNED_SINCE_UNICODE_13 = (
    (0x061D, 0x061D), (0x0870, 0x088E), (0x0890, 0x0891), (0x0897, 0x089F), (0x08B5, 0x08B5), (0x08C8, 0x08D2),
    (0x0C3C, 0x0C3C), (0x0C5D, 0x0C5D), (0x0CDD, 0x0CDD), (0x0CF3, 0x0CF3), (0x0ECE, 0x0ECE), (0x170D, 0x170D),
    (0x1715, 0x1715), (0x171F, 0x171F), (0x180F, 0x180F), (0x1AC1, 0x1ACE), (0x1B4C, 0x1B4C), (0x1B4E, 0x1B4F),
    (0x1B7D, 0x1B7F), (0x1C89, 0x1C8A), (0x1DFA, 0x1DFA), (0x20C0, 0x20C0), (0x2427, 0x2429), (0x2C2F, 0x2C2F),
    (0x2C5F, 0x2C5F), (0x2E53, 0x2E5D), (0x2FFC, 0x2FFF), (0x31E4, 0x31E5), (0x31EF, 0x31EF), (0x9FFD, 0x9FFF),
    (0xA7C0, 0xA7C1), (0xA7CB, 0xA7CD), (0xA7D0, 0xA7D1), (0xA7D3, 0xA7D3), (0xA7D5, 0xA7DC), (0xA7F2, 0xA7F4),
    (0xFBC2, 0xFBC2), (0xFD40, 0xFD4F), (0xFDCF, 0xFDCF), (0xFDFE, 0xFDFF),
)


def _unicode_escape(code: int) -> str:
    if code > 0xFFFF:
        code -= 0x10000
        return f"\\u{0xD800 + (code >> 10):04X}\\u{0xDC00 + (code & 0x3FF):04X}"
    return f"\\u{code:04X}"


def _relaxed_keeps(character: str) -> bool:
    code = ord(character)
    if character == " ":
        return True
    if code in _RELAXED_FORBIDDEN_CODE_POINTS:
        return False
    category = unicodedata.category(character)
    if category == "Cn":
        return any(first <= code <= last for first, last in _ASSIGNED_SINCE_UNICODE_13)
    return category not in _RELAXED_FORBIDDEN_CATEGORIES


_SAFE_RUNS = {
    Escaping.RELAXED: re.compile(r"[ !#-\[\]-~]*"),
    Escaping.DEFAULT: re.compile("[" + "".join(re.escape(chr(code)) for code in range(0x20, 0x7F) if chr(code) != "\\" and chr(code) not in _HTML_SENSITIVE) + "]*"),
}


def _escape_character(character: str, escaping: Escaping) -> str:
    code = ord(character)
    if character == "\\":
        return "\\\\"
    if character in _SHORT_ESCAPES:
        return _SHORT_ESCAPES[character]
    if escaping == Escaping.RELAXED:
        if character == '"':
            return '\\"'
        return character if code <= 0xFFFF and _relaxed_keeps(character) else _unicode_escape(code)
    return character if 0x20 <= code < 0x7F and character not in _HTML_SENSITIVE else _unicode_escape(code)


class _EscapeTable(dict):
    """Each character's escaped text, worked out the first time the character is written."""

    def __init__(self, escaping: Escaping) -> None:
        super().__init__()
        self._escaping = escaping

    def __missing__(self, character: str) -> str:
        escaped = self[character] = _escape_character(character, self._escaping)
        return escaped


_ESCAPE_TABLES = {escaping: _EscapeTable(escaping) for escaping in Escaping}


def escape_string(text: str, escaping: Escaping = Escaping.RELAXED) -> str:
    if _SAFE_RUNS[escaping].fullmatch(text):
        return f'"{text}"'
    return '"' + "".join(map(_ESCAPE_TABLES[escaping].__getitem__, text)) + '"'


def dumps(value, indented: bool = True, escaping: Escaping = Escaping.RELAXED) -> str:
    parts: list[str] = []
    dump(value, parts.append, indented, escaping)
    return "".join(parts)


def dump(value, append, indented: bool = True, escaping: Escaping = Escaping.RELAXED, convert=None) -> None:
    _write(_WriteState(append, indented, escaping, convert), value, 0)


_WRITER_KINDS_IN_ORDER = (JsonRaw, JsonNumber, JsonDecimal, str, int, float, dict, JsonObject, list, tuple)


class _WriteState:
    __slots__ = ("append", "indented", "escaping", "separators", "convert")

    def __init__(self, append, indented: bool, escaping: Escaping, convert=None) -> None:
        self.append = append
        self.convert = convert
        self.indented = indented
        self.escaping = escaping
        self.separators = [NEWLINE + INDENT * depth for depth in range(8)]

    def newline(self, depth: int) -> str:
        separators = self.separators
        while depth >= len(separators):
            separators.append(NEWLINE + INDENT * len(separators))
        return separators[depth]


# Plain functions with one call per level keep deep nesting within the C stack.
def _write(state: _WriteState, value, depth: int) -> None:
    if state.convert is not None:
        value = state.convert(value, depth)
    writer = _WRITERS.get(type(value))
    if writer is None:
        writer = _writer_for_subclass(value)
    writer(state, value, depth)


def _writer_for_subclass(value):
    for kind in _WRITER_KINDS_IN_ORDER:
        if isinstance(value, kind):
            return _WRITERS[kind]
    raise TypeError(f"{type(value).__name__} has no JSON form.")


def _write_text(state: _WriteState, value, depth: int) -> None:
    state.append(value)


def _write_decimal(state: _WriteState, value, depth: int) -> None:
    state.append(value.text)


def _write_null(state: _WriteState, value, depth: int) -> None:
    state.append("null")


def _write_boolean(state: _WriteState, value, depth: int) -> None:
    state.append("true" if value else "false")


def _write_string(state: _WriteState, value, depth: int) -> None:
    state.append(escape_string(value, state.escaping))


def _write_integer(state: _WriteState, value, depth: int) -> None:
    state.append(str(int(value)))


def _write_float(state: _WriteState, value, depth: int) -> None:
    state.append(format_double(value))


def _write_object(state: _WriteState, value, depth: int) -> None:
    items = list(value.items()) if isinstance(value, dict) else list(value)
    append, escaping = state.append, state.escaping
    if not items:
        append("{}")
        return
    indentation = state.newline(depth + 1) if state.indented else ""
    colon = ": " if state.indented else ":"
    opening = "{"
    for key, child in items:
        append(opening + indentation + escape_string(key, escaping) + colon)
        _write(state, child, depth + 1)
        opening = ","
    append((state.newline(depth) if state.indented else "") + "}")


def _write_list(state: _WriteState, value, depth: int) -> None:
    append = state.append
    if not value:
        append("[]")
        return
    indentation = state.newline(depth + 1) if state.indented else ""
    opening = "["
    for child in value:
        append(opening + indentation)
        _write(state, child, depth + 1)
        opening = ","
    append((state.newline(depth) if state.indented else "") + "]")


_WRITERS = {
    str: _write_string, JsonNumber: _write_text, JsonRaw: _write_text, JsonDecimal: _write_decimal, bool: _write_boolean,
    type(None): _write_null, int: _write_integer, float: _write_float, dict: _write_object, JsonObject: _write_object,
    list: _write_list, tuple: _write_list,
}
