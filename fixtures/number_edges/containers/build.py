"""Writes the container, value and animation number edge inputs from raw bytes, with no library code."""
import gzip
import io
import struct
import tarfile
import zipfile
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


def bson(*elements: bytes) -> bytes:
    body = b"".join(elements)
    return struct.pack("<i", len(body) + 5) + body + b"\0"


def element(kind: int, key: str, payload: bytes) -> bytes:
    return bytes([kind]) + key.encode("ascii") + b"\0" + payload


def date_out_of_range() -> bytes:
    return bson(element(0x09, "when", struct.pack("<q", 2**62)))


def signalling_nan() -> bytes:
    return bson(element(0x01, "a", double(0x7FF0000000000001)))


def negative_version() -> bytes:
    return b"FrDT" + struct.pack("<i", -1) + bytes([1])


def lz4_unknown_flags() -> bytes:
    return bytes([4, 16, 16]) + bytes(16)


def lz4_impossible_chunk() -> bytes:
    return bytes([1, 0xFF, 0xFF, 0x03, 1, 0])


def lzma_short() -> bytes:
    return bytes([93, 0, 0, 32, 0]) + struct.pack("<qq", 16, 1000) + bytes(8)


def bad_octal() -> bytes:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w", format=tarfile.USTAR_FORMAT) as archive:
        member = tarfile.TarInfo("guid/pathname")
        member.size = 1
        archive.addfile(member, io.BytesIO(b"a"))
    data = bytearray(buffer.getvalue())
    data[124:136] = b"0000000009\0\0"
    data[148:156] = b"        "
    data[148:156] = f"{sum(data[:512]):06o}\0 ".encode("ascii")
    return gzip.compress(bytes(data), mtime=0)


def wrong_entry_size() -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as archive:
        archive.writestr(zipfile.ZipInfo("R-Main.record"), b'{"name":"x"}', zipfile.ZIP_DEFLATED)
    data = bytearray(buffer.getvalue())
    directory = data.index(b"PK\x01\x02")
    data[directory + 24:directory + 28] = struct.pack("<I", 4)
    return bytes(data)


def typed(text_of_value: str):
    return lambda: ('{"a":' + text_of_value + "}").encode("ascii")


def animation_track(frames: str):
    return lambda: ('{"name":"n","globalDuration":1,"tracks":[{"trackType":"Raw","valueType":"float",'
                    '"data":{"node":"n","property":"p","interval":1,"keyframes":[' + frames + "]}}]}").encode("ascii")


FILES = {
    "nan.animx": nan_animation,
    "date_out_of_range.bson": date_out_of_range,
    "signalling_nan.bson": signalling_nan,
    "negative_version.frdt": negative_version,
    "unknown_flags.lz4bson": lz4_unknown_flags,
    "impossible_chunk.lz4bson": lz4_impossible_chunk,
    "short.7zbson": lzma_short,
    "bad_octal.unitypackage": bad_octal,
    "wrong_entry_size.resonitepackage": wrong_entry_size,
    "double_overflow.json": typed('{"$double":"1e999"}'),
    "number_overflow.json": typed("[1, 1.7976931348623159e308]"),
    "slashed_date.json": typed('{"$date":"01/02/2026"}'),
    "latest_date.json": typed('[{"$date":"9999-12-31T23:59:59.9999999Z"},{"$date":"2026-01-01"},{"$date":"2026-01-01T10:30+01:00"}]'),
    "overflow.animj": animation_track("0.5, 1e999"),
}


def main() -> None:
    for name, make in FILES.items():
        (HERE / name).write_bytes(make())


if __name__ == "__main__":
    main()
