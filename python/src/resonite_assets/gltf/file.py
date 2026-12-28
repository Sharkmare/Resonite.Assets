from __future__ import annotations

import json
import struct
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import unquote

import numpy as np

from .. import base64_text
from .. import jsontext
from ..binary import AssetFormatError

GLB_MAGIC = b"glTF"
JSON_CHUNK = 0x4E4F534A
BINARY_CHUNK = 0x004E4942
_BASE64_MARKER = ";base64,"
_CHUNK_HEADER = struct.Struct("<II")

# Any other required extension makes the file unreadable here.
READABLE_EXTENSIONS = frozenset({"KHR_mesh_quantization", "KHR_materials_unlit", "KHR_texture_transform"})


class ComponentType:
    BYTE = 5120
    UNSIGNED_BYTE = 5121
    SHORT = 5122
    UNSIGNED_SHORT = 5123
    UNSIGNED_INT = 5125
    FLOAT = 5126


_DTYPES = {
    ComponentType.BYTE: np.dtype("<i1"),
    ComponentType.UNSIGNED_BYTE: np.dtype("<u1"),
    ComponentType.SHORT: np.dtype("<i2"),
    ComponentType.UNSIGNED_SHORT: np.dtype("<u2"),
    ComponentType.UNSIGNED_INT: np.dtype("<u4"),
    ComponentType.FLOAT: np.dtype("<f4"),
}
_UNSIGNED = (ComponentType.UNSIGNED_BYTE, ComponentType.UNSIGNED_SHORT, ComponentType.UNSIGNED_INT)
# The glTF specification's normalized integer divisors, with signed values clamped at -1.
_NORMALIZED_DIVISORS = {
    ComponentType.UNSIGNED_BYTE: (255, False),
    ComponentType.BYTE: (127, True),
    ComponentType.UNSIGNED_SHORT: (65535, False),
    ComponentType.SHORT: (32767, True),
}
_COMPONENTS = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}


# The .NET array limit, so a hostile count is refused before anything is allocated.
MAXIMUM_COMPONENTS = 0x7FFFFFC7


def component_size(component_type: int) -> int:
    dtype = _DTYPES.get(component_type)
    if dtype is None:
        raise AssetFormatError(f"Unknown accessor component type {component_type}.")
    return dtype.itemsize


def _components_of(accessor_type: str) -> int:
    if accessor_type not in _COMPONENTS:
        raise NotImplementedError(f"Accessor type {accessor_type} is not read.")
    return _COMPONENTS[accessor_type]


# The item of a top-level array the caller picks by index or name, or the only one.
def select_item(file: "GltfFile", collection: str, singular: str, index: int | None, name: str | None) -> int:
    count = file.count(collection)
    if index is not None:
        if 0 <= index < count:
            return index
        raise ValueError(f"{singular} {index} does not exist; the file has {count}.")
    if name is not None:
        matches = [candidate for candidate in range(count) if name_of(file.item(collection, candidate)) == name]
        if len(matches) == 1:
            return matches[0]
        raise ValueError(f"{len(matches)} {collection} are named '{name}'.")
    if count == 1:
        return 0
    if count == 0:
        raise AssetFormatError(f"The file has no {collection}.")
    listed = ", ".join(f"{candidate}: '{name_of(file.item(collection, candidate))}'" for candidate in range(count))
    raise ValueError(f"The file has {count} {collection} ({listed}); choose one by index or name.")


def name_of(element: dict) -> str:
    return element.get("name") or ""


class WrittenNumber(float):
    def __new__(cls, text: str):
        number = super().__new__(cls, text)
        number.text = text
        return number


# The nodes that place one mesh: their first skin, whether skins differ and how many only hold it.
@dataclass
class MeshPlacement:
    first_node_skin: int | None = None
    skin: int | None = None
    skins_disagree: bool = False
    bare_holders: int = 0


def _place_meshes(nodes: list[dict]) -> dict[int, MeshPlacement]:
    placements: dict[int, MeshPlacement] = {}
    for node in nodes:
        mesh_index = node.get("mesh")
        if mesh_index is None:
            continue
        skin = node.get("skin")
        found = placements.get(mesh_index)
        if found is None:
            found = placements[mesh_index] = MeshPlacement(first_node_skin=skin)
        if found.skin is None:
            found.skin = skin
        found.skins_disagree |= skin != found.first_node_skin
        # A node that only places a mesh at the origin adds nothing a MeshX leaves out.
        found.bare_holders += not any(key in node for key in ("children", "matrix", "translation", "rotation", "scale"))
    return placements


