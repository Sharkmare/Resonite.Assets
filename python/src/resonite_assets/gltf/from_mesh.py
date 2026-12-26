from __future__ import annotations

import json
import struct
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError, number_words
from ..conversion import ConversionLoss, LossLedger
from ..meshes import Bone, ColorProfile, Mesh, SubmeshTopology
from .file import BINARY_CHUNK, GLB_MAGIC, JSON_CHUNK, ComponentType
from .to_mesh import flip_reverses

BLENDSHAPE_FRAMES = "blendshape-frames"
COLOUR_PROFILE_ROUNDING = "colour-profile-rounding"
EMPTY_SUBMESH_SLOTS = "empty-submesh-slots"
EMPTY_UV_CHANNELS = "empty-uv-channels"
UV_CHANNELS_3D_4D = "uv-channels-3d-4d"
UV_FLIP_ROUNDING = "uv-flip-rounding"
LOSS_NAMES = (BLENDSHAPE_FRAMES, COLOUR_PROFILE_ROUNDING, EMPTY_SUBMESH_SLOTS, EMPTY_UV_CHANNELS, UV_CHANNELS_3D_4D, UV_FLIP_ROUNDING)

ARRAY_BUFFER_TARGET = 34962
ELEMENT_ARRAY_BUFFER_TARGET = 34963
MAX_JOINTS_IN_UNSIGNED_SHORT = 65536
_COMPONENTS = {"VEC2": 2, "VEC3": 3, "VEC4": 4}
_ONE = np.float32(1)


@dataclass
class MeshGltfOptions:
    allowed_losses: tuple[str, ...] | list[str] = ()
    mesh_name: str = "Mesh"
    # Linear as glTF defines COLOR_0, or sRGB, which the import's second conversion puts right.
    vertex_colour_profile: ColorProfile = ColorProfile.Linear
    # Bakes a joint mirror into the bind pose so the import places it right (negative-scale-node).
    bake_joint_mirrors: bool = True


@dataclass
class MeshGltfConversion:
    glb: bytes
    losses: list[ConversionLoss]


def convert(mesh: Mesh, options: MeshGltfOptions | None = None) -> MeshGltfConversion:
    options = options or MeshGltfOptions()
    if options.vertex_colour_profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {options.vertex_colour_profile.name}.")
    mesh.validate()
    ledger = LossLedger(LOSS_NAMES, options.allowed_losses)
    writer = _GlbWriter()
    attributes: dict[str, int] = {}
    vertex_count = mesh.vertex_count

    attributes["POSITION"] = writer.floats(_mirror(mesh.positions), "VEC3", with_bounds=True)
    if mesh.normals is not None:
        attributes["NORMAL"] = writer.floats(_mirror(mesh.normals), "VEC3")
    if mesh.tangents is not None:
        tangents = mesh.tangents.astype(np.float32).copy()
        tangents[:, 0] = -tangents[:, 0]
        attributes["TANGENT"] = writer.floats(tangents, "VEC4")
    _add_uv_channels(mesh, writer, attributes, ledger)
    if mesh.colors is not None:
        attributes["COLOR_0"] = writer.floats(_gltf_colours(mesh.colors.astype(np.float32), mesh.color_profile, options.vertex_colour_profile), "VEC4")
        if mesh.color_profile != options.vertex_colour_profile:
            ledger.add(COLOUR_PROFILE_ROUNDING, vertex_count)
    if mesh.bone_indices is not None and mesh.bones:
        if len(mesh.bones) > MAX_JOINTS_IN_UNSIGNED_SHORT:
            raise ValueError(f"{len(mesh.bones)} bones; glTF joint indices stop at {MAX_JOINTS_IN_UNSIGNED_SHORT}.")
        outside = np.argwhere((mesh.bone_indices < -1) | (mesh.bone_indices >= len(mesh.bones)))
        if len(outside):
            vertex, slot = outside[0]
            raise AssetFormatError(f"Vertex {vertex} names bone {mesh.bone_indices[vertex, slot]}; the mesh has {len(mesh.bones)} bones.")
        attributes["JOINTS_0"] = writer.unsigned_shorts(np.maximum(mesh.bone_indices, 0).astype(np.uint16))
        attributes["WEIGHTS_0"] = writer.floats(mesh.bone_weights, "VEC4")
    targets = _add_targets(mesh, writer, ledger)

    primitives = []
    for number, submesh in enumerate(mesh.submeshes):
        if submesh is None:
            ledger.add(EMPTY_SUBMESH_SLOTS)
            continue
        indices = np.asarray(submesh.indices).reshape(-1)
        outside = np.flatnonzero((indices < 0) | (indices >= vertex_count))
        if len(outside):
            raise AssetFormatError(f"Submesh {number} index {outside[0]} is {indices[outside[0]]}; the mesh has {vertex_count} vertices.")
        if submesh.topology == SubmeshTopology.Points:
            primitives.append((0, writer.indices(submesh.indices)))
        else:
            # to_mesh reverses (a, b, c) to (c, b, a), so reversing again restores the file's order.
            primitives.append((4, writer.indices(submesh.indices.reshape(-1, 3)[:, ::-1])))
    losses = ledger.require_allowed()
    return MeshGltfConversion(writer.finish(mesh, options.mesh_name, attributes, targets, primitives, options.bake_joint_mirrors), losses)


