from __future__ import annotations

import enum
import struct
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from .binary import INT32_MAX, AssetFormatError, Float32Layout, Reader, Writer, pack_flags
from .compression import AssetEncoding, lz4_decompress, read_payload, write_payload
from .values import ElementType

MAGIC = "MeshX"
VERSION = 8
FIRST_SPARSE_BLEND_SHAPE_VERSION = 8
_MAGIC_HEADER = bytes([len(MAGIC)]) + MAGIC.encode("ascii")
_BIND_POSE = ElementType.FLOAT4X4.codec


# Renderite.Shared.ColorProfile, which MeshX stores by name.
class ColorProfile(enum.IntEnum):
    Linear = 0
    sRGB = 1
    sRGBAlpha = 2


class SubmeshTopology(enum.IntEnum):
    Points = 0
    Triangles = 1


class BlendShapeStorage(enum.IntEnum):
    Dense = 0
    Sparse = 1


@dataclass
class Submesh:
    topology: SubmeshTopology
    indices: np.ndarray

    @property
    def indices_per_element(self) -> int:
        return 3 if self.topology == SubmeshTopology.Triangles else 1

    @property
    def element_count(self) -> int:
        return len(self.indices) // self.indices_per_element


def require_vertex_colour_profile(profile: ColorProfile) -> None:
    if profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {profile.name}.")


# Only dimensions 2, 3 and 4 store data, and 0 marks an unused channel.
@dataclass
class UvChannel:
    dimension: int
    values: np.ndarray = field(default_factory=lambda: np.zeros(0, np.float32))

    @property
    def stores_data(self) -> bool:
        return 2 <= self.dimension <= 4


@dataclass
class Bone:
    name: str
    bind_pose: tuple


# IntegerRangeList<int>.RangeItem: length vertices from start_vertex read offsets from data_index.
@dataclass(frozen=True)
class SparseRange:
    data_index: int
    start_vertex: int
    length: int


@dataclass
class BlendShapeFrame:
    weight: float
    position_deltas: np.ndarray
    normal_deltas: np.ndarray | None = None
    tangent_deltas: np.ndarray | None = None
    ranges: list[SparseRange] | None = None

    def dense(self, packed: np.ndarray | None, vertex_count: int) -> np.ndarray | None:
        if packed is None or self.ranges is None:
            return packed
        expanded = np.zeros((vertex_count, 3), np.float32)
        for item in self.ranges:
            expanded[item.start_vertex:item.start_vertex + item.length] = packed[item.data_index:item.data_index + item.length]
        return expanded


@dataclass
class BlendShape:
    name: str
    storage: BlendShapeStorage = BlendShapeStorage.Dense
    has_normals: bool = False
    has_tangents: bool = False
    frames: list[BlendShapeFrame] = field(default_factory=list)


def _float_rows(columns: int) -> np.ndarray:
    return np.zeros((0, columns), np.float32)


@dataclass
class Mesh:
    positions: np.ndarray = field(default_factory=lambda: _float_rows(3))
    normals: np.ndarray | None = None
    tangents: np.ndarray | None = None
    colors: np.ndarray | None = None
    bone_indices: np.ndarray | None = None
    bone_weights: np.ndarray | None = None
    uv_channels: list[UvChannel] = field(default_factory=list)
    submeshes: list[Submesh | None] = field(default_factory=list)
    bones: list[Bone] = field(default_factory=list)
    blend_shapes: list[BlendShape] = field(default_factory=list)
    # A new engine MeshX starts Linear, the enum's zero, while files before version 7 read as sRGB.
    color_profile: ColorProfile = ColorProfile.Linear

    @property
    def vertex_count(self) -> int:
        return len(self.positions)

    @property
    def has_bone_bindings(self) -> bool:
        return self.bone_indices is not None

    def validate(self) -> None:
        count = self.vertex_count
        for name in ("normals", "tangents", "colors", "bone_indices", "bone_weights"):
            values = getattr(self, name)
            if values is not None and len(values) != count:
                raise ValueError(f"{name} holds {len(values)} entries for {count} vertices.")
        if (self.bone_indices is None) != (self.bone_weights is None):
            raise ValueError("Bone indices and bone weights come together.")
        for index, channel in enumerate(self.uv_channels):
            expected = channel.dimension * count if channel.stores_data else 0
            if channel.values.size != expected:
                raise ValueError(f"UV channel {index} holds {channel.values.size} values, expected {expected}.")
        for submesh in self.submeshes:
            if submesh is not None and len(submesh.indices) % submesh.indices_per_element:
                raise ValueError(f"{submesh.topology.name} submesh has {len(submesh.indices)} indices, not a multiple of {submesh.indices_per_element}.")
        for shape in self.blend_shapes:
            _validate_blend_shape(shape, count)


