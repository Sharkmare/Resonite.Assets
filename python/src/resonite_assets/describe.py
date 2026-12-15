# Follows the .NET tool line for line so the two outputs can be compared.
from __future__ import annotations

import math
from typing import TextIO

from . import packages
from .animations import FLOAT_MAX, Animation
from .jsontext import single_text
from .meshes import Mesh


# float.ToString(): the round-trip text, and Infinity, -Infinity or NaN where there is no number to write.
def _seconds_text(seconds: float) -> str:
    if math.isnan(seconds):
        return "NaN"
    if math.isinf(seconds):
        return "Infinity" if seconds > 0 else "-Infinity"
    return single_text(seconds)


def describe_mesh(mesh: Mesh, output: TextIO) -> None:
    attributes = ["positions"]
    for present, name in ((mesh.normals is not None, "normals"), (mesh.tangents is not None, "tangents"),
                          (mesh.colors is not None, "colors"), (mesh.has_bone_bindings, "bone bindings")):
        if present:
            attributes.append(name)
    uv_text = ", ".join(str(channel.dimension) for channel in mesh.uv_channels) or "none"
    output.write(f"mesh: {mesh.vertex_count} vertices, colour profile {mesh.color_profile.name}\n")
    output.write(f"  attributes: {', '.join(attributes)}\n")
    output.write(f"  uv channels: {uv_text}\n")
    for index, submesh in enumerate(mesh.submeshes):
        if submesh is None:
            output.write(f"  submesh {index}: empty\n")
        else:
            output.write(f"  submesh {index}: {submesh.element_count} {submesh.topology.name.lower()}\n")
    output.write(f"  bones: {len(mesh.bones)}\n")
    for shape in mesh.blend_shapes:
        storage = shape.storage.name.lower() if hasattr(shape.storage, "name") else str(shape.storage)
        output.write(f"  blendshape {shape.name}: {storage}, {len(shape.frames)} frames\n")


def describe_animation(animation: Animation, output: TextIO) -> None:
    duration = "unset" if animation.global_duration == FLOAT_MAX else f"{_seconds_text(animation.global_duration)}s"
    output.write(f"animation '{animation.name}': {len(animation.tracks)} tracks, global duration {duration}\n")
    for track in animation.tracks:
        output.write(f"  {track.kind.name.lower()} {track.element_type.engine_name} {track.node}.{track.property_name}: "
                     f"{track.frame_count} frames, {_seconds_text(track.duration)}s\n")


# Walks with its own stack, so a tree as deep as BSON allows is described without recursion.
def _count_nodes(root, counts: dict) -> None:
    pending = [(root, 1)]
    while pending:
        node, depth = pending.pop()
        counts["depth"] = max(counts["depth"], depth)
        if isinstance(node, dict):
            counts["dictionaries"] += 1
            pending.extend((child, depth + 1) for child in node.values())
        elif isinstance(node, list):
            counts["lists"] += 1
            pending.extend((child, depth + 1) for child in node)
        else:
            counts["values"] += 1


def describe_data_tree(tree: dict, output: TextIO) -> None:
    counts = {"dictionaries": 0, "lists": 0, "values": 0, "depth": 0}
    _count_nodes(tree, counts)
    output.write(f"data tree: {counts['dictionaries']} dictionaries, {counts['lists']} lists, "
                 f"{counts['values']} values, depth {counts['depth']}\n")
    output.write(f"  top level: {', '.join(tree)}\n")


def describe_package(package: packages.ResonitePackage, output: TextIO) -> None:
    output.write(f"package: {len(package.record_ids)} records, {len(package.asset_signatures)} assets, "
                 f"{len(package.metadata_signatures)} metadata, {len(package.variant_signatures)} assets with variants\n")
    for record_id in package.record_ids:
        name = package.read_record(record_id).get("name")
        output.write(f"  record {record_id}: {'' if name is None else name}\n")
    if packages.MAIN_RECORD_ID in package.record_ids:
        output.write(f"  main tree: asset {package.main_asset_signature()}\n")
        describe_data_tree(package.read_main_tree(), output)