def write_file(path: str | Path, mesh: Mesh, options: MeshGltfOptions | None = None) -> list[ConversionLoss]:
    conversion = convert(mesh, options)
    Path(path).write_bytes(conversion.glb)
    return conversion.losses


def _mirror(values: np.ndarray) -> np.ndarray:
    mirrored = values.astype(np.float32).reshape(-1, 3).copy()
    mirrored[:, 0] = -mirrored[:, 0]
    return mirrored


def _add_uv_channels(mesh: Mesh, writer: _GlbWriter, attributes: dict[str, int], ledger: LossLedger) -> None:
    stored = [index for index, channel in enumerate(mesh.uv_channels) if channel.stores_data]
    last_stored = stored[-1] if stored else -1
    for index, channel in enumerate(mesh.uv_channels):
        if not channel.stores_data:
            ledger.add(EMPTY_UV_CHANNELS)
            if index < last_stored:
                attributes[f"TEXCOORD_{index}"] = writer.floats(np.zeros((mesh.vertex_count, 2), np.float32), "VEC2")
            continue
        if channel.dimension > 2:
            ledger.add(UV_CHANNELS_3D_4D)
        values = channel.values.astype(np.float32).reshape(-1, channel.dimension)
        v = values[:, 1].copy()
        flipped = _ONE - v
        ledger.add(UV_FLIP_ROUNDING, int(np.count_nonzero(~flip_reverses(v, flipped))))
        attributes[f"TEXCOORD_{index}"] = writer.floats(np.stack([values[:, 0], flipped], axis=1), "VEC2")


def _add_targets(mesh: Mesh, writer: _GlbWriter, ledger: LossLedger) -> list[dict[str, int]]:
    targets = []
    for shape in mesh.blend_shapes:
        if len(shape.frames) != 1 or shape.frames[0].weight != 1:
            ledger.add(BLENDSHAPE_FRAMES)
        target = {}
        if shape.frames:
            frame = shape.frames[-1]
            target["POSITION"] = writer.floats(_mirror(frame.dense(frame.position_deltas, mesh.vertex_count)), "VEC3", with_bounds=True)
            normals = frame.dense(frame.normal_deltas, mesh.vertex_count)
            if normals is not None:
                target["NORMAL"] = writer.floats(_mirror(normals), "VEC3")
            tangents = frame.dense(frame.tangent_deltas, mesh.vertex_count)
            if tangents is not None:
                target["TANGENT"] = writer.floats(_mirror(tangents), "VEC3")
        else:
            target["POSITION"] = writer.floats(np.zeros((mesh.vertex_count, 3), np.float32), "VEC3", with_bounds=True)
        targets.append(target)
    return targets


