from __future__ import annotations

import enum
import math
import struct
from dataclasses import dataclass
from typing import Any, Callable

from . import jsontext
from .binary import AssetFormatError, Float32Layout, Reader, Writer


# Index order of the Elements.Assets.AnimX table, since files store the index.
class ElementType(enum.IntEnum):
    BOOL = 0
    BOOL2 = enum.auto()
    BOOL3 = enum.auto()
    BOOL4 = enum.auto()
    BYTE = enum.auto()
    USHORT = enum.auto()
    UINT = enum.auto()
    ULONG = enum.auto()
    SBYTE = enum.auto()
    SHORT = enum.auto()
    INT = enum.auto()
    LONG = enum.auto()
    INT2 = enum.auto()
    INT3 = enum.auto()
    INT4 = enum.auto()
    UINT2 = enum.auto()
    UINT3 = enum.auto()
    UINT4 = enum.auto()
    LONG2 = enum.auto()
    LONG3 = enum.auto()
    LONG4 = enum.auto()
    FLOAT = enum.auto()
    FLOAT2 = enum.auto()
    FLOAT3 = enum.auto()
    FLOAT4 = enum.auto()
    FLOATQ = enum.auto()
    FLOAT2X2 = enum.auto()
    FLOAT3X3 = enum.auto()
    FLOAT4X4 = enum.auto()
    DOUBLE = enum.auto()
    DOUBLE2 = enum.auto()
    DOUBLE3 = enum.auto()
    DOUBLE4 = enum.auto()
    DOUBLEQ = enum.auto()
    DOUBLE2X2 = enum.auto()
    DOUBLE3X3 = enum.auto()
    DOUBLE4X4 = enum.auto()
    COLOR = enum.auto()
    COLOR32 = enum.auto()
    STRING = enum.auto()

    # Elements.Core GetNiceName: C# keyword aliases for primitives, the engine type name otherwise.
    @property
    def engine_name(self) -> str:
        return _ENGINE_NAMES[self]

    @classmethod
    def from_engine_name(cls, name: str) -> ElementType:
        try:
            return _BY_ENGINE_NAME[name]
        except KeyError:
            raise AssetFormatError(f"'{name}' is not an AnimX element type.") from None

    @classmethod
    def from_index(cls, index: int) -> ElementType:
        if not 0 <= index < len(cls):
            raise AssetFormatError(f"Element type index {index} is outside the AnimX table.")
        return cls(index)

    @property
    def codec(self) -> ValueCodec:
        return CODECS[self]

    # Matrices have no JSON constructor in Elements.Core, so an AnimJ file cannot carry them.
    @property
    def has_json_form(self) -> bool:
        return CODECS[self].has_json_form


_ENGINE_NAMES = {element: element.name.lower() for element in ElementType}
_ENGINE_NAMES[ElementType.FLOATQ] = "floatQ"
_ENGINE_NAMES[ElementType.DOUBLEQ] = "doubleQ"
_BY_ENGINE_NAME = {name: element for element, name in _ENGINE_NAMES.items()}


@dataclass(frozen=True)
class ValueCodec:
    read: Callable[[Reader], Any]
    write: Callable[[Writer, Any], None]
    from_json: Callable[[Any], Any]
    to_json: Callable[[Any], Any]
    default: Any
    has_json_form: bool = True


@dataclass(frozen=True)
class _Number:
    layout: str
    minimum: int | None = None
    maximum: int | None = None


_NUMBERS = {
    ElementType.BYTE: _Number("B", 0, 0xFF),
    ElementType.USHORT: _Number("H", 0, 0xFFFF),
    ElementType.UINT: _Number("I", 0, 0xFFFF_FFFF),
    ElementType.ULONG: _Number("Q", 0, 0xFFFF_FFFF_FFFF_FFFF),
    ElementType.SBYTE: _Number("b", -0x80, 0x7F),
    ElementType.SHORT: _Number("h", -0x8000, 0x7FFF),
    ElementType.INT: _Number("i", -0x8000_0000, 0x7FFF_FFFF),
    ElementType.LONG: _Number("q", -0x8000_0000_0000_0000, 0x7FFF_FFFF_FFFF_FFFF),
    ElementType.FLOAT: _Number("f"),
    ElementType.DOUBLE: _Number("d"),
}


