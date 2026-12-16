from decimal import Decimal

import numpy as np

from resonite_assets.jsontext import (_HTML_SENSITIVE, Escaping, JsonDecimal, JsonNumber, JsonObject, JsonRaw,
                                      _relaxed_keeps, _SHORT_ESCAPES, _unicode_escape, format_double, INDENT, NEWLINE)


def reference_escape_string(text: str, escaping: Escaping = Escaping.RELAXED) -> str:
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


def reference_dumps(value, indented: bool = True, escaping: Escaping = Escaping.RELAXED) -> str:
    parts: list[str] = []
    _reference_write(parts, value, 0, indented, escaping)
    return "".join(parts)


def _reference_write(parts: list[str], value, depth: int, indented: bool, escaping: Escaping) -> None:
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
        parts.append(reference_escape_string(value, escaping))
    elif isinstance(value, int):
        parts.append(str(int(value)))
    elif isinstance(value, float):
        parts.append(format_double(value))
    elif isinstance(value, (dict, JsonObject)):
        items = list(value.items()) if isinstance(value, dict) else list(value)
        _reference_write_container(parts, "{", "}", items, depth, indented, escaping, keyed=True)
    elif isinstance(value, (list, tuple)):
        _reference_write_container(parts, "[", "]", list(value), depth, indented, escaping, keyed=False)
    else:
        raise TypeError(f"{type(value).__name__} has no JSON form.")


def _reference_write_container(parts: list[str], opener: str, closer: str, items: list, depth: int, indented: bool,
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
            parts.append(reference_escape_string(key, escaping))
            parts.append(": " if indented else ":")
            _reference_write(parts, child, depth + 1, indented, escaping)
        else:
            _reference_write(parts, item, depth + 1, indented, escaping)
    if indented:
        parts.append(NEWLINE + INDENT * depth)
    parts.append(closer)


def reference_double_text(number: float) -> str:
    from resonite_assets.jsontext import _DOUBLE_POSITIONAL_DIGITS, _layout
    if not np.isfinite(number):
        raise ValueError(f"{number} cannot be written as a JSON number.")
    if number == 0:
        return "-0" if np.signbit(number) else "0"
    shortest = Decimal(repr(abs(float(number)))).normalize()
    digits = "".join(str(digit) for digit in shortest.as_tuple().digits)
    return ("-" if number < 0 else "") + _layout(digits, shortest.adjusted() + 1, _DOUBLE_POSITIONAL_DIGITS)
