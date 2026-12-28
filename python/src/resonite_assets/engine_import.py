from __future__ import annotations

import numpy as np

from .binary import AssetFormatError
from .meshes import normalized_weights

SLOT_COUNT = 4


# ModelImporter.ImportMesh appends "_" until the name is free, as MeshX refuses duplicate shapes.
def unique_name(name: str, taken: set[str]) -> str:
    while name in taken:
        name += "_"
    taken.add(name)
    return name


# BoneBinding.AddBone, Sort and FillInEmpty(0) as ImportMesh, rescaling only a trimmed vertex.
def _engine_binding(influences: list[tuple[int, float]]) -> tuple[list[int], list[float]]:
    bones = [-1] * SLOT_COUNT
    weights = [0.0] * SLOT_COUNT
    for joint, weight in influences:
        smallest = min(range(SLOT_COUNT), key=lambda slot: (weights[slot], slot))
        if weight > weights[smallest]:
            bones[smallest] = joint
            weights[smallest] = weight
    swapped = True
    while swapped:
        swapped = False
        for slot in range(SLOT_COUNT - 1):
            if weights[slot] < weights[slot + 1]:
                bones[slot], bones[slot + 1] = bones[slot + 1], bones[slot]
                weights[slot], weights[slot + 1] = weights[slot + 1], weights[slot]
                swapped = True
    return bones, weights


def engine_bindings(influences: list[list[tuple[int, float]]], renormalize_trimmed: bool,
                    first_vertex: int = 0) -> tuple[np.ndarray, np.ndarray, int]:
    """Bone indices and weights for every vertex, and how many vertices had more than four influences."""
    count = len(influences)
    indices = np.empty((count, SLOT_COUNT), np.int32)
    weights = np.empty((count, SLOT_COUNT), np.float32)
    trimmed = np.array([len(vertex_influences) > SLOT_COUNT for vertex_influences in influences], bool)
    for vertex, vertex_influences in enumerate(influences):
        indices[vertex], weights[vertex] = _engine_binding(vertex_influences)
    if renormalize_trimmed:
        with np.errstate(over="ignore"):
            totals = ((weights[:, 0] + weights[:, 1]) + weights[:, 2]) + weights[:, 3]
        refused = np.flatnonzero(trimmed & (totals == np.inf))
        if len(refused):
            raise AssetFormatError(f"Vertex {first_vertex + refused[0]} has kept weights summing to infinity, so they cannot be renormalised.")
        weights[trimmed] = normalized_weights(weights[trimmed])
    unbound = np.all(indices < 0, axis=1)
    indices[unbound, 0] = 0
    weights[unbound, 0] = 1
    return indices, weights, int(trimmed.sum())


# The engine's X mirror diag(-1, 1, 1, 1) negates row 0 and column 0, leaving the corner.
def mirrored_column_major(column_major: np.ndarray, index: int) -> tuple:
    elements = []
    for row in range(4):
        for column in range(4):
            value = float(column_major[index * 16 + column * 4 + row])
            elements.append(-value if (row == 0) != (column == 0) else value)
    return tuple(elements)