class GltfFile:
    def __init__(self, root: dict, buffers: list[bytes]):
        self.root = root
        self._buffers = buffers
        self._placements: dict[int, MeshPlacement] | None = None
        # What partial reads and checks learn once per file, so each further mesh costs only what it uses.
        self._sparse_entries: dict[int, tuple[np.ndarray, np.ndarray]] = {}
        self.skin_set_values: dict[tuple, object] = {}

    @classmethod
    def read_file(cls, path: str | Path) -> GltfFile:
        path = Path(path)
        return cls.read(path.read_bytes(), path.resolve().parent)

    # base_directory resolves buffer URIs that name files, and None refuses them.
    @classmethod
    def read(cls, data: bytes, base_directory: str | Path | None) -> GltfFile:
        json_bytes, glb_binary = _split_glb(data) if data[:4] == GLB_MAGIC else (data, None)
        text = jsontext.checked_text(json_bytes)
        try:
            root = json.loads(text, parse_constant=_refuse_constant, parse_float=WrittenNumber)
        except json.JSONDecodeError as error:
            raise AssetFormatError(f"The glTF JSON cannot be read: {error}") from error
        _require_version(root)
        _require_readable(root)
        _require_integers(root)
        return cls(root, _load_buffers(root, glb_binary, base_directory))

    # The bytes of one buffer as loaded: the GLB binary chunk, a data URI or a file beside the .gltf.
    def buffer(self, index: int) -> bytes:
        if not isinstance(index, int) or not 0 <= index < len(self._buffers):
            raise AssetFormatError(f"buffers[{index}] does not exist.")
        return self._buffers[index]

    def count(self, collection: str) -> int:
        return len(self.root.get(collection, ()))

    def item(self, collection: str, index: int) -> dict:
        items = self.root.get(collection, [])
        if not isinstance(index, int) or not 0 <= index < len(items):
            raise AssetFormatError(f"{collection}[{index}] does not exist.")
        return items[index]

    # Read from the nodes once, so converting every mesh of a file stays linear.
    def _placement(self, mesh_index: int) -> MeshPlacement:
        placements = self._placements
        if placements is None:
            placements = self._placements = _place_meshes(self.root.get("nodes", ()))
        return placements.get(mesh_index, MeshPlacement())

    def accessor_count(self, accessor: int) -> int:
        return self.item("accessors", accessor)["count"]

    def accessor_components(self, accessor: int) -> int:
        return _components_of(self.item("accessors", accessor)["type"])

    # Every component as float32, normalized integers scaled as the glTF specification says.
    def read_floats(self, accessor: int, elements: np.ndarray | None = None) -> np.ndarray:
        description = self.item("accessors", accessor)
        component_type = description["componentType"]
        values = self._read_components(accessor, description, elements).astype(np.float32)
        if not description.get("normalized", False) or component_type not in _NORMALIZED_DIVISORS:
            return values
        divisor, signed = _NORMALIZED_DIVISORS[component_type]
        scaled = values / np.float32(divisor)
        return np.maximum(scaled, np.float32(-1)) if signed else scaled

    # Unsigned integer components such as indices and joints, refusing floats.
    def read_unsigned(self, accessor: int, elements: np.ndarray | None = None) -> np.ndarray:
        description = self.item("accessors", accessor)
        component_type = description["componentType"]
        if component_type not in _UNSIGNED:
            raise AssetFormatError(f"Accessor {accessor} has component type {component_type}, expected an unsigned integer.")
        return self._read_components(accessor, description, elements).astype(np.uint32)

    def _read_components(self, accessor: int, description: dict, picked: np.ndarray | None) -> np.ndarray:
        count = description["count"]
        components = _components_of(description["type"])
        dtype = _DTYPES.get(description["componentType"])
        if dtype is None:
            raise AssetFormatError(f"Unknown accessor component type {description['componentType']}.")
        if not 0 <= count or count * components > MAXIMUM_COMPONENTS:
            raise AssetFormatError(f"Accessor count {count} is out of range.")
        element_size = components * dtype.itemsize
        if "bufferView" in description:
            data, start, stride, length = self._view(description["bufferView"], element_size)
            accessor_offset = description.get("byteOffset", 0)
            if accessor_offset < 0 or (count > 0 and accessor_offset + (count - 1) * stride + element_size > length):
                raise AssetFormatError(f"An accessor of {count} elements reads past the end of buffer view {description['bufferView']}.")
            view = np.ndarray((count, components), dtype, buffer=data, offset=start + accessor_offset,
                              strides=(stride, dtype.itemsize))
            values = view.reshape(-1).copy() if picked is None else view[picked].reshape(-1)
        else:
            values = np.zeros((count if picked is None else len(picked)) * components, dtype)
        if "sparse" in description:
            self._apply_sparse(accessor, description["sparse"], values, count, picked, components, dtype)
        return values

    def _apply_sparse(self, accessor: int, sparse: dict, values: np.ndarray, element_count: int, picked: np.ndarray | None,
                      components: int, dtype: np.dtype) -> None:
        count = sparse["count"]
        indices = sparse["indices"]
        index_type = indices["componentType"]
        if index_type not in _UNSIGNED:
            raise AssetFormatError(f"Component type {index_type} is not an unsigned integer.")
        if not 0 <= count <= element_count:
            raise AssetFormatError(f"A sparse accessor replaces {count} of its {element_count} elements.")
        index_dtype = _DTYPES[index_type]
        index_bytes, index_start = self._sparse_start(indices, index_dtype.itemsize, count)
        value_bytes, value_start = self._sparse_start(sparse["values"], components * dtype.itemsize, count)
        replacements = np.frombuffer(value_bytes, dtype, count * components, value_start).reshape(count, components)

        def named() -> np.ndarray:
            elements = np.frombuffer(index_bytes, index_dtype, count, index_start).astype(np.int64)
            past = elements[elements >= element_count]
            if len(past):
                raise AssetFormatError(f"A sparse accessor names element {past[0]} of {element_count}.")
            return elements

        if picked is None:
            values.reshape(-1, components)[named()] = replacements
            return
        if accessor not in self._sparse_entries:
            elements = named()
            # A stable sort keeps file order, so the last entry naming an element is found and wins.
            order = np.argsort(elements, kind="stable")
            self._sparse_entries[accessor] = (elements[order], order)
        elements, order = self._sparse_entries[accessor]
        if not len(elements):
            return
        at = np.searchsorted(elements, picked, side="right") - 1
        rows = np.flatnonzero((at >= 0) & (elements[at] == picked))
        values.reshape(-1, components)[rows] = replacements[order[at[rows]]]

    # Where tightly packed sparse data starts, after checking it lies inside its buffer view.
    def _sparse_start(self, part: dict, element_size: int, count: int) -> tuple[bytes, int]:
        data, start, _, length = self._view(part["bufferView"], element_size)
        offset = part.get("byteOffset", 0)
        if offset < 0 or offset + count * element_size > length:
            raise AssetFormatError(f"Sparse data of {count} elements reads past the end of buffer view {part['bufferView']}.")
        return data, start + offset

    # The view's buffer, start, stride and length, after checking the view lies inside its buffer.
    def _view(self, index: int, packed_element_size: int) -> tuple[bytes, int, int, int]:
        view = self.item("bufferViews", index)
        buffer = view["buffer"]
        if not 0 <= buffer < len(self._buffers):
            raise AssetFormatError(f"Buffer view {index} names buffer {buffer}, which does not exist.")
        start, length = view.get("byteOffset", 0), view["byteLength"]
        if start < 0 or length < 0 or start + length > len(self._buffers[buffer]):
            raise AssetFormatError(f"Buffer view {index} runs past the end of buffer {buffer}.")
        stride = view.get("byteStride", packed_element_size)
        if stride < packed_element_size:
            raise AssetFormatError(f"Buffer view {index} has a stride of {stride} bytes, under the {packed_element_size} of one element.")
        return self._buffers[buffer], start, stride, length