def _validate_blend_shape(shape: BlendShape, vertex_count: int) -> None:
    for number, frame in enumerate(shape.frames):
        expected = vertex_count if frame.ranges is None else len(frame.position_deltas)
        if len(frame.position_deltas) != expected:
            raise ValueError(f"Blendshape '{shape.name}' frame holds {len(frame.position_deltas)} positions, expected {expected}.")
        for present, deltas, what in ((shape.has_normals, frame.normal_deltas, "normals"), (shape.has_tangents, frame.tangent_deltas, "tangents")):
            if present != (deltas is not None) or (deltas is not None and len(deltas) != expected):
                raise ValueError(f"Blendshape '{shape.name}' frame {what} do not match the shape.")
        if (shape.storage == BlendShapeStorage.Sparse) != (frame.ranges is not None):
            raise ValueError(f"Blendshape '{shape.name}' storage does not match its frame ranges.")
        for position, item in enumerate(frame.ranges or ()):
            if min(item.data_index, item.start_vertex, item.length) < 0 or item.data_index + item.length > expected or item.start_vertex + item.length > vertex_count:
                raise ValueError(f"Blendshape '{shape.name}' has a range outside its data or the mesh: frame {number}, range {position}, "
                                 f"data {item.data_index}, vertex {item.start_vertex}, length {item.length}.")


# Elements.Assets.BoneBinding.Normalize multiplies by the float32 reciprocal instead of dividing.
def normalized_weights(weights: np.ndarray) -> np.ndarray:
    weights = weights.astype(np.float32)
    total = ((weights[:, 0] + weights[:, 1]) + weights[:, 2]) + weights[:, 3]
    positive = total > 0
    scale = np.float32(1) / np.where(positive, total, np.float32(1))
    return np.where(positive[:, None], weights * scale[:, None], weights).astype(np.float32)


def read_file(path: str | Path) -> Mesh:
    return read(Path(path).read_bytes())


# MeshX.Decode retries a file that is LZ4 framed as a whole.
def read(data: bytes) -> Mesh:
    if data[:len(_MAGIC_HEADER)] != _MAGIC_HEADER:
        data = lz4_decompress(Reader(data))
        if data[:len(_MAGIC_HEADER)] != _MAGIC_HEADER:
            raise AssetFormatError("Invalid MeshX header.")
    return _read_after_magic(Reader(data, len(_MAGIC_HEADER)))


def write_file(path: str | Path, mesh: Mesh, encoding: AssetEncoding = AssetEncoding.LZ4, *, lz4_not_engine_identical: bool = False) -> None:
    Path(path).write_bytes(to_bytes(mesh, encoding, lz4_not_engine_identical=lz4_not_engine_identical))


def to_bytes(mesh: Mesh, encoding: AssetEncoding = AssetEncoding.LZ4, *, lz4_not_engine_identical: bool = False) -> bytes:
    mesh.validate()
    uv_channel_count = _trimmed_uv_channel_count(mesh)
    header = Writer()
    header.string(MAGIC)
    header.int32(VERSION)
    header.uint32(pack_flags(mesh.normals is not None, mesh.tangents is not None, mesh.colors is not None, mesh.has_bone_bindings))
    header.var_uint(mesh.vertex_count)
    header.var_uint(len(mesh.submeshes))
    header.var_uint(len(mesh.bones))
    header.var_uint(len(mesh.blend_shapes))
    header.var_uint(uv_channel_count)
    for channel in mesh.uv_channels[:uv_channel_count]:
        header.byte(channel.dimension)
    header.string(mesh.color_profile.name)
    header.var_uint(encoding)
    write_payload(header, _body(mesh, uv_channel_count), encoding, lz4_not_engine_identical=lz4_not_engine_identical)
    return header.getvalue()


