"""Writes the container, value and animation number edge inputs from raw bytes, with no library code."""
import struct
from pathlib import Path

HERE = Path(__file__).resolve().parent


def single(bits: int) -> bytes:
    return struct.pack("<I", bits)


def double(bits: int) -> bytes:
    return struct.pack("<Q", bits)


def text(value: str) -> bytes:
    return bytes([len(value)]) + value.encode("ascii")


def nan_animation() -> bytes:
    one, two, three = (struct.pack("<f", value) for value in (1.0, 2.0, 3.0))
    header = text("AnimX") + struct.pack("<i", 1) + bytes([3]) + single(0x7FC00003) + text("nan") + bytes([0])
    raw = bytes([0, 21]) + text("n") + text("raw") + bytes([3]) + single(0x7FC00001) + struct.pack("<f", 0.5) + single(0x7F800001) + single(0xFFC00000)
    discrete = (bytes([1, 23]) + text("n") + text("discrete") + bytes([2])
                + single(0x7FC00002) + one + two + three
                + one + single(0x7FA00000) + single(0x80000000) + single(0x7F800000))
    curve = (bytes([2, 29]) + text("n") + text("curve") + bytes([3, 0, 1])
             + struct.pack("<d", 2.0) + single(0x7FC00004)
             + double(0x7FF0000000000001) + one
             + struct.pack("<d", 3.0) + two)
    return header + raw + discrete + curve


FILES = {"nan.animx": nan_animation}


def main() -> None:
    for name, make in FILES.items():
        (HERE / name).write_bytes(make())


if __name__ == "__main__":
    main()
