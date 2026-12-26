from __future__ import annotations

import os
import struct
import uuid
from pathlib import Path

import numpy as np

INT32_MAX = 0x7FFF_FFFF
UINT64_MASK = 0xFFFF_FFFF_FFFF_FFFF
# BinaryReader.Read7BitEncodedInt stops after five bytes, which any string length fits in.
STRING_LENGTH_MAX_BYTES = 5


# The smallest magnitude float32 rounds up to infinity.
_FLOAT32_OVERFLOW = float.fromhex("0x1.ffffffp+127")


def overflows_float32(value: float) -> bool:
    return _FLOAT32_OVERFLOW <= abs(value) < float("inf")


# Spells a number the same way in every language's refusal messages.
def loses_its_size(value: float) -> bool:
    with np.errstate(under="ignore"):
        return overflows_float32(value) or (value != 0 and np.float32(value) == 0)


def number_words(value: float) -> str:
    if value != value:
        return "NaN"
    if value in (float("inf"), float("-inf")):
        return "infinity" if value > 0 else "-infinity"
    return repr(float(value))


class AssetFormatError(ValueError):
    pass


# Python's float conversion quiets a signalling NaN, so NaN float32 values are moved by their bits.
class Float32Layout:
    def __init__(self, count: int) -> None:
        self.floats = struct.Struct(f"<{count}f")
        self.size = self.floats.size

    def unpack_from(self, data, offset: int = 0) -> tuple:
        values = self.floats.unpack_from(data, offset)
        if all(value == value for value in values):
            return values
        return tuple(value if value == value else _widen_nan(data, offset + 4 * index) for index, value in enumerate(values))

    def pack(self, *values) -> bytes:
        packed = self.floats.pack(*values)
        if all(value == value for value in values):
            return packed
        packed = bytearray(packed)
        for index, value in enumerate(values):
            if value != value:
                packed[4 * index:4 * index + 4] = _narrow_nan(value)
        return bytes(packed)


def _widen_nan(data, offset: int) -> float:
    bits = int.from_bytes(data[offset:offset + 4], "little")
    wide = (bits >> 31) << 63 | 0x7FF << 52 | (bits & 0x7F_FFFF) << 29
    return struct.unpack("<d", wide.to_bytes(8, "little"))[0]


def _narrow_nan(value) -> bytes:
    if isinstance(value, np.float32):
        return value.tobytes()
    bits = int.from_bytes(struct.pack("<d", value), "little")
    mantissa = (bits >> 29) & 0x7F_FFFF or 0x40_0000
    return ((bits >> 63) << 31 | 0x7F80_0000 | mantissa).to_bytes(4, "little")


class Reader:
    def __init__(self, data: bytes | bytearray | memoryview, position: int = 0) -> None:
        self.data = data if isinstance(data, bytes) else bytes(data)
        self.position = position

    @property
    def remaining(self) -> int:
        return len(self.data) - self.position

    def take(self, count: int) -> bytes:
        if count < 0 or self.position + count > len(self.data):
            raise AssetFormatError("Unable to read beyond the end of the stream.")
        start = self.position
        self.position += count
        return bytes(self.data[start:self.position])

    def rest(self) -> bytes:
        return self.take(self.remaining)

    def unpack(self, layout: struct.Struct) -> tuple:
        if self.position + layout.size > len(self.data):
            raise AssetFormatError("Unable to read beyond the end of the stream.")
        values = layout.unpack_from(self.data, self.position)
        self.position += layout.size
        return values

    def byte(self) -> int:
        return self.take(1)[0]

    def boolean(self) -> bool:
        return self.byte() != 0

    def int32(self) -> int:
        return self.unpack(INT32)[0]

    def uint32(self) -> int:
        return self.unpack(UINT32)[0]

    def int64(self) -> int:
        return self.unpack(INT64)[0]

    def float32(self) -> float:
        return self.unpack(FLOAT32)[0]

    def var_uint(self, max_bytes: int = 10) -> int:
        start = self.position
        value = 0
        shift = 0
        for _ in range(max_bytes):
            if self.position >= len(self.data):
                raise AssetFormatError("Unable to read beyond the end of the stream.")
            current = self.data[self.position]
            self.position += 1
            if shift == 63 and current > 1:
                raise AssetFormatError(f"7-bit encoded integer at byte {start} is longer than 64 bits: its tenth byte is 0x{current:02X}.")
            value |= (current & 0x7F) << shift
            shift += 7
            if not current & 0x80:
                return value
        raise AssetFormatError("7-bit encoded integer is longer than 64 bits.")

    def var_count(self) -> int:
        start = self.position
        value = self.var_uint()
        if value > INT32_MAX:
            raise AssetFormatError(f"Count {value} at byte {start} does not fit a 32-bit index.")
        return value

    # The engine writes (ulong)value, so -1 is a ten-byte varint that (int) truncates back.
    def var_int32(self) -> int:
        start = self.position
        value = self.var_uint()
        if INT32_MAX < value < UINT64_MASK - INT32_MAX:
            raise AssetFormatError(f"7-bit encoded integer {value} at byte {start} does not fit a signed 32-bit integer.")
        return to_int32(value)

    # BinaryReader.ReadString: invalid UTF-8 decodes to U+FFFD, as .NET's decoder does.
    def string(self) -> str:
        length = self.var_uint(STRING_LENGTH_MAX_BYTES)
        if length > INT32_MAX:
            raise AssetFormatError("String length is out of range.")
        return self.take(length).decode("utf-8", errors="replace")

    def array(self, dtype: np.dtype | str, count: int, columns: int = 1) -> np.ndarray:
        dtype = np.dtype(dtype).newbyteorder("<")
        raw = self.take(dtype.itemsize * count * columns)
        values = np.frombuffer(raw, dtype=dtype).astype(dtype.newbyteorder("="))
        return values.reshape(count, columns) if columns > 1 else values