def _split_glb(data: bytes) -> tuple[bytes, bytes | None]:
    if len(data) < 12:
        raise AssetFormatError("The GLB header is cut short.")
    version, length = struct.unpack_from("<II", data, 4)
    if version != 2:
        raise NotImplementedError(f"GLB version {version}; only 2 is read.")
    length = min(length, len(data))
    json_chunk = binary_chunk = None
    position = 12
    while position + _CHUNK_HEADER.size <= length:
        chunk_length, chunk_type = _CHUNK_HEADER.unpack_from(data, position)
        end = position + _CHUNK_HEADER.size + chunk_length
        if end > length:
            raise AssetFormatError("A GLB chunk reaches past the end of the file.")
        chunk = data[position + _CHUNK_HEADER.size:end]
        if chunk_type == JSON_CHUNK and json_chunk is None:
            json_chunk = chunk
        elif chunk_type == BINARY_CHUNK and binary_chunk is None:
            binary_chunk = chunk
        position = end
    if json_chunk is None:
        raise AssetFormatError("GLB has no JSON chunk.")
    return json_chunk, binary_chunk


def _refuse_constant(name: str):
    raise AssetFormatError(f"The glTF JSON cannot be read: {name} is not a JSON number.")


# Every member read as an integer, where * stands for each entry of an array or object.
_INTEGER_MEMBERS = (
    "scenes.*.nodes.*", "nodes.*.mesh", "nodes.*.skin", "nodes.*.children.*",
    "skins.*.inverseBindMatrices", "skins.*.skeleton", "skins.*.joints.*",
    "buffers.*.byteLength", "bufferViews.*.buffer", "bufferViews.*.byteOffset", "bufferViews.*.byteLength", "bufferViews.*.byteStride",
    "accessors.*.bufferView", "accessors.*.byteOffset", "accessors.*.componentType", "accessors.*.count", "accessors.*.sparse.count",
    "accessors.*.sparse.indices.bufferView", "accessors.*.sparse.indices.byteOffset", "accessors.*.sparse.indices.componentType",
    "accessors.*.sparse.values.bufferView", "accessors.*.sparse.values.byteOffset",
    "meshes.*.primitives.*.indices", "meshes.*.primitives.*.material", "meshes.*.primitives.*.mode",
    "meshes.*.primitives.*.attributes.*", "meshes.*.primitives.*.targets.*.*",
    "animations.*.channels.*.sampler", "animations.*.channels.*.target.node", "animations.*.samplers.*.input", "animations.*.samplers.*.output",
    "images.*.bufferView",
)