# Converted with the engine's own ColorProfileHelper.ConvertProfile and ToLinear.
def _gltf_colours(colors: np.ndarray, profile: ColorProfile, file_profile: ColorProfile) -> np.ndarray:
    converted = colors.copy()
    if profile == file_profile:
        return converted
    if file_profile == ColorProfile.sRGB and profile == ColorProfile.Linear:
        converted[:, :3] = linear_to_srgb(colors[:, :3])
    elif file_profile == ColorProfile.sRGB and profile == ColorProfile.sRGBAlpha:
        converted[:, 3] = linear_to_srgb(srgb_to_linear(colors[:, 3]))
    elif file_profile == ColorProfile.Linear and profile == ColorProfile.sRGB:
        converted[:, :3] = srgb_to_linear(colors[:, :3])
    elif file_profile == ColorProfile.Linear and profile == ColorProfile.sRGBAlpha:
        converted = srgb_to_linear(colors)
    else:
        raise NotImplementedError(f"Colour profile {profile}.")
    return converted


def _signed(values: np.ndarray, convert_magnitude) -> np.ndarray:
    values = values.astype(np.float32)
    sign = np.where(values < 0, np.float32(-1), np.float32(1))
    return (convert_magnitude(np.abs(values)) * sign).astype(np.float32)


def linear_to_srgb(values: np.ndarray) -> np.ndarray:
    def magnitude(value: np.ndarray) -> np.ndarray:
        with np.errstate(invalid="ignore"):
            curve = np.power(value, np.float32(5) / np.float32(12)) * np.float32(1.055) - np.float32(0.055)
        return np.where(value >= 1, value, np.where(value <= np.float32(0.0031308), np.float32(12.92) * value, curve))
    return _signed(values, magnitude)


def srgb_to_linear(values: np.ndarray) -> np.ndarray:
    def magnitude(value: np.ndarray) -> np.ndarray:
        with np.errstate(invalid="ignore"):
            curve = np.power((value + np.float32(0.055)) / np.float32(1.055), np.float32(2.4))
        return np.where(value >= 1, value, np.where(value <= np.float32(0.04045), value / np.float32(12.92), curve))
    return _signed(values, magnitude)


# The decimal exponents float.ToString("R") writes without an E.
FIXED_EXPONENTS = (-4, 8)


def _json_string(value: str) -> str:
    return json.dumps(value)


def _json_floats(values) -> str:
    return "[" + ",".join(json_float(value) for value in values) + "]"


# float.ToString("R") as the glTF JSON writes numbers (docs/formats/gltf.md).
def json_float(value) -> str:
    value = np.float32(value)
    if not np.isfinite(value):
        raise AssetFormatError(f"A glTF JSON number cannot be {value}.")
    if value == 0:
        return "-0" if np.signbit(value) else "0"
    mantissa, exponent_text = np.format_float_scientific(value, unique=True, trim="-").split("e")
    sign = "-" if mantissa.startswith("-") else ""
    digits, exponent = mantissa.lstrip("-").replace(".", ""), int(exponent_text)
    if FIXED_EXPONENTS[0] <= exponent <= FIXED_EXPONENTS[1]:
        if exponent >= 0:
            whole, fraction = digits[:exponent + 1].ljust(exponent + 1, "0"), digits[exponent + 1:]
        else:
            whole, fraction = "0", "0" * (-exponent - 1) + digits
        return sign + whole + ("." + fraction if fraction else "")
    scientific = digits[0] + ("." + digits[1:] if len(digits) > 1 else "")
    return f"{sign}{scientific}E{'+' if exponent >= 0 else '-'}{abs(exponent):02d}"


