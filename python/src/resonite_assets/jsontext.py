from __future__ import annotations

import enum
import json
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
    if not np.isfinite(number):
        raise ValueError(f"{number} cannot be written as a JSON number.")
    if number == 0:
        return "-0" if np.signbit(number) else "0"
    # repr is the shortest round-trip text with ties read as round-half-even, the same choice .NET makes.
    shortest = Decimal(repr(abs(float(number)))).normalize()
    digits = "".join(str(digit) for digit in shortest.as_tuple().digits)
    return ("-" if number < 0 else "") + _layout(digits, shortest.adjusted() + 1, _DOUBLE_POSITIONAL_DIGITS)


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


def escape_string(text: str, escaping: Escaping = Escaping.RELAXED) -> str:
    parts = ['"']
    for character in text:
        code = ord(character)
        if character == "\\":
            parts.append("\\\\")
        elif character in _SHORT_ESCAPES:
            parts.append(_SHORT_ESCAPES[character])
        elif escaping == Escaping.RELAXED:
            if character == '"':
                parts.append('\\"')
            elif code <= 0xFFFF and _relaxed_keeps(character):
                parts.append(character)
            else:
                parts.append(_unicode_escape(code))
        elif 0x20 <= code < 0x7F and character not in _HTML_SENSITIVE:
            parts.append(character)
        else:
            parts.append(_unicode_escape(code))
    parts.append('"')
    return "".join(parts)


def dumps(value, indented: bool = True, escaping: Escaping = Escaping.RELAXED) -> str:
    parts: list[str] = []
    _write(parts, value, 0, indented, escaping)
    return "".join(parts)


def _write(parts: list[str], value, depth: int, indented: bool, escaping: Escaping) -> None:
    if isinstance(value, (JsonRaw, JsonNumber)):
        parts.append(value)
    elif isinstance(value, JsonDecimal):
        parts.append(value.text)
    elif value is None:
        parts.append("null")
    elif value is True:
        parts.append("true")
    elif value is False:
        parts.append("false")
    elif isinstance(value, str):
        parts.append(escape_string(value, escaping))
    elif isinstance(value, int):
        parts.append(str(int(value)))
    elif isinstance(value, float):
        parts.append(format_double(value))
    elif isinstance(value, (dict, JsonObject)):
        items = list(value.items()) if isinstance(value, dict) else list(value)
        _write_container(parts, "{", "}", items, depth, indented, escaping, keyed=True)
    elif isinstance(value, (list, tuple)):
        _write_container(parts, "[", "]", list(value), depth, indented, escaping, keyed=False)
    else:
        raise TypeError(f"{type(value).__name__} has no JSON form.")


def _write_container(parts: list[str], opener: str, closer: str, items: list, depth: int, indented: bool,
                     escaping: Escaping, keyed: bool) -> None:
    parts.append(opener)
    if not items:
        parts.append(closer)
        return
    for index, item in enumerate(items):
        if index:
            parts.append(",")
        if indented:
            parts.append(NEWLINE + INDENT * (depth + 1))
        if keyed:
            key, child = item
            parts.append(escape_string(key, escaping))
            parts.append(": " if indented else ":")
            _write(parts, child, depth + 1, indented, escaping)
        else:
            _write(parts, item, depth + 1, indented, escaping)
    if indented:
        parts.append(NEWLINE + INDENT * depth)
    parts.append(closer)
