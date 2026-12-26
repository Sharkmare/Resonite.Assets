from __future__ import annotations

from dataclasses import dataclass
from typing import Sequence

import numpy as np

from ..binary import INT32_MAX, AssetFormatError
from ..meshes import (Bone, BlendShape, BlendShapeFrame, BlendShapeStorage, ColorProfile, Mesh, SparseRange, Submesh,
                      SubmeshTopology, UvChannel)
from .mesh import INT32_MIN, number, whole, UnityMesh, UnityMeshChannel, UnityMeshShapeVertex, UnityMeshVector

TRIANGLES_TOPOLOGY = 0
POINTS_TOPOLOGY = 5
MAXIMUM_UV_CHANNELS = 8
FULL_WEIGHTS_PER_UNIT = 100.0
BONE_SLOTS = 4
_UINT32_MAX = 0xFFFF_FFFF


@dataclass(frozen=True)
class UnityMeshOptions:
    """One name per bind pose, in bind pose order, since a Unity mesh keeps only hashes of its bone names."""
    bone_names: Sequence[str] | None = None
    vertex_colour_profile: ColorProfile = ColorProfile.Linear


def convert(unity_mesh: UnityMesh, options: UnityMeshOptions | None = None) -> Mesh:
    """A Unity mesh as the library Mesh, refusing by name what the library cannot hold."""
    options = options or UnityMeshOptions()
    if options.vertex_colour_profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {options.vertex_colour_profile.name}.")
    where = f"Unity mesh '{unity_mesh.name}'"
    channels = {channel.name: channel for channel in unity_mesh.channels}
    if "position" not in channels:
        raise AssetFormatError(f"{where} has no position channel.")
    mesh = Mesh(positions=_rows(channels["position"], 3, where), color_profile=options.vertex_colour_profile)
    if "normal" in channels:
        mesh.normals = _rows(channels["normal"], 3, where)
    if "tangent" in channels:
        mesh.tangents = _rows(channels["tangent"], 4, where)
    if "color" in channels:
        mesh.colors = _rows(channels["color"], 4, where)
    _add_uv_channels(mesh, channels, where)
    _add_bones(mesh, unity_mesh, channels, options, where)
    _add_submeshes(mesh, unity_mesh, where)
    _add_blend_shapes(mesh, unity_mesh, where)
    mesh.validate()
    return mesh


def _rows(channel: UnityMeshChannel, dimension: int, where: str) -> np.ndarray:
    if channel.dimension != dimension:
        raise AssetFormatError(f"{where}: the {channel.name} channel has dimension {channel.dimension}, expected {dimension}.")
    return np.array(channel.values, np.float32).reshape(-1, dimension)


def _add_uv_channels(mesh: Mesh, channels: dict, where: str) -> None:
    present = [slot for slot in range(MAXIMUM_UV_CHANNELS) if f"uv{slot}" in channels]
    for slot in range(present[-1] + 1 if present else 0):
        uv = channels.get(f"uv{slot}")
        if uv is None:
            mesh.uv_channels.append(UvChannel(0))
            continue
        if not 2 <= uv.dimension <= 4:
            raise AssetFormatError(f"{where}: the uv{slot} channel has dimension {uv.dimension}, and only 2 to 4 are stored.")
        mesh.uv_channels.append(UvChannel(uv.dimension, np.array(uv.values, np.float32)))


def _add_bones(mesh: Mesh, unity_mesh: UnityMesh, channels: dict, options: UnityMeshOptions, where: str) -> None:
    bind_pose_count = len(unity_mesh.bind_poses)
    names = options.bone_names
    if bind_pose_count == 0 and names:
        raise AssetFormatError(f"{where} has no bind poses, but {len(names)} bone names were given.")
    if bind_pose_count:
        if names is None:
            raise AssetFormatError(f"{where} has {bind_pose_count} bind poses and keeps only hashes of its bone names, so the bone names are needed.")
        if len(names) != bind_pose_count:
            raise AssetFormatError(f"{where} has {bind_pose_count} bind poses, but {len(names)} bone names were given.")
        for bone, (name, pose) in enumerate(zip(names, unity_mesh.bind_poses)):
            mesh.bones.append(Bone(name, tuple(float(np.float32(number(value, f"{where}: m_BindPose[{bone}].e{entry // 4}{entry % 4}")))
                                               for entry, value in enumerate(pose))))
    has_weights, has_indices = "blend_weight" in channels, "blend_indices" in channels
    if has_weights != has_indices:
        raise AssetFormatError(f"{where} has only one of the blend_weight and blend_indices channels.")
    if not has_weights:
        return
    weights, indices = channels["blend_weight"], channels["blend_indices"]
    if weights.dimension != BONE_SLOTS or indices.dimension != BONE_SLOTS:
        raise AssetFormatError(f"{where}: the blend_weight and blend_indices channels need dimension 4, not {weights.dimension} and {indices.dimension}.")
    raw = np.array(indices.values, np.float64).reshape(-1, BONE_SLOTS)
    for vertex, row in enumerate(raw):
        for value in row:
            if value != np.floor(value) or value < 0 or value >= bind_pose_count:
                raise AssetFormatError(f"{where}: vertex {vertex} names bone {value:g}, but the mesh has {bind_pose_count} bind poses.")
    mesh.bone_indices = raw.astype(np.int32)
    mesh.bone_weights = np.array(weights.values, np.float32).reshape(-1, BONE_SLOTS)