def _number_codec(element: ElementType, number: _Number) -> ValueCodec:
    layout = Float32Layout(1) if number.layout == "f" else struct.Struct("<" + number.layout)
    if number.layout in ("f", "d"):
        name = "float" if number.layout == "f" else "double"
        read_text = jsontext.single if number.layout == "f" else jsontext.double
        format_text = jsontext.format_single if number.layout == "f" else jsontext.format_double

        def from_json(value):
            parsed = read_text(value)
            if not math.isfinite(parsed):
                raise AssetFormatError(f"{value} is not a finite {name}.")
            return parsed

        def to_json(value):
            if not math.isfinite(value):
                shown = "NaN" if math.isnan(value) else "Infinity" if value > 0 else "-Infinity"
                raise ValueError(f"{shown} cannot be written to AnimJ.")
            return format_text(value)
        default = 0.0
    else:
        def from_json(value, low=number.minimum, high=number.maximum, name=element.engine_name):
            jsontext.require_kind(value, jsontext.JsonNumber, "a number")
            if not value.is_integer_literal:
                raise AssetFormatError(f"{value} is not an integer.")
            if not low <= int(value) <= high:
                raise AssetFormatError(f"{value} does not fit {name}.")
            return int(value)
        to_json, default = int, 0
    return ValueCodec(lambda reader: reader.unpack(layout)[0], lambda writer, value: writer.pack(layout, value),
                      from_json, to_json, default)


def _read_string(reader: Reader) -> str:
    return reader.string()


def _string_from_json(value) -> str | None:
    return None if value is None else jsontext.require_kind(value, str, "a string")


def _bool_from_json(value) -> bool:
    return jsontext.require_kind(value, bool, "true or false")


_BOOL = ValueCodec(Reader.boolean, Writer.boolean, _bool_from_json, bool, False)
_STRING = ValueCodec(_read_string, Writer.string, _string_from_json, lambda value: value, None)

# BinaryWriterExtensions.WriteNullable writes a bool, then the string when it is not null.
def _read_nullable_string(reader: Reader) -> str | None:
    return reader.string() if reader.boolean() else None


def _write_nullable_string(writer: Writer, value: str | None) -> None:
    writer.boolean(value is not None)
    if value is not None:
        writer.string(value)


NULLABLE_STRING = ValueCodec(_read_nullable_string, _write_nullable_string, _string_from_json, lambda value: value, None)


@dataclass(frozen=True)
class _Composite:
    component: ElementType
    names: tuple[str, ...]
    has_json_form: bool = True


def _matrix_names(size: int) -> tuple[str, ...]:
    return tuple(f"m{index // size}{index % size}" for index in range(size * size))


_XY, _XYZ, _XYZW, _RGBA = ("x", "y"), ("x", "y", "z"), ("x", "y", "z", "w"), ("r", "g", "b", "a")