def _require_integers(root) -> None:
    for member in _INTEGER_MEMBERS:
        _require_member(root, member.split("."), "")


def int32_of(value, path: str) -> int:
    whole = type(value) is int or (isinstance(value, float) and value.is_integer())
    if not whole or not -0x8000_0000 <= value <= 0x7FFF_FFFF:
        raise AssetFormatError(f"{path} is {getattr(value, 'text', None) or json.dumps(value)}, not a 32-bit integer.")
    return int(value)


# 3.0 and 3e0 are the integer 3, and are stored back as one for the readers.
def _require_member(value, parts: list, path: str):
    if not parts:
        return int32_of(value, path)
    part, rest = parts[0], parts[1:]
    if part == "*" and isinstance(value, list):
        for index, item in enumerate(value):
            value[index] = _require_member(item, rest, f"{path}[{index}]")
    elif isinstance(value, dict):
        for name, item in value.items():
            if part in ("*", name):
                value[name] = _require_member(item, rest, f"{path}.{name}" if path else name)
    return value


def _require_version(root) -> None:
    asset = root.get("asset") if isinstance(root, dict) else None
    version = asset.get("version") if isinstance(asset, dict) else None
    if isinstance(version, str) and version.split(".")[0] == "1":
        raise NotImplementedError(f"glTF version {version}; only 2 is read.")


def _require_readable(root: dict) -> None:
    unreadable = [name for name in root.get("extensionsRequired", ()) if name not in READABLE_EXTENSIONS]
    if unreadable:
        raise NotImplementedError(f"The file requires glTF extensions this library does not read: {', '.join(unreadable)}.")


def _load_buffers(root: dict, glb_binary: bytes | None, base_directory: str | Path | None) -> list[bytes]:
    loaded = []
    for index, buffer in enumerate(root.get("buffers", ())):
        if "uri" in buffer:
            loaded.append(_load_uri(buffer["uri"], base_directory))
        elif index == 0 and glb_binary is not None:
            loaded.append(glb_binary)
        else:
            raise AssetFormatError(f"Buffer {index} has no uri and no GLB binary chunk.")
    return loaded


def _load_uri(uri: str, base_directory: str | Path | None) -> bytes:
    if uri.startswith("data:"):
        marker = uri.find(_BASE64_MARKER)
        if marker < 0:
            raise NotImplementedError("A data URI buffer that is not base64.")
        try:
            return base64_text.decode(uri[marker + len(_BASE64_MARKER):])
        except ValueError as error:
            raise AssetFormatError(f"A data URI buffer is not valid base64: {error}") from error
    if base_directory is None:
        raise AssetFormatError(f"Buffer '{uri}' is a separate file, and no folder was given to find it in.")
    return (Path(base_directory) / unquote(uri)).read_bytes()