def _add_submeshes(mesh: Mesh, unity_mesh: UnityMesh, where: str) -> None:
    width = 2 if unity_mesh.index_format == 0 else 4
    for position, sub_mesh in enumerate(unity_mesh.sub_meshes):
        sub_where = f"{where}: m_SubMeshes[{position}]"
        topology_number = whole(sub_mesh.topology, f"{sub_where}.topology")
        if topology_number == TRIANGLES_TOPOLOGY:
            topology = SubmeshTopology.Triangles
        elif topology_number == POINTS_TOPOLOGY:
            topology = SubmeshTopology.Points
        else:
            raise AssetFormatError(f"{sub_where} has topology {topology_number}, and only triangles (0) and points (5) are read.")
        first_byte = whole(sub_mesh.first_byte, f"{sub_where}.firstByte")
        if first_byte % width:
            raise AssetFormatError(f"{sub_where}: firstByte {first_byte} is not a multiple of the index width {width}.")
        first = first_byte // width
        count = whole(sub_mesh.index_count, f"{sub_where}.indexCount", 0, INT32_MAX)
        base_vertex = whole(sub_mesh.base_vertex, f"{sub_where}.baseVertex", INT32_MIN, _UINT32_MAX)
        indices = [index + base_vertex for index in unity_mesh.indices[first:first + count]]
        for at, vertex in enumerate(indices):
            if vertex < 0 or vertex >= mesh.vertex_count:
                raise AssetFormatError(f"{sub_where}: index {at} reaches vertex {vertex}, but the mesh has {mesh.vertex_count}.")
        mesh.submeshes.append(Submesh(topology, np.array(indices, np.int32)))


def _vector(value: UnityMeshVector, path: str) -> tuple:
    return number(value.x, f"{path}.x"), number(value.y, f"{path}.y"), number(value.z, f"{path}.z")


def _add_blend_shapes(mesh: Mesh, unity_mesh: UnityMesh, where: str) -> None:
    for slot, channel in enumerate(unity_mesh.shape_channels):
        channel_path = f"{where}: m_Shapes.channels[{slot}]"
        frame_index = whole(channel.frame_index, f"{channel_path}.frameIndex", INT32_MIN, INT32_MAX)
        frame_count = whole(channel.frame_count, f"{channel_path}.frameCount", INT32_MIN, INT32_MAX)
        shape_where = f"{where}: blend shape '{channel.name}'"
        if frame_index < 0 or frame_count < 0 or frame_index + frame_count > len(unity_mesh.shapes) or frame_index + frame_count > len(unity_mesh.full_weights):
            raise AssetFormatError(f"{shape_where} names frames past the {len(unity_mesh.shapes)} the mesh holds: "
                                   f"frameIndex {frame_index}, frameCount {frame_count}.")
        shape = BlendShape(channel.name, BlendShapeStorage.Sparse)
        for frame in range(frame_count):
            source = unity_mesh.shapes[frame_index + frame]
            has_normals, has_tangents = source.has_normals == "1", source.has_tangents == "1"
            if frame == 0:
                shape.has_normals, shape.has_tangents = has_normals, has_tangents
            elif (has_normals, has_tangents) != (shape.has_normals, shape.has_tangents):
                raise AssetFormatError(f"{shape_where}: its frames differ in having normals or tangents.")
            position = frame_index + frame
            full_weight = number(unity_mesh.full_weights[position], f"{where}: m_Shapes.fullWeights[{position}]")
            weight = float(np.float32(full_weight / FULL_WEIGHTS_PER_UNIT))
            shape.frames.append(_frame(unity_mesh, source, weight, has_normals, has_tangents, mesh.vertex_count, shape_where, (where, position)))
        mesh.blend_shapes.append(shape)


def _frame(unity_mesh: UnityMesh, source, weight: float, has_normals: bool, has_tangents: bool, vertex_count: int, where: str,
           place: tuple) -> BlendShapeFrame:
    mesh, number_of_shape = place
    first = whole(source.first_vertex, f"{mesh}: m_Shapes.shapes[{number_of_shape}].firstVertex", INT32_MIN, INT32_MAX)
    count = whole(source.vertex_count, f"{mesh}: m_Shapes.shapes[{number_of_shape}].vertexCount", INT32_MIN, INT32_MAX)
    if first < 0 or count < 0 or first + count > len(unity_mesh.shape_vertices):
        raise AssetFormatError(f"{where} reaches past the {len(unity_mesh.shape_vertices)} blend shape vertices the mesh holds: "
                               f"firstVertex {first}, vertexCount {count}.")
    positions, normals, tangents, ranges = [], [], [], []
    previous = -2
    for at in range(count):
        vertex: UnityMeshShapeVertex = unity_mesh.shape_vertices[first + at]
        path = f"{mesh}: m_Shapes.vertices[{first + at}]"
        index = whole(vertex.index, f"{path}.index")
        if (at > 0 and index <= previous) or index < 0 or index >= vertex_count:
            raise AssetFormatError(f"{where}: delta {at} moves vertex {index}, which is out of order or outside the mesh.")
        if index != previous + 1:
            ranges.append(SparseRange(at, index, 0))
        ranges[-1] = SparseRange(ranges[-1].data_index, ranges[-1].start_vertex, ranges[-1].length + 1)
        previous = index
        positions.append(_vector(vertex.vertex, f"{path}.vertex"))
        normals.append(_vector(vertex.normal, f"{path}.normal"))
        tangents.append(_vector(vertex.tangent, f"{path}.tangent"))
    return BlendShapeFrame(
        weight, np.array(positions, np.float32).reshape(-1, 3),
        np.array(normals, np.float32).reshape(-1, 3) if has_normals else None,
        np.array(tangents, np.float32).reshape(-1, 3) if has_tangents else None, ranges)
