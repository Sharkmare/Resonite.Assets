from __future__ import annotations

from pathlib import Path

from .animations import Animation, TrackKind, create_track
from .binary import AssetFormatError, Reader, Writer
from .compression import AssetEncoding, read_payload, write_payload
from .values import ElementType

MAGIC = "AnimX"
VERSION = 1


def read_file(path: str | Path) -> Animation:
    return read(Path(path).read_bytes())


def read(data: bytes) -> Animation:
    header = Reader(data)
    if header.string() != MAGIC:
        raise AssetFormatError("Invalid AnimX header.")
    version = header.int32()
    if version > VERSION:
        raise AssetFormatError(f"AnimX version {version} is newer than the supported {VERSION}.")
    track_count = header.var_count()
    animation = Animation(global_duration=header.float32(), name=header.string())
    encoding = header.byte()

    body = Reader(read_payload(header, encoding))
    for _ in range(track_count):
        kind, element_type = _read_track_type(body, version)
        track = create_track(kind, element_type)
        track.node = body.string()
        track.property_name = body.string()
        track.read_frames(body, body.var_count())
        animation.tracks.append(track)
    return animation


def write_file(path: str | Path, animation: Animation, encoding: AssetEncoding = AssetEncoding.LZMA, *, lz4_not_engine_identical: bool = False) -> None:
    Path(path).write_bytes(to_bytes(animation, encoding, lz4_not_engine_identical=lz4_not_engine_identical))


def to_bytes(animation: Animation, encoding: AssetEncoding = AssetEncoding.LZMA, *, lz4_not_engine_identical: bool = False) -> bytes:
    if animation.global_duration < 0:
        raise ValueError("Global duration cannot be negative.")
    body = Writer()
    for track in animation.tracks:
        if track.kind == TrackKind.Bezier:
            raise NotImplementedError("AnimX has no Bezier track implementation.")
        body.byte(track.kind)
        body.byte(track.element_type)
        body.string(track.node)
        body.string(track.property_name)
        body.var_uint(track.frame_count)
        track.write_frames(body)

    output = Writer()
    output.string(MAGIC)
    output.int32(VERSION)
    output.var_uint(len(animation.tracks))
    output.float32(animation.global_duration)
    output.string(animation.name)
    output.byte(encoding)
    write_payload(output, body.getvalue(), encoding, lz4_not_engine_identical=lz4_not_engine_identical)
    return output.getvalue()


# Version 0 packed the kind into bit 0 (raw or curve) and the element type above it.
def _read_track_type(reader: Reader, version: int) -> tuple[TrackKind, ElementType]:
    if version == 0:
        packed = reader.byte()
        return (TrackKind.Curve if packed & 1 else TrackKind.Raw), ElementType.from_index(packed >> 1)
    kind = reader.byte()
    if kind not in TrackKind._value2member_map_:
        raise AssetFormatError(f"Track kind {kind} has no AnimX implementation.")
    return TrackKind(kind), ElementType.from_index(reader.byte())