# Enumerable.Min and Max keep the first of equal values, so a zero's sign comes from the data.
def _bounds(rows: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    refused = np.argwhere(~np.isfinite(rows))
    if len(refused):
        element, component = refused[0]
        raise AssetFormatError(f"A glTF accessor's bounds cannot hold NaN or infinity: element {element} component {component} "
                               f"is {number_words(float(rows[element, component]))}.")
    columns = np.arange(rows.shape[1])
    return rows[np.argmin(rows, axis=0), columns], rows[np.argmax(rows, axis=0), columns]


def _json_range(count: int) -> str:
    return "[" + ",".join(str(index) for index in range(count)) + "]"


def _json_object(entries: dict[str, int]) -> str:
    return "{" + ",".join(f"{_json_string(name)}:{value}" for name, value in entries.items()) + "}"


def _mirrored_matrix(matrix: tuple) -> list[float]:
    return [-value if (index // 4 == 0) != (index % 4 == 0) else value for index, value in enumerate(matrix)]


# Negating the joint's own X gives a frame J times diag(-1, 1, 1) that does not mirror.
def _written_inverse_bind(bone: Bone, bake_joint_mirrors: bool) -> list[float]:
    inverse_bind = _mirrored_matrix(bone.bind_pose)
    if not bake_joint_mirrors or _determinant_3x3(inverse_bind) >= 0:
        return inverse_bind
    return [-value for value in inverse_bind[:4]] + inverse_bind[4:]


def _determinant_3x3(m: list[float]) -> float:
    m = [float(value) for value in m]
    return m[0] * (m[5] * m[10] - m[6] * m[9]) - m[1] * (m[4] * m[10] - m[6] * m[8]) + m[2] * (m[4] * m[9] - m[5] * m[8])


def _column_major(row_major: list[float]) -> list[float]:
    return [row_major[row * 4 + column] for column in range(4) for row in range(4)]


# Gauss-Jordan in double precision, rounded to float at the end, or None when singular.
def _inverse(row_major: list[float]) -> list[float] | None:
    augmented = [[float(row_major[row * 4 + column]) for column in range(4)] + [1.0 if row == column else 0.0 for column in range(4)]
                 for row in range(4)]
    for pivot in range(4):
        best = pivot
        for row in range(pivot + 1, 4):
            if abs(augmented[row][pivot]) > abs(augmented[best][pivot]):
                best = row
        if abs(augmented[best][pivot]) < 1e-12:
            return None
        augmented[pivot], augmented[best] = augmented[best], augmented[pivot]
        scale = augmented[pivot][pivot]
        augmented[pivot] = [value / scale for value in augmented[pivot]]
        for row in range(4):
            if row == pivot:
                continue
            factor = augmented[row][pivot]
            augmented[row] = [value - factor * pivot_value for value, pivot_value in zip(augmented[row], augmented[pivot])]
    return [float(np.float32(augmented[row][4 + column])) for row in range(4) for column in range(4)]


class _GlbWriter:
    def __init__(self):
        self._binary = bytearray()
        self._buffer_views: list[str] = []
        self._accessors: list[str] = []

    def floats(self, values: np.ndarray, accessor_type: str, with_bounds: bool = False) -> int:
        components = _COMPONENTS[accessor_type]
        rows = values.astype("<f4").reshape(-1, components)
        view = self._view(rows.tobytes(), ARRAY_BUFFER_TARGET)
        bounds = ""
        if with_bounds and len(rows):
            minimum, maximum = _bounds(rows)
            bounds = f',"min":{_json_floats(minimum)},"max":{_json_floats(maximum)}'
        return self._accessor(f'{{"bufferView":{view},"componentType":{ComponentType.FLOAT},"count":{len(rows)},"type":"{accessor_type}"{bounds}}}')

    def unsigned_shorts(self, values: np.ndarray) -> int:
        view = self._view(values.astype("<u2").tobytes(), ARRAY_BUFFER_TARGET)
        return self._accessor(f'{{"bufferView":{view},"componentType":{ComponentType.UNSIGNED_SHORT},"count":{values.size // 4},"type":"VEC4"}}')

    def indices(self, values: np.ndarray) -> int:
        flat = values.astype("<u4").reshape(-1)
        view = self._view(flat.tobytes(), ELEMENT_ARRAY_BUFFER_TARGET)
        return self._accessor(f'{{"bufferView":{view},"componentType":{ComponentType.UNSIGNED_INT},"count":{flat.size},"type":"SCALAR"}}')

    def inverse_bind_matrices(self, bones: list[Bone], bake_joint_mirrors: bool) -> int:
        values = [value for bone in bones for value in _column_major(_written_inverse_bind(bone, bake_joint_mirrors))]
        view = self._view(np.array(values, "<f4").tobytes(), 0)
        return self._accessor(f'{{"bufferView":{view},"componentType":{ComponentType.FLOAT},"count":{len(bones)},"type":"MAT4"}}')

    def _view(self, data: bytes, target: int) -> int:
        self._pad()
        offset = len(self._binary)
        self._binary += data
        target_json = f',"target":{target}' if target else ""
        self._buffer_views.append(f'{{"buffer":0,"byteOffset":{offset},"byteLength":{len(data)}{target_json}}}')
        return len(self._buffer_views) - 1

    def _pad(self) -> None:
        self._binary += bytes(-len(self._binary) % 4)

    def _accessor(self, text: str) -> int:
        self._accessors.append(text)
        return len(self._accessors) - 1

    def finish(self, mesh: Mesh, mesh_name: str, attributes: dict[str, int], targets: list[dict[str, int]], primitives: list[tuple[int, int]],
               bake_joint_mirrors: bool) -> bytes:
        skinned = mesh.bone_indices is not None and bool(mesh.bones)
        inverse_bind_matrices = self.inverse_bind_matrices(mesh.bones, bake_joint_mirrors) if skinned else None
        self._pad()
        nodes = []
        if skinned:
            for bone in mesh.bones:
                nodes.append(f'{{"name":{_json_string(bone.name)}{_joint_matrix(bone, bake_joint_mirrors)}}}')
        skin_reference = ',"skin":0' if skinned else ""
        nodes.append(f'{{"name":{_json_string(mesh_name)},"mesh":0{skin_reference}}}')

        attribute_json = _json_object(attributes)
        target_json = f',"targets":[{",".join(_json_object(target) for target in targets)}]' if targets else ""
        primitive_json = ",".join(f'{{"attributes":{attribute_json},"indices":{indices},"mode":{mode}{target_json}}}' for mode, indices in primitives)
        extras = f',"extras":{{"targetNames":[{",".join(_json_string(shape.name) for shape in mesh.blend_shapes)}]}}' if targets else ""
        skins = f',"skins":[{{"inverseBindMatrices":{inverse_bind_matrices},"joints":{_json_range(len(mesh.bones))}}}]' if skinned else ""
        text = ('{"asset":{"version":"2.0","generator":"Resonite.Assets"}'
                f',"scene":0,"scenes":[{{"nodes":{_json_range(len(nodes))}}}]'
                f',"nodes":[{",".join(nodes)}]'
                f',"meshes":[{{"name":{_json_string(mesh_name)},"primitives":[{primitive_json}]{extras}}}]'
                + skins
                + f',"accessors":[{",".join(self._accessors)}]'
                f',"bufferViews":[{",".join(self._buffer_views)}]'
                f',"buffers":[{{"byteLength":{len(self._binary)}}}]}}')
        return _container(text.encode("utf-8"), bytes(self._binary))


# A joint node sits at its bind pose so the file opens in bind pose.
def _joint_matrix(bone: Bone, bake_joint_mirrors: bool) -> str:
    joint_to_mesh = _inverse(_written_inverse_bind(bone, bake_joint_mirrors))
    return f',"matrix":{_json_floats(_column_major(joint_to_mesh))}' if joint_to_mesh is not None else ""


def _container(json_bytes: bytes, binary: bytes) -> bytes:
    json_padded = json_bytes + b" " * (-len(json_bytes) % 4)
    binary_padded = binary + bytes(-len(binary) % 4)
    total = 12 + 8 + len(json_padded) + (8 + len(binary_padded) if binary_padded else 0)
    parts = [GLB_MAGIC, struct.pack("<II", 2, total), struct.pack("<II", len(json_padded), JSON_CHUNK), json_padded]
    if binary_padded:
        parts += [struct.pack("<II", len(binary_padded), BINARY_CHUNK), binary_padded]
    return b"".join(parts)