class Writer:
    def __init__(self) -> None:
        self.buffer = bytearray()

    def getvalue(self) -> bytes:
        return bytes(self.buffer)

    def raw(self, data: bytes | bytearray | memoryview) -> None:
        self.buffer += data

    def pack(self, layout: struct.Struct, *values) -> None:
        self.buffer += layout.pack(*values)

    def byte(self, value: int) -> None:
        self.buffer.append(value & 0xFF)

    def boolean(self, value: bool) -> None:
        self.buffer.append(1 if value else 0)

    def int32(self, value: int) -> None:
        self.pack(INT32, value)

    def uint32(self, value: int) -> None:
        self.pack(UINT32, value)

    def int64(self, value: int) -> None:
        self.pack(INT64, value)

    def float32(self, value: float) -> None:
        self.pack(FLOAT32, value)

    def var_uint(self, value: int) -> None:
        value &= UINT64_MASK
        while True:
            current = value & 0x7F
            value >>= 7
            if value:
                self.buffer.append(current | 0x80)
            else:
                self.buffer.append(current)
                return

    def var_int32(self, value: int) -> None:
        self.var_uint(value & UINT64_MASK)

    def string(self, text: str) -> None:
        if text is None:
            raise ValueError("A null string cannot be stored; BinaryWriter refuses it in the engine too.")
        encoded = text.encode("utf-8")
        self.var_uint(len(encoded))
        self.buffer += encoded

    def array(self, values: np.ndarray, dtype: np.dtype | str) -> None:
        self.buffer += np.ascontiguousarray(values, dtype=np.dtype(dtype).newbyteorder("<")).tobytes()


def to_int32(value: int) -> int:
    value &= 0xFFFF_FFFF
    return value - (1 << 32) if value & 0x8000_0000 else value


def to_int16(value: int) -> int:
    return ((value + 0x8000) & 0xFFFF) - 0x8000


def to_float32(value: float) -> float:
    return float(np.float32(value)) if value == value else value


def divide_up(value: int, divisor: int) -> int:
    return (value + divisor - 1) // divisor


def pack_flags(*flags: bool) -> int:
    packed = 0
    for index, flag in enumerate(flags):
        if flag:
            packed |= 1 << index
    return packed


def unpack_flags(packed: int, count: int) -> list[bool]:
    return [bool(packed >> index & 1) for index in range(count)]


INT32 = struct.Struct("<i")
UINT32 = struct.Struct("<I")
INT64 = struct.Struct("<q")
FLOAT32 = Float32Layout(1)


def write_whole(target: str | Path, write) -> None:
    target = Path(target)
    staged = target.resolve().parent / f".{uuid.uuid4().hex}{target.suffix}"
    try:
        write(staged)
        os.replace(staged, target)
    finally:
        staged.unlink(missing_ok=True)
