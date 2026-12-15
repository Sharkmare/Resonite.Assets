# The objects of an FBX document, their names and kinds, and the connections between them, as Assimp's
# FBXDocument reads them. Shared by the mesh converter and the import check.
from __future__ import annotations

import numpy as np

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


# The objects of an FBX document and the connections between them. An object is a child of Objects whose first
# property is its id; a connection "C" names a child id, then a parent id, and children keep the order the file lists.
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

    def children(self, node: FbxNode) -> list[FbxNode]:
        identifier = self._id_of.get(id(node))
        if identifier is None:
            return []
        return [self._by_id[child] for child in self._children_of.get(identifier, []) if child in self._by_id]