def _read_after_magic(reader: Reader) -> Mesh:
    mesh = Mesh()
    version = reader.int32()
    if version > VERSION:
        raise AssetFormatError(f"MeshX version {version} is newer than the supported {VERSION}.")
    flags = reader.uint32()
    vertex_count = reader.var_count()
    if vertex_count == 0:
        return mesh

    submesh_count = legacy_triangle_count = blend_shape_count = 0
    legacy_material_count = 1
    if version >= 3:
        submesh_count = reader.var_count()
    else:
        legacy_triangle_count = reader.var_count()
    bone_count = reader.var_count()
    if version >= 4:
        blend_shape_count = reader.var_count()
    if 1 <= version < 3:
        legacy_material_count = reader.var_count()
    uv_dimensions: list[int] = []
    if version >= 6:
        uv_dimensions = [reader.byte() for _ in range(reader.var_count())]

    has_normals, has_tangents, has_colors, has_bone_bindings = (bool(flags >> bit & 1) for bit in range(4))
    if version < 6:
        for channel in range(4):
            if flags >> (4 + channel) & 1:
                uv_dimensions.extend([0] * (channel + 1 - len(uv_dimensions)))
                uv_dimensions[channel] = 2
    if version > 6:
        profile_name = reader.string()
        if profile_name not in ColorProfile.__members__:
            raise AssetFormatError(f"'{profile_name}' is not a ColorProfile.")
        mesh.color_profile = ColorProfile[profile_name]
    else:
        mesh.color_profile = ColorProfile.sRGB

    body = reader
    if version >= 2:
        encoding = reader.var_uint()
        if encoding != AssetEncoding.PLAIN:
            body = Reader(read_payload(reader, encoding))

    _read_body(body, mesh, version, vertex_count, has_normals, has_tangents, has_colors, has_bone_bindings,
               uv_dimensions, submesh_count, legacy_triangle_count, legacy_material_count, bone_count, blend_shape_count)
    return mesh


def _read_body(reader: Reader, mesh: Mesh, version: int, vertex_count: int,
               has_normals: bool, has_tangents: bool, has_colors: bool, has_bone_bindings: bool,
               uv_dimensions: list[int], submesh_count: int, legacy_triangle_count: int, legacy_material_count: int,
               bone_count: int, blend_shape_count: int) -> None:
    mesh.positions = reader.array(np.float32, vertex_count, 3)
    if has_normals:
        mesh.normals = reader.array(np.float32, vertex_count, 3)
    if has_tangents:
        mesh.tangents = reader.array(np.float32, vertex_count, 4)
    if has_colors:
        mesh.colors = reader.array(np.float32, vertex_count, 4)
    if has_bone_bindings:
        indices, weights = _read_bone_bindings(reader, vertex_count)
        # Weights were not normalized on write before version 5, so MeshX.Decode normalizes them on read.
        mesh.bone_indices = indices
        mesh.bone_weights = normalized_weights(weights) if version < 5 else weights
    for dimension in uv_dimensions:
        channel = UvChannel(dimension)
        if channel.stores_data:
            channel.values = reader.array(np.float32, dimension * vertex_count)
        mesh.uv_channels.append(channel)

    if version >= 3:
        mesh.submeshes.extend(_read_submesh(reader) for _ in range(submesh_count))
    else:
        _read_legacy_triangles(reader, mesh, legacy_triangle_count, legacy_material_count)

    for _ in range(bone_count):
        mesh.bones.append(Bone(reader.string(), _BIND_POSE.read(reader)))

    for _ in range(blend_shape_count):
        shape = BlendShape(reader.string())
        if version >= FIRST_SPARSE_BLEND_SHAPE_VERSION:
            shape.storage = _storage(reader.var_uint())
        _read_blend_shape(reader, shape, vertex_count)
        mesh.blend_shapes.append(shape)


# An unused influence slot holds bone index -1, stored as a ten-byte varint.
def _read_bone_bindings(reader: Reader, vertex_count: int) -> tuple[np.ndarray, np.ndarray]:
    indices = np.empty((vertex_count, 4), np.int32)
    weights = np.empty((vertex_count, 4), np.float32)
    for vertex in range(vertex_count):
        indices[vertex] = (reader.var_int32(), reader.var_int32(), reader.var_int32(), reader.var_int32())
        weights[vertex] = np.frombuffer(reader.take(16), "<f4")
    return indices, weights


def _read_submesh(reader: Reader) -> Submesh | None:
    topology_name = reader.string()
    if not topology_name:
        return None
    if topology_name not in SubmeshTopology.__members__:
        raise AssetFormatError(f"Unknown submesh topology '{topology_name}'.")
    topology = SubmeshTopology[topology_name]
    element_count = reader.var_count()
    indices_per_element = 3 if topology == SubmeshTopology.Triangles else 1
    return Submesh(topology, reader.array(np.int32, _index_count(element_count, indices_per_element)))


