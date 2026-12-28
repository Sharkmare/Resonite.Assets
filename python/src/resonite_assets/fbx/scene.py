from __future__ import annotations

import numpy as np

from ..binary import AssetFormatError, number_words, overflows_float32
from .document import FbxDocument, FbxNode

# The import names a node by the Name of `Name\0\x01Class` (binary) or `Class::Name` (ASCII).
def object_name(node: FbxNode) -> str:
    full = node.properties[1].value if len(node.properties) > 1 and isinstance(node.properties[1].value, str) else ""
    if "\x00\x01" in full:
        return full[:full.index("\x00\x01")]
    if "::" in full:
        return full[full.index("::") + 2:]
    return full


# Assimp keeps the class prefix of an empty name and calls a nameless channel or shape AnimMesh.
def imported_shape_name(node: FbxNode) -> str:
    full = node.properties[1].value if len(node.properties) > 1 and isinstance(node.properties[1].value, str) else ""
    if "\x00\x01" in full:
        name, _, class_name = full.partition("\x00\x01")
        full = f"{class_name}::{name}"
    if not full:
        return "AnimMesh"
    return object_name(node) or full


def object_kind(node: FbxNode) -> str:
    return node.properties[2].value if len(node.properties) > 2 and isinstance(node.properties[2].value, str) else ""


def as_integer(value) -> int | None:
    return int(value) if isinstance(value, (int, np.integer)) and not isinstance(value, bool) else None


def as_text(value) -> str | None:
    return value if isinstance(value, str) else None


def as_number(value) -> float | None:
    return float(value) if isinstance(value, (int, float, np.integer, np.floating)) and not isinstance(value, bool) else None


def vector3_property(node: FbxNode, name: str) -> tuple[float, float, float] | None:
    """A three-number Properties70 property such as "Lcl Scaling", or None when unset."""
    properties = node.child("Properties70")
    for entry in properties.children if properties is not None else []:
        if entry.name == "P" and len(entry.properties) >= 7 and entry.properties[0].value == name:
            values = [as_number(entry.properties[index].value) for index in range(4, 7)]
            if any(value is None for value in values):
                raise AssetFormatError(f"Property '{name}' is not three numbers.")
            return values[0], values[1], values[2]
    return None


def number_property(node: FbxNode, name: str) -> float | None:
    properties = node.child("Properties70")
    for entry in properties.children if properties is not None else []:
        if entry.name == "P" and len(entry.properties) >= 5 and entry.properties[0].value == name:
            return as_number(entry.properties[4].value)
    return None


INT32_MIN = -0x80000000
INT32_MAX = 0x7FFFFFFF


def node_text(node: FbxNode | None) -> str | None:
    return node.properties[0].value if node is not None and node.properties and isinstance(node.properties[0].value, str) else None


def node_integer(node: FbxNode | None) -> int | None:
    return as_integer(node.properties[0].value) if node is not None and node.properties else None


def node_doubles(node: FbxNode | None, what: str) -> np.ndarray | None:
    if node is None or not node.properties:
        return None
    values = node.properties[0].value
    if not isinstance(values, np.ndarray) or values.dtype == np.bool_:
        raise AssetFormatError(f"{what} is not a number array.")
    values = values.astype(np.float64)
    # A float would hold such a number as infinity.
    refused = np.flatnonzero([overflows_float32(value) for value in values.tolist()])
    if len(refused):
        raise AssetFormatError(f"{what} value {refused[0]} is {number_words(float(values[refused[0]]))}, which does not fit a 32-bit float.")
    return values


def node_ints(node: FbxNode | None, what: str) -> np.ndarray | None:
    if node is None or not node.properties:
        return None
    values = node.properties[0].value
    if not isinstance(values, np.ndarray) or values.dtype.kind != "i":
        raise AssetFormatError(f"{what} is not an integer array.")
    if values.size and (values.min() < INT32_MIN or values.max() > INT32_MAX):
        raise AssetFormatError(f"{what} is not an integer array.")
    return values.astype(np.int64)


TICKS_PER_SECOND = 46186158000.0


def required_id(node: FbxNode, article: str) -> int:
    identifier = as_integer(node.properties[0].value) if node.properties else None
    if identifier is None:
        raise AssetFormatError(f"{article} {node.name} has no id.")
    return identifier


def mesh_geometries(scene: "FbxScene", model: FbxNode):
    return (child for child in scene.children(model) if child.name == "Geometry" and object_kind(child) == "Mesh")


# Children keep the order the file's connections list them in.
class FbxScene:
    def __init__(self, document: FbxDocument):
        objects_node = document.node("Objects")
        self.objects = objects_node.children if objects_node is not None else []
        self._by_id: dict[int, FbxNode] = {}
        self._id_of: dict[int, int] = {}
        for node in self.objects:
            identifier = as_integer(node.properties[0].value) if node.properties else None
            if identifier is None:
                continue
            self._by_id.setdefault(identifier, node)
            self._id_of.setdefault(id(node), identifier)
        self._children_of: dict[int, list[int]] = {}
        self._properties_of: dict[int, list[tuple[int, str]]] = {}
        connections = document.node("Connections")
        for connection in connections.children if connections is not None else []:
            if connection.name != "C" or len(connection.properties) < 3:
                continue
            child, parent = as_integer(connection.properties[1].value), as_integer(connection.properties[2].value)
            if child is None or parent is None:
                continue
            self._children_of.setdefault(parent, []).append(child)
            if connection.properties[0].value == "OP" and len(connection.properties) >= 4 and isinstance(connection.properties[3].value, str):
                self._properties_of.setdefault(parent, []).append((child, connection.properties[3].value))

    def find(self, identifier: int) -> FbxNode | None:
        return self._by_id.get(identifier)

    def root_children(self) -> list[FbxNode]:
        """The objects connected to the scene root, id 0."""
        return [self._by_id[child] for child in self._children_of.get(0, []) if child in self._by_id]

    def property_children(self, node: FbxNode) -> list[tuple[FbxNode, str]]:
        identifier = self._id_of.get(id(node))
        return [(self._by_id[child], name) for child, name in self._properties_of.get(identifier, []) if child in self._by_id]

    def children(self, node: FbxNode) -> list[FbxNode]:
        identifier = self._id_of.get(id(node))
        if identifier is None:
            return []
        return [self._by_id[child] for child in self._children_of.get(identifier, []) if child in self._by_id]
