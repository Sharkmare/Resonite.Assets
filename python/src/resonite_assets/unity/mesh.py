from __future__ import annotations

import struct
from array import array
from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from . import yaml
from .documents import UnityDocument, UnityFile

MESH_CLASS_ID = 43
STREAM_ALIGNMENT = 16
CHANNEL_NAMES = ("position", "normal", "tangent", "color", "uv0", "uv1", "uv2", "uv3", "uv4", "uv5", "uv6", "uv7",
                 "blend_weight", "blend_indices")
FORMAT_FLOAT32, FORMAT_FLOAT16, FORMAT_UNORM8, FORMAT_SNORM8, FORMAT_UNORM16, FORMAT_SNORM16 = 0, 1, 2, 3, 4, 5
FORMAT_UINT8, FORMAT_SINT8, FORMAT_UINT16, FORMAT_SINT16, FORMAT_UINT32, FORMAT_SINT32 = 6, 7, 8, 9, 10, 11
FIRST_INTEGER_FORMAT = FORMAT_UINT8
_FORMAT_SIZES = {0: 4, 1: 2, 2: 1, 3: 1, 4: 2, 5: 2, 6: 1, 7: 1, 8: 2, 9: 2, 10: 4, 11: 4}
_FORMAT_CODES = {0: "f", 1: "e", 2: "B", 3: "b", 4: "H", 5: "h", 6: "B", 7: "b", 8: "H", 9: "h", 10: "I", 11: "i"}
_NORMALIZED_DIVISORS = {FORMAT_UNORM8: 255, FORMAT_SNORM8: 127, FORMAT_UNORM16: 65535, FORMAT_SNORM16: 32767}
_BIND_POSE_KEYS = tuple(f"e{row}{column}" for row in range(4) for column in range(4))


@dataclass(frozen=True)
class UnityMeshVector:
    """Three numbers kept as written."""
    x: str
    y: str
    z: str


@dataclass(frozen=True)
class UnityMeshBox:
    """A bounding box as a center and half extents, kept as written."""
    center: UnityMeshVector
    extent: UnityMeshVector


@dataclass(frozen=True)
class UnityMeshRange:
    """A bone's bounding box as its smallest and largest corner, kept as written."""
    min: UnityMeshVector
    max: UnityMeshVector


@dataclass(frozen=True)
class UnityMeshSubMesh:
    """A run of the index buffer drawn as one topology, kept as written."""
    first_byte: str
    index_count: str
    topology: str
    base_vertex: str
    first_vertex: str
    vertex_count: str
    bounds: UnityMeshBox


@dataclass(frozen=True)
class UnityMeshChannelLayout:
    """Where one vertex attribute sits in the vertex data, kept as written, unused when its dimension is 0."""
    stream: str
    offset: str
    format: str
    dimension: str


@dataclass(frozen=True)
class UnityMeshChannel:
    """One used vertex attribute decoded to numbers: float32 values, or integers for the integer formats."""
    name: str
    format: int
    dimension: int
    values: tuple


@dataclass(frozen=True)
class UnityMeshShapeVertex:
    """One blend shape vertex: its delta, normal delta, tangent delta and the mesh vertex it moves."""
    vertex: UnityMeshVector
    normal: UnityMeshVector
    tangent: UnityMeshVector
    index: str


@dataclass(frozen=True)
class UnityMeshShape:
    """A frame's run of shape vertices."""
    first_vertex: str
    vertex_count: str
    has_normals: str
    has_tangents: str


@dataclass(frozen=True)
class UnityMeshShapeChannel:
    """A named blend shape and the frames it owns."""
    name: str
    name_hash: str
    frame_index: str
    frame_count: str


