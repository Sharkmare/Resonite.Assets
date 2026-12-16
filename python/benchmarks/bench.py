from __future__ import annotations

import argparse
import json
import statistics
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from resonite_assets import animx, datatrees, meshes  # noqa: E402
from resonite_assets.animations import Animation, CurveTrack, KeyframeInterpolation  # noqa: E402
from resonite_assets.compression import AssetEncoding  # noqa: E402
from resonite_assets.datatrees import DataTreeCompression  # noqa: E402
from resonite_assets.values import FLOAT4X4_IDENTITY, ElementType  # noqa: E402

MESH_SIDE = 256
ANIMATION_TRACKS = 64
KEYS_PER_TRACK = 1024
TREE_SLOTS = 4096
BONE_COUNT = 4
FRAMES_PER_SECOND = 30


def grid_mesh(side: int) -> meshes.Mesh:
    step = np.float32(1) / np.float32(side - 1)
    rows, columns = np.meshgrid(np.arange(side, dtype=np.float32), np.arange(side, dtype=np.float32), indexing="ij")
    u = (columns * step).reshape(-1)
    v = (rows * step).reshape(-1)
    vertex_count = side * side
    zeros = np.zeros(vertex_count, np.float32)
    mesh = meshes.Mesh(
        positions=np.stack([u, zeros, v], axis=1),
        normals=np.tile(np.float32([0, 1, 0]), (vertex_count, 1)),
        tangents=np.tile(np.float32([1, 0, 0, 1]), (vertex_count, 1)),
        bone_indices=np.stack([np.arange(vertex_count, dtype=np.int32) % BONE_COUNT] + [np.zeros(vertex_count, np.int32)] * 3, axis=1),
        bone_weights=np.tile(np.float32([1, 0, 0, 0]), (vertex_count, 1)),
    )
    mesh.uv_channels.append(meshes.UvChannel(2, np.stack([u, v], axis=1).reshape(-1)))
    corners = (np.arange(side - 1)[:, None] * side + np.arange(side - 1)[None, :]).reshape(-1).astype(np.int32)
    triangles = np.stack([corners, corners + side, corners + 1, corners + 1, corners + side, corners + side + 1], axis=1)
    mesh.submeshes.append(meshes.Submesh(meshes.SubmeshTopology.Triangles, triangles.reshape(-1)))
    mesh.bones.extend(meshes.Bone(f"Bone {bone}", FLOAT4X4_IDENTITY) for bone in range(BONE_COUNT))
    lift = meshes.BlendShape("Lift")
    lift.frames.append(meshes.BlendShapeFrame(1.0, np.stack([zeros, u * v, zeros], axis=1)))
    mesh.blend_shapes.append(lift)
    return mesh


def curve_animation(track_count: int, keys_per_track: int) -> Animation:
    animation = Animation(name="Benchmark")
    for track_index in range(track_count):
        curve = CurveTrack(ElementType.FLOAT3, f"Node {track_index}", "Position")
        for key in range(keys_per_track):
            time_seconds = float(np.float32(key) / np.float32(FRAMES_PER_SECOND))
            curve.insert(time_seconds, (float(track_index), float(key), float(track_index + key)), KeyframeInterpolation.Linear)
        animation.tracks.append(curve)
    return animation


def slot_tree(slot_count: int) -> dict:
    slots = [{
        "ID": f"ID{slot:08X}",
        "Name": f"Slot {slot}",
        "Persistent": slot % 2 == 0,
        "Order": slot,
        "Position": [float(slot), 0.5, -slot / 2.0],
    } for slot in range(slot_count)]
    return {"VersionNumber": "2026.12.15.39", "Slots": slots}


WARMUP_RUNS = 3
MINIMUM_RUNS = 10
MINIMUM_SECONDS = 2.0


def time_seconds(action) -> tuple[float, float]:
    """Median and fastest run after the warm-up, matching the other two runners."""
    for _ in range(WARMUP_RUNS):
        action()
    samples = []
    started = time.perf_counter()
    while len(samples) < MINIMUM_RUNS or time.perf_counter() - started < MINIMUM_SECONDS:
        run_started = time.perf_counter()
        action()
        samples.append(time.perf_counter() - run_started)
    return statistics.median(samples), min(samples)


def benchmark_cases(mesh, animation, tree):
    for encoding in AssetEncoding:
        stored = meshes.to_bytes(mesh, encoding)
        yield f"MeshX {encoding.name.lower()}", len(stored), lambda encoding=encoding: meshes.to_bytes(mesh, encoding), lambda stored=stored: meshes.read(stored)
    for encoding in AssetEncoding:
        stored = animx.to_bytes(animation, encoding)
        yield f"AnimX {encoding.name.lower()}", len(stored), lambda encoding=encoding: animx.to_bytes(animation, encoding), lambda stored=stored: animx.read(stored)
    bson = datatrees.bson_write(tree)
    yield "BSON", len(bson), lambda: datatrees.bson_write(tree), lambda: datatrees.bson_read(bson)
    for compression in list(DataTreeCompression)[1:]:
        stored = datatrees.to_bytes(tree, compression)
        yield f"Data tree {compression.name.lower()}", len(stored), lambda compression=compression: datatrees.to_bytes(tree, compression), lambda stored=stored: datatrees.read(stored)
    typed_json = datatrees.json_dumps(tree)
    yield "Typed JSON indented", len(typed_json.encode("utf-8")), lambda: datatrees.json_dumps(tree), lambda: datatrees.json_loads(typed_json)
    compact_json = datatrees.json_dumps(tree, indented=False)
    yield "Typed JSON compact", len(compact_json.encode("utf-8")), lambda: datatrees.json_dumps(tree, indented=False), lambda: datatrees.json_loads(compact_json)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--only", default="", help="run only cases whose name contains this text")
    parser.add_argument("--mesh-side", type=int, default=MESH_SIDE)
    parser.add_argument("--tracks", type=int, default=ANIMATION_TRACKS)
    parser.add_argument("--keys", type=int, default=KEYS_PER_TRACK)
    parser.add_argument("--slots", type=int, default=TREE_SLOTS)
    parser.add_argument("--json", type=Path, help="also write the results here")
    arguments = parser.parse_args()

    started = time.perf_counter()
    mesh = grid_mesh(arguments.mesh_side)
    animation = curve_animation(arguments.tracks, arguments.keys)
    tree = slot_tree(arguments.slots)
    print(f"inputs built in {time.perf_counter() - started:.2f} s")

    results = []
    print(f"{'case':<20} {'bytes':>10} {'write median ms':>16} {'fastest':>9} {'read median ms':>15} {'fastest':>9}")
    for name, size, write, read in benchmark_cases(mesh, animation, tree):
        if arguments.only.lower() not in name.lower():
            continue
        write_median, write_fastest = (seconds * 1000 for seconds in time_seconds(write))
        read_median, read_fastest = (seconds * 1000 for seconds in time_seconds(read))
        results.append({"case": name, "bytes": size, "write_ms": round(write_median, 3), "write_fastest_ms": round(write_fastest, 3),
                        "read_ms": round(read_median, 3), "read_fastest_ms": round(read_fastest, 3)})
        print(f"{name:<20} {size:>10} {write_median:>16.2f} {write_fastest:>9.2f} {read_median:>15.2f} {read_fastest:>9.2f}")
    if arguments.json:
        arguments.json.write_text(json.dumps(results, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
