"""The objects of an FBX document, their names and kinds, and their connections, as Assimp's FBXDocument reads them."""
from __future__ import annotations

import numpy as np

from ..binary import AssetFormatError
from .document import FbxDocument, FbxNode

# Binary files write "Name\0\x01Class", ASCII files "Class::Name"; the import names a node by the Name part.
def object_name(node: FbxNode) -> str:
    full = node.properties[1].value if len(node.properties) > 1 and isinstance(node.properties[1].value, str) else ""
    if "\x00\x01" in full:
        return full[:full.index("\x00\x01")]
    if "::" in full:
        return full[full.index("::") + 2:]
    return full


def object_kind(node: FbxNode) -> str:
    return node.properties[2].value if len(node.properties) > 2 and isinstance(node.properties[2].value, str) else ""


def as_integer(value) -> int | None:
    return int(value) if isinstance(value, (int, np.integer)) and not isinstance(value, bool) else None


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
        connections = document.node("Connections")
        for connection in connections.children if connections is not None else []:
            if connection.name != "C" or len(connection.properties) < 3:
                continue
            child, parent = as_integer(connection.properties[1].value), as_integer(connection.properties[2].value)
            if child is None or parent is None:
                continue
            self._children_of.setdefault(parent, []).append(child)

    def root_children(self) -> list[FbxNode]:
        """The objects connected to the scene root, id 0."""
        return [self._by_id[child] for child in self._children_of.get(0, []) if child in self._by_id]

    def children(self, node: FbxNode) -> list[FbxNode]:
        identifier = self._id_of.get(id(node))
        if identifier is None:
            return []
        return [self._by_id[child] for child in self._children_of.get(identifier, []) if child in self._by_id]