_COMPOSITES = {
    ElementType.BOOL2: _Composite(ElementType.BOOL, _XY),
    ElementType.BOOL3: _Composite(ElementType.BOOL, _XYZ),
    ElementType.BOOL4: _Composite(ElementType.BOOL, _XYZW),
    ElementType.INT2: _Composite(ElementType.INT, _XY),
    ElementType.INT3: _Composite(ElementType.INT, _XYZ),
    ElementType.INT4: _Composite(ElementType.INT, _XYZW),
    ElementType.UINT2: _Composite(ElementType.UINT, _XY),
    ElementType.UINT3: _Composite(ElementType.UINT, _XYZ),
    ElementType.UINT4: _Composite(ElementType.UINT, _XYZW),
    ElementType.LONG2: _Composite(ElementType.LONG, _XY),
    ElementType.LONG3: _Composite(ElementType.LONG, _XYZ),
    ElementType.LONG4: _Composite(ElementType.LONG, _XYZW),
    ElementType.FLOAT2: _Composite(ElementType.FLOAT, _XY),
    ElementType.FLOAT3: _Composite(ElementType.FLOAT, _XYZ),
    ElementType.FLOAT4: _Composite(ElementType.FLOAT, _XYZW),
    ElementType.FLOATQ: _Composite(ElementType.FLOAT, _XYZW),
    ElementType.FLOAT2X2: _Composite(ElementType.FLOAT, _matrix_names(2), has_json_form=False),
    ElementType.FLOAT3X3: _Composite(ElementType.FLOAT, _matrix_names(3), has_json_form=False),
    ElementType.FLOAT4X4: _Composite(ElementType.FLOAT, _matrix_names(4), has_json_form=False),
    ElementType.DOUBLE2: _Composite(ElementType.DOUBLE, _XY),
    ElementType.DOUBLE3: _Composite(ElementType.DOUBLE, _XYZ),
    ElementType.DOUBLE4: _Composite(ElementType.DOUBLE, _XYZW),
    ElementType.DOUBLEQ: _Composite(ElementType.DOUBLE, _XYZW),
    ElementType.DOUBLE2X2: _Composite(ElementType.DOUBLE, _matrix_names(2), has_json_form=False),
    ElementType.DOUBLE3X3: _Composite(ElementType.DOUBLE, _matrix_names(3), has_json_form=False),
    ElementType.DOUBLE4X4: _Composite(ElementType.DOUBLE, _matrix_names(4), has_json_form=False),
    ElementType.COLOR: _Composite(ElementType.FLOAT, _RGBA),
    ElementType.COLOR32: _Composite(ElementType.BYTE, _RGBA),
}


def _composite_codec(element: ElementType, composite: _Composite, component: ValueCodec) -> ValueCodec:
    count = len(composite.names)
    default = (component.default,) * count
    # The color and color32 JSON constructors default a missing alpha to opaque.
    opaque_alpha = {ElementType.COLOR: 1.0, ElementType.COLOR32: 0xFF}.get(element)

    if composite.component == ElementType.BOOL:
        def read(reader: Reader) -> tuple:
            flags = reader.byte()
            return tuple(bool(flags >> index & 1) for index in range(count))

        def write(writer: Writer, value: tuple) -> None:
            writer.byte(sum(1 << index for index, flag in enumerate(value) if flag))
    else:
        letter = _NUMBERS[composite.component].layout
        layout = Float32Layout(count) if letter == "f" else struct.Struct("<" + letter * count)

        def read(reader: Reader) -> tuple:
            return reader.unpack(layout)

        def write(writer: Writer, value: tuple) -> None:
            writer.pack(layout, *value)

    def require_json_form() -> None:
        if not composite.has_json_form:
            raise AssetFormatError(f"{element.engine_name} has no JSON form the engine can read.")

    def from_json(value) -> tuple:
        require_json_form()
        jsontext.require_kind(value, jsontext.JsonObject, "an object")
        parts = []
        for index, name in enumerate(composite.names):
            if name in value:
                try:
                    parts.append(component.from_json(value.get(name)))
                except AssetFormatError as error:
                    raise AssetFormatError(f"{name}: {error}") from error
            elif opaque_alpha is not None and index == count - 1:
                parts.append(opaque_alpha)
            else:
                parts.append(component.default)
        return tuple(parts)

    def to_json(value: tuple) -> dict:
        require_json_form()
        return {name: component.to_json(part) for name, part in zip(composite.names, value)}

    return ValueCodec(read, write, from_json, to_json, default, composite.has_json_form)


def _build_codecs() -> dict[ElementType, ValueCodec]:
    codecs = {ElementType.BOOL: _BOOL, ElementType.STRING: _STRING}
    codecs.update({element: _number_codec(element, number) for element, number in _NUMBERS.items()})
    for element, composite in _COMPOSITES.items():
        codecs[element] = _composite_codec(element, composite, codecs[composite.component])
    return codecs


CODECS = _build_codecs()

FLOAT4X4_IDENTITY = (1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0)
FLOATQ_IDENTITY = (0.0, 0.0, 0.0, 1.0)
