from __future__ import annotations

import math
from functools import reduce

import numpy as np

from ..binary import AssetFormatError, number_words, loses_its_size, overflows_float32, to_float32
from .scene_types import FbxEngineTransform, FbxRotationOrder, FbxTransformProperties

ORTHOGONALITY_TOLERANCE = 1e-6
_EULER_AXES = {
    FbxRotationOrder.XYZ: (0, 1, 2),
    FbxRotationOrder.XZY: (0, 2, 1),
    FbxRotationOrder.YZX: (1, 2, 0),
    FbxRotationOrder.YXZ: (1, 0, 2),
    FbxRotationOrder.ZXY: (2, 0, 1),
    FbxRotationOrder.ZYX: (2, 1, 0),
}


def identity() -> list[float]:
    return [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0]


# The file lists a matrix column after column, so entry i of the list is row i mod 4, column i div 4.
def from_file_order(listed) -> list[float]:
    matrix = [0.0] * 16
    for index in range(16):
        matrix[index % 4 * 4 + index // 4] = float(listed[index])
    return matrix


def multiply(left: list[float], right: list[float]) -> list[float]:
    product = [0.0] * 16
    for row in range(4):
        for column in range(4):
            total = 0.0
            for inner in range(4):
                total += left[row * 4 + inner] * right[inner * 4 + column]
            product[row * 4 + column] = total
    return product


def translation(offset) -> list[float]:
    return [1.0, 0.0, 0.0, offset[0], 0.0, 1.0, 0.0, offset[1], 0.0, 0.0, 1.0, offset[2], 0.0, 0.0, 0.0, 1.0]


def scaling(factor) -> list[float]:
    return [factor[0], 0.0, 0.0, 0.0, 0.0, factor[1], 0.0, 0.0, 0.0, 0.0, factor[2], 0.0, 0.0, 0.0, 0.0, 1.0]


def axis_rotation(axis: int, degrees: float) -> list[float]:
    radians = degrees * math.pi / 180
    cosine, sine = math.cos(radians), math.sin(radians)
    if axis == 0:
        return [1.0, 0.0, 0.0, 0.0, 0.0, cosine, -sine, 0.0, 0.0, sine, cosine, 0.0, 0.0, 0.0, 0.0, 1.0]
    if axis == 1:
        return [cosine, 0.0, sine, 0.0, 0.0, 1.0, 0.0, 0.0, -sine, 0.0, cosine, 0.0, 0.0, 0.0, 0.0, 1.0]
    return [cosine, -sine, 0.0, 0.0, sine, cosine, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0]


# A transform composes into a matrix, where one infinity or NaN spoils every part.
def require_usable(values, what: str) -> None:
    for value in values:
        if not math.isfinite(value) or loses_its_size(value):
            raise AssetFormatError(f"{what} is {number_words(value)}, and a transform takes numbers that fit a 32-bit float.")


# The first axis the order names turns first, so XYZ is Rz * Ry * Rx.
def euler(degrees, order: FbxRotationOrder) -> list[float]:
    if order not in _EULER_AXES:
        raise NotImplementedError("Spheric XYZ rotation order is not an Euler order, and the import refuses it.")
    matrix = identity()
    for axis in _EULER_AXES[order]:
        matrix = multiply(axis_rotation(axis, degrees[axis]), matrix)
    return matrix


def inverse(matrix: list[float]) -> list[float]:
    augmented = [0.0] * 32
    for row in range(4):
        for column in range(4):
            augmented[row * 8 + column] = matrix[row * 4 + column]
        augmented[row * 8 + 4 + row] = 1.0
    for pivot in range(4):
        best = pivot
        for row in range(pivot + 1, 4):
            if abs(augmented[row * 8 + pivot]) > abs(augmented[best * 8 + pivot]):
                best = row
        if abs(augmented[best * 8 + pivot]) < 1e-300:
            raise AssetFormatError("A matrix with no inverse.")
        for column in range(8):
            augmented[pivot * 8 + column], augmented[best * 8 + column] = augmented[best * 8 + column], augmented[pivot * 8 + column]
        divisor = augmented[pivot * 8 + pivot]
        for column in range(8):
            augmented[pivot * 8 + column] /= divisor
        for row in range(4):
            if row == pivot:
                continue
            factor = augmented[row * 8 + pivot]
            for column in range(8):
                augmented[row * 8 + column] -= factor * augmented[pivot * 8 + column]
    return [augmented[row * 8 + 4 + column] for row in range(4) for column in range(4)]


# T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1, the order FbxNode documents.
def local_matrix(transform: FbxTransformProperties) -> list[float]:
    rotation_pivot = translation(transform.rotation_pivot)
    scaling_pivot = translation(transform.scaling_pivot)
    chain = [
        translation(transform.translation),
        translation(transform.rotation_offset),
        rotation_pivot,
        euler(transform.pre_rotation, FbxRotationOrder.XYZ),
        euler(transform.rotation, transform.rotation_order),
        inverse(euler(transform.post_rotation, FbxRotationOrder.XYZ)),
        inverse(rotation_pivot),
        translation(transform.scaling_offset),
        scaling_pivot,
        scaling(transform.scaling),
        inverse(scaling_pivot),
    ]
    return reduce(multiply, chain, identity())


# Assimp turns the geometric rotation by the node's rotation order, and the engine imports through it.
def geometric_matrix(transform: FbxTransformProperties) -> list[float]:
    return multiply(multiply(translation(transform.geometric_translation), euler(transform.geometric_rotation, transform.rotation_order)),
                    scaling(transform.geometric_scaling))


# The matrix seen across the X mirror, with 0.0 minus a value so a zero stays positive.
def mirror(matrix: list[float]) -> list[float]:
    mirrored = list(matrix)
    for row in range(4):
        for column in range(4):
            if (row == 0) != (column == 0):
                mirrored[row * 4 + column] = 0.0 - mirrored[row * 4 + column]
    return mirrored


def to_engine(file_matrix: list[float]) -> tuple[FbxEngineTransform, bool]:
    return decompose(mirror(file_matrix))


def _dot(first, second) -> float:
    return first[0] * second[0] + first[1] * second[1] + first[2] * second[2]


def _determinant(columns) -> float:
    return (columns[0][0] * (columns[1][1] * columns[2][2] - columns[2][1] * columns[1][2])
            - columns[1][0] * (columns[0][1] * columns[2][2] - columns[2][1] * columns[0][2])
            + columns[2][0] * (columns[0][1] * columns[1][2] - columns[1][1] * columns[0][2]))


# Splits a matrix into position, rotation and scale, and flags columns that are not orthogonal.
def decompose(matrix: list[float]) -> tuple[FbxEngineTransform, bool]:
    columns = [[matrix[0], matrix[4], matrix[8]], [matrix[1], matrix[5], matrix[9]], [matrix[2], matrix[6], matrix[10]]]
    lengths = [math.sqrt(_dot(column, column)) for column in columns]
    if _determinant(columns) < 0:
        lengths[0] = -lengths[0]
    axes = [column if lengths[index] == 0 else [component / lengths[index] for component in column] for index, column in enumerate(columns)]
    sheared = (abs(_dot(axes[0], axes[1])) > ORTHOGONALITY_TOLERANCE or abs(_dot(axes[0], axes[2])) > ORTHOGONALITY_TOLERANCE
               or abs(_dot(axes[1], axes[2])) > ORTHOGONALITY_TOLERANCE)
    if all(math.isfinite(value) for value in matrix):
        for part, values in (("position", (matrix[3], matrix[7], matrix[11])), ("scale", lengths)):
            for value in values:
                if overflows_float32(value) or not math.isfinite(value):
                    raise AssetFormatError(f"A transform's {part} is {number_words(value)}, which does not fit a 32-bit float.")
    position = (to_float32(matrix[3]), to_float32(matrix[7]), to_float32(matrix[11]))
    scale = (to_float32(lengths[0]), to_float32(lengths[1]), to_float32(lengths[2]))
    return FbxEngineTransform(position, quaternion(axes), scale), sheared


# The quaternion of a rotation whose columns are the given unit axes.
def quaternion(axes) -> tuple[float, float, float, float]:
    m00, m10, m20 = axes[0]
    m01, m11, m21 = axes[1]
    m02, m12, m22 = axes[2]
    trace = m00 + m11 + m22
    if trace > 0:
        root = math.sqrt(trace + 1) * 2
        w, x, y, z = root / 4, (m21 - m12) / root, (m02 - m20) / root, (m10 - m01) / root
    elif m00 > m11 and m00 > m22:
        root = math.sqrt(1 + m00 - m11 - m22) * 2
        w, x, y, z = (m21 - m12) / root, root / 4, (m01 + m10) / root, (m02 + m20) / root
    elif m11 > m22:
        root = math.sqrt(1 + m11 - m00 - m22) * 2
        w, x, y, z = (m02 - m20) / root, (m01 + m10) / root, root / 4, (m12 + m21) / root
    else:
        root = math.sqrt(1 + m22 - m00 - m11) * 2
        w, x, y, z = (m10 - m01) / root, (m02 + m20) / root, (m12 + m21) / root, root / 4
    norm = math.sqrt(x * x + y * y + z * z + w * w)
    return to_float32(x / norm), to_float32(y / norm), to_float32(z / norm), to_float32(w / norm)