@dataclass(frozen=True)
class UnityMesh:
    """A Mesh asset with its vertex data and indices decoded and the rest as written."""
    name: str
    serialized_version: str
    index_format: int
    vertex_count: int
    bounds: UnityMeshBox
    sub_meshes: tuple
    indices: tuple
    layout: tuple
    channels: tuple
    shape_vertices: tuple
    shapes: tuple
    shape_channels: tuple
    full_weights: tuple
    bind_poses: tuple
    bones_bounds: tuple
    bone_name_hashes: str
    root_bone_name_hash: str

    @staticmethod
    def read_file(path) -> "UnityMesh":
        return UnityMesh.read(UnityFile.read_file(path), Path(path).name)

    @staticmethod
    def read(unity_file: UnityFile, source: str = "file") -> "UnityMesh":
        """The one Mesh document of a file, such as a .asset."""
        meshes = [document for document in unity_file.documents if document.class_id == MESH_CLASS_ID]
        if not meshes:
            raise AssetFormatError(f"{source}: holds no Mesh document (class 43).")
        if len(meshes) > 1:
            raise AssetFormatError(f"{source}: holds {len(meshes)} Mesh documents, expected one.")
        return UnityMesh.from_document(meshes[0], source)

    @staticmethod
    def from_document(document: UnityDocument, source: str = "file") -> "UnityMesh":
        if document.stripped:
            raise AssetFormatError(f"{source}: the Mesh document is stripped, a stand-in for an object from a prefab source.")
        fields = document.fields
        compression = _text(fields, "m_MeshCompression", source)
        if compression != "0":
            raise AssetFormatError(f"{source}: m_MeshCompression is {compression}, and compressed meshes are not read yet.")
        stream_data = _mapping(fields, "m_StreamData", source)
        if _text(stream_data, "size", f"{source}: m_StreamData") != "0":
            raise AssetFormatError(f"{source}: the vertex data is stored in an external stream, which is not read yet.")
        index_format = _integer(fields, "m_IndexFormat", source)
        if index_format not in (0, 1):
            raise AssetFormatError(f"{source}: m_IndexFormat is {index_format}, expected 0 or 1.")
        vertex_data = _mapping(fields, "m_VertexData", source)
        vertex_count = _integer(vertex_data, "m_VertexCount", f"{source}: m_VertexData")
        layout = tuple(
            UnityMeshChannelLayout(*(_text(channel, key, f"{source}: m_VertexData.m_Channels[{index}]")
                                     for key in ("stream", "offset", "format", "dimension")))
            for index, channel in enumerate(_items(vertex_data, "m_Channels", f"{source}: m_VertexData")))
        if len(layout) != len(CHANNEL_NAMES):
            raise AssetFormatError(f"{source}: m_VertexData.m_Channels holds {len(layout)} channels, expected {len(CHANNEL_NAMES)}.")
        sub_meshes = tuple(_sub_mesh(item, f"{source}: m_SubMeshes[{index}]")
                           for index, item in enumerate(_items(fields, "m_SubMeshes", source)))
        indices = _indices(_text(fields, "m_IndexBuffer", source), index_format, sub_meshes, source)
        shapes_node = _mapping(fields, "m_Shapes", source)
        shapes_where = f"{source}: m_Shapes"
        return UnityMesh(
            name=_text(fields, "m_Name", source),
            serialized_version=_text(fields, "serializedVersion", source),
            index_format=index_format,
            vertex_count=vertex_count,
            bounds=_box(_mapping(fields, "m_LocalAABB", source), "m_Center", "m_Extent", f"{source}: m_LocalAABB"),
            sub_meshes=sub_meshes,
            indices=indices,
            layout=layout,
            channels=_channels(vertex_data, layout, vertex_count, source),
            shape_vertices=tuple(
                UnityMeshShapeVertex(*(_vector(item, key, f"{shapes_where}.vertices[{index}]") for key in ("vertex", "normal", "tangent")),
                                     _text(item, "index", f"{shapes_where}.vertices[{index}]"))
                for index, item in enumerate(_items(shapes_node, "vertices", shapes_where))),
            shapes=tuple(
                UnityMeshShape(*(_text(item, key, f"{shapes_where}.shapes[{index}]")
                                 for key in ("firstVertex", "vertexCount", "hasNormals", "hasTangents")))
                for index, item in enumerate(_items(shapes_node, "shapes", shapes_where))),
            shape_channels=tuple(
                UnityMeshShapeChannel(*(_text(item, key, f"{shapes_where}.channels[{index}]")
                                        for key in ("name", "nameHash", "frameIndex", "frameCount")))
                for index, item in enumerate(_items(shapes_node, "channels", shapes_where))),
            full_weights=tuple(_scalars(shapes_node, "fullWeights", shapes_where)),
            bind_poses=tuple(tuple(_text(item, key, f"{source}: m_BindPose[{index}]") for key in _BIND_POSE_KEYS)
                             for index, item in enumerate(_items(fields, "m_BindPose", source))),
            bones_bounds=tuple(UnityMeshRange(_vector(item, "m_Min", f"{source}: m_BonesAABB[{index}]"),
                                              _vector(item, "m_Max", f"{source}: m_BonesAABB[{index}]"))
                               for index, item in enumerate(_items(fields, "m_BonesAABB", source))),
            bone_name_hashes=_text(fields, "m_BoneNameHashes", source),
            root_bone_name_hash=_text(fields, "m_RootBoneNameHash", source),
        )


def _text(scope, key: str, where: str) -> str:
    node = scope.get(key)
    if node is None:
        raise AssetFormatError(f"{where} has no {key}.")
    if isinstance(node, yaml.YamlSequence) and not node.items:
        return ""
    if not isinstance(node, yaml.YamlScalar):
        raise AssetFormatError(f"{where}.{key} is not a scalar.")
    return node.value


def _integer(scope, key: str, where: str) -> int:
    text = _text(scope, key, where)
    try:
        return int(text)
    except ValueError:
        raise AssetFormatError(f"{where}.{key} is not an integer.") from None


def _mapping(scope, key: str, where: str):
    node = scope.get(key)
    if not isinstance(node, yaml.YamlMapping):
        raise AssetFormatError(f"{where}.{key} is not a mapping.")
    return node


def _items(scope, key: str, where: str) -> tuple:
    node = scope.get(key)
    if node is None:
        raise AssetFormatError(f"{where} has no {key}.")
    if isinstance(node, yaml.YamlScalar) and node.value == "":
        return ()
    if isinstance(node, yaml.YamlSequence) and all(isinstance(item, yaml.YamlMapping) for item in node.items):
        return tuple(node.items)
    raise AssetFormatError(f"{where}.{key} is not a list of mappings.")