def _index_count(element_count: int, indices_per_element: int) -> int:
    if element_count * indices_per_element > INT32_MAX:
        raise AssetFormatError(f"Submesh of {element_count} elements is too large.")
    return element_count * indices_per_element


def _read_legacy_triangles(reader: Reader, mesh: Mesh, triangle_count: int, material_count: int) -> None:
    indices = reader.array(np.int32, _index_count(triangle_count, 3))
    if material_count == 1:
        mesh.submeshes.append(Submesh(SubmeshTopology.Triangles, indices))
        return
    materials = reader.array(np.int32, triangle_count)
    if triangle_count and (materials.min() < 0 or materials.max() >= material_count):
        raise AssetFormatError(f"A legacy triangle names a material outside 0..{material_count - 1}.")
    triangles = indices.reshape(triangle_count, 3)
    for material in range(material_count):
        mesh.submeshes.append(Submesh(SubmeshTopology.Triangles, triangles[materials == material].reshape(-1).copy()))


# The engine casts the stored value unchecked, so anything but Sparse reads as dense and is kept.
def _storage(value: int) -> BlendShapeStorage | int:
    return BlendShapeStorage(value) if value in BlendShapeStorage._value2member_map_ else value


def _read_blend_shape(reader: Reader, shape: BlendShape, vertex_count: int) -> None:
    flags = reader.var_uint() & 0xFFFF_FFFF
    shape.has_normals = bool(flags & 1)
    shape.has_tangents = bool(flags & 2)
    sparse = shape.storage == BlendShapeStorage.Sparse
    for _ in range(reader.var_count()):
        frame = BlendShapeFrame(reader.float32(), _float_rows(3))
        entry_count = reader.var_count() if sparse else vertex_count
        frame.position_deltas = reader.array(np.float32, entry_count, 3)
        if shape.has_normals:
            frame.normal_deltas = reader.array(np.float32, entry_count, 3)
        if shape.has_tangents:
            frame.tangent_deltas = reader.array(np.float32, entry_count, 3)
        if sparse:
            frame.ranges = [SparseRange(reader.var_count(), reader.var_count(), reader.var_count())
                            for _ in range(reader.var_count())]
        shape.frames.append(frame)


def _body(mesh: Mesh, uv_channel_count: int) -> bytes:
    writer = Writer()
    writer.array(mesh.positions, np.float32)
    for optional in (mesh.normals, mesh.tangents, mesh.colors):
        if optional is not None:
            writer.array(optional, np.float32)
    if mesh.has_bone_bindings:
        for indices, weights in zip(mesh.bone_indices.tolist(), mesh.bone_weights.astype("<f4")):
            for index in indices:
                writer.var_int32(index)
            writer.raw(weights.tobytes())
    for channel in mesh.uv_channels[:uv_channel_count]:
        writer.array(channel.values, np.float32)

    for submesh in mesh.submeshes:
        if submesh is None:
            writer.string("")
            continue
        writer.string(submesh.topology.name)
        writer.var_uint(submesh.element_count)
        writer.array(submesh.indices, np.int32)

    for bone in mesh.bones:
        writer.string(bone.name)
        _BIND_POSE.write(writer, bone.bind_pose)

    for shape in mesh.blend_shapes:
        writer.string(shape.name)
        writer.var_uint(shape.storage)
        writer.var_uint(pack_flags(shape.has_normals, shape.has_tangents))
        writer.var_uint(len(shape.frames))
        for frame in shape.frames:
            _write_blend_shape_frame(writer, shape, frame)
    return writer.getvalue()


def _write_blend_shape_frame(writer: Writer, shape: BlendShape, frame: BlendShapeFrame) -> None:
    writer.float32(frame.weight)
    if frame.ranges is not None:
        writer.var_uint(len(frame.position_deltas))
    writer.array(frame.position_deltas, np.float32)
    if shape.has_normals:
        writer.array(frame.normal_deltas, np.float32)
    if shape.has_tangents:
        writer.array(frame.tangent_deltas, np.float32)
    if frame.ranges is None:
        return
    writer.var_uint(len(frame.ranges))
    for item in frame.ranges:
        writer.var_uint(item.data_index)
        writer.var_uint(item.start_vertex)
        writer.var_uint(item.length)


# MeshX.TrimUVChannels: trailing unused channels are dropped before writing.
def _trimmed_uv_channel_count(mesh: Mesh) -> int:
    count = len(mesh.uv_channels)
    while count and mesh.uv_channels[count - 1].dimension == 0:
        count -= 1
    return count