def _scalars(scope, key: str, where: str) -> tuple:
    node = scope.get(key)
    if node is None:
        raise AssetFormatError(f"{where} has no {key}.")
    if isinstance(node, yaml.YamlScalar) and node.value == "":
        return ()
    if isinstance(node, yaml.YamlSequence) and all(isinstance(item, yaml.YamlScalar) for item in node.items):
        return tuple(item.value for item in node.items)
    raise AssetFormatError(f"{where}.{key} is not a list of scalars.")


def _vector(scope, key: str, where: str) -> UnityMeshVector:
    node = _mapping(scope, key, where)
    return UnityMeshVector(*(_text(node, axis, f"{where}.{key}") for axis in "xyz"))


def _box(scope, center_key: str, extent_key: str, where: str) -> UnityMeshBox:
    return UnityMeshBox(_vector(scope, center_key, where), _vector(scope, extent_key, where))


def _sub_mesh(item, where: str) -> UnityMeshSubMesh:
    first_byte, index_count, topology, base_vertex, first_vertex, vertex_count = (
        _text(item, key, where) for key in ("firstByte", "indexCount", "topology", "baseVertex", "firstVertex", "vertexCount"))
    return UnityMeshSubMesh(first_byte, index_count, topology, base_vertex, first_vertex, vertex_count,
                            _box(_mapping(item, "localAABB", where), "m_Center", "m_Extent", f"{where}.localAABB"))


def _hex_bytes(text: str, key: str, source: str) -> bytes:
    try:
        return bytes.fromhex(text)
    except ValueError:
        raise AssetFormatError(f"{source}: {key} is not hexadecimal.") from None


def _indices(text: str, index_format: int, sub_meshes: tuple, source: str) -> tuple:
    data = _hex_bytes(text, "m_IndexBuffer", source)
    width = 2 if index_format == 0 else 4
    if len(data) % width:
        raise AssetFormatError(f"{source}: m_IndexBuffer holds {len(data)} bytes, not a multiple of {width}.")
    for index, sub_mesh in enumerate(sub_meshes):
        end = int(sub_mesh.first_byte) + int(sub_mesh.index_count) * width
        if int(sub_mesh.first_byte) < 0 or int(sub_mesh.index_count) < 0 or end > len(data):
            raise AssetFormatError(f"{source}: m_SubMeshes[{index}] reaches past m_IndexBuffer.")
    return struct.unpack("<%d%s" % (len(data) // width, "H" if width == 2 else "I"), data)


def _channels(vertex_data, layout: tuple, vertex_count: int, source: str) -> tuple:
    where = f"{source}: m_VertexData"
    data = _hex_bytes(_text(vertex_data, "_typelessdata", where), "_typelessdata", where)
    if len(data) != _integer(vertex_data, "m_DataSize", where):
        raise AssetFormatError(f"{where}._typelessdata holds {len(data)} bytes, not m_DataSize.")
    used = []
    for index, channel in enumerate(layout):
        stream, offset, fmt, dimension = (int(channel.stream), int(channel.offset), int(channel.format), int(channel.dimension))
        if dimension == 0:
            continue
        if not 1 <= dimension <= 4:
            raise AssetFormatError(f"{where}: the {CHANNEL_NAMES[index]} channel has dimension {dimension}, expected 1 to 4.")
        if fmt not in _FORMAT_SIZES:
            raise AssetFormatError(f"{where}: the {CHANNEL_NAMES[index]} channel uses vertex format {fmt}, which is not a known format.")
        used.append((index, stream, offset, fmt, dimension))
    strides = {}
    for _, stream, offset, fmt, dimension in used:
        strides[stream] = max(strides.get(stream, 0), offset + _FORMAT_SIZES[fmt] * dimension)
    starts = {}
    position = 0
    for stream in sorted(strides):
        position = -(-position // STREAM_ALIGNMENT) * STREAM_ALIGNMENT
        starts[stream] = position
        position += strides[stream] * vertex_count
    if position != len(data):
        raise AssetFormatError(f"{where}: its streams need {position} bytes, but _typelessdata holds {len(data)}.")
    decoded = []
    for index, stream, offset, fmt, dimension in used:
        size = _FORMAT_SIZES[fmt]
        values = []
        for vertex in range(vertex_count):
            base = starts[stream] + vertex * strides[stream] + offset
            values.extend(struct.unpack_from("<%d%s" % (dimension, _FORMAT_CODES[fmt]), data, base))
        divisor = _NORMALIZED_DIVISORS.get(fmt)
        if divisor is not None:
            values = array("f", [value / divisor for value in values]).tolist()
        elif fmt == FORMAT_FLOAT32 or fmt == FORMAT_FLOAT16:
            values = array("f", values).tolist()
        decoded.append(UnityMeshChannel(CHANNEL_NAMES[index], fmt, dimension, tuple(values)))
    return tuple(decoded)
