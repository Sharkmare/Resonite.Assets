from __future__ import annotations

import enum
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from ..conversion import ConversionLoss, LossLedger
from ..engine_import import SLOT_COUNT, engine_bindings, mirrored_column_major, unique_name
from ..meshes import BlendShape, BlendShapeFrame, Bone, ColorProfile, Mesh, Submesh, SubmeshTopology, UvChannel
from ..values import FLOAT4X4_IDENTITY
from .file import GltfFile, name_of

INT32_MAX = 0x7FFFFFFF

BONE_INFLUENCES_OVER_4 = "bone-influences-over-4"
COLOUR_SETS_BEYOND_FIRST = "colour-sets-beyond-first"
CUSTOM_ATTRIBUTES = "custom-attributes"
LINE_PRIMITIVES = "line-primitives"
MORPH_TARGET_ATTRIBUTES = "morph-target-attributes"
TANGENT_HANDEDNESS = "tangent-handedness"
UNSKINNED_JOINTS = "unskinned-joints"
UV_FLIP_ROUNDING = "uv-flip-rounding"
LOSS_NAMES = (BONE_INFLUENCES_OVER_4, COLOUR_SETS_BEYOND_FIRST, CUSTOM_ATTRIBUTES, LINE_PRIMITIVES,
              MORPH_TARGET_ATTRIBUTES, TANGENT_HANDEDNESS, UNSKINNED_JOINTS, UV_FLIP_ROUNDING)

POINTS_MODE = 0
TRIANGLES_MODE = 4
STRIP_MODE = 5
FAN_MODE = 6
_KEPT_MODES = (POINTS_MODE, TRIANGLES_MODE, STRIP_MODE, FAN_MODE)
_ONE = np.float32(1)
_WHITE = (1.0, 1.0, 1.0, 1.0)
_SCAN_STRIDE = 1 << 16


class BoneInfluenceTrim(enum.Enum):
    # The four largest influences, scaled to sum to one as the engine's BoneBinding.Normalize does.
    RENORMALIZE = "renormalize"
    # The four largest influences with their weights unchanged.
    KEEP_WEIGHTS = "keep-weights"


@dataclass
class GltfMeshOptions:
    mesh_index: int | None = None
    mesh_name: str | None = None
    allowed_losses: tuple[str, ...] | list[str] = ()
    influence_trim: BoneInfluenceTrim = BoneInfluenceTrim.RENORMALIZE
    # Linear keeps glTF's colours as authored, and sRGB gives the import's twice-linearised ones.
    vertex_colour_profile: ColorProfile = ColorProfile.Linear
    # Leaves out the vertices no point, line or triangle uses and reads only the rest.
    leave_out_unused_vertices: bool = False


@dataclass
class GltfMeshConversion:
    mesh: Mesh
    losses: list[ConversionLoss]
    warnings: list[str] = field(default_factory=list)
    unused_vertices_left_out: int = 0


def convert_file(path: str | Path, options: GltfMeshOptions | None = None) -> GltfMeshConversion:
    return convert(GltfFile.read_file(path), options)


def convert(file: GltfFile, options: GltfMeshOptions | None = None) -> GltfMeshConversion:
    options = options or GltfMeshOptions()
    if options.vertex_colour_profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {options.vertex_colour_profile.name}.")
    ledger = LossLedger(LOSS_NAMES, options.allowed_losses)
    mesh_index = _select_mesh(file, options)
    mesh_element = file.item("meshes", mesh_index)
    placement = file._placement(mesh_index)
    skin, skins_disagree = placement.skin, placement.skins_disagree

    builder = _MeshBuilder(file, mesh_element, skin, ledger, options)
    for primitive in mesh_element["primitives"]:
        builder.add_primitive(primitive)
    mesh = builder.build(target_names(mesh_element))
    if mesh.colors is not None:
        mesh.color_profile = options.vertex_colour_profile
    mesh.validate()

    losses = ledger.require_allowed()
    return GltfMeshConversion(mesh, losses, _scene_warnings(file, mesh_index, mesh_element, skins_disagree), builder.left_out)


def _select_mesh(file: GltfFile, options: GltfMeshOptions) -> int:
    count = file.count("meshes")
    if options.mesh_index is not None:
        if 0 <= options.mesh_index < count:
            return options.mesh_index
        raise ValueError(f"Mesh {options.mesh_index} does not exist; the file has {count}.")
    if options.mesh_name is not None:
        matches = [candidate for candidate in range(count) if name_of(file.item("meshes", candidate)) == options.mesh_name]
        if len(matches) == 1:
            return matches[0]
        raise ValueError(f"{len(matches)} meshes are named '{options.mesh_name}'.")
    if count == 1:
        return 0
    if count == 0:
        raise AssetFormatError("The file has no meshes.")
    listed = ", ".join(f"{candidate}: '{name_of(file.item('meshes', candidate))}'" for candidate in range(count))
    raise ValueError(f"The file has {count} meshes ({listed}); choose one by index or name.")


def target_names(mesh: dict) -> list[str]:
    extras = mesh.get("extras")
    if not isinstance(extras, dict) or "targetNames" not in extras:
        return []
    return [name or "" for name in extras["targetNames"]]


def _scene_warnings(file: GltfFile, mesh_index: int, mesh: dict, skins_disagree: bool) -> list[str]:
    dropped = []

    def count(amount: int, singular: str, plural: str) -> None:
        if amount > 0:
            dropped.append(f"{amount} {singular if amount == 1 else plural}")

    count(file.count("materials"), "material", "materials")
    count(file.count("textures"), "texture", "textures")
    count(file.count("animations"), "animation", "animations")
    count(file.count("meshes") - 1, "other mesh", "other meshes")
    count(file.count("cameras"), "camera", "cameras")
    count(file.count("nodes") - file._placement(mesh_index).bare_holders, "node with its transform", "nodes with their transforms")
    lights = file.root.get("extensions", {}).get("KHR_lights_punctual", {}).get("lights")
    if lights is not None:
        count(len(lights), "light", "lights")
    if "weights" in mesh:
        count(len(mesh["weights"]), "default blendshape weight", "default blendshape weights")
    warnings = []
    if dropped:
        warnings.append(f"Mesh {mesh_index} is converted alone; the file's {', '.join(dropped)} are not part of a MeshX. "
                        "A working Resonite item is a saved object (BRSON) or a ResonitePackage, which carry them.")
    if skins_disagree:
        warnings.append(f"Mesh {mesh_index} is used by nodes with different skins; the first skin is used.")
    return warnings


def _mirror(values: np.ndarray) -> np.ndarray:
    mirrored = values.reshape(-1, 3).copy()
    mirrored[:, 0] = -mirrored[:, 0]
    return mirrored


def _cross(a: np.ndarray, b: np.ndarray) -> np.ndarray:
    return np.stack([a[:, 1] * b[:, 2] - a[:, 2] * b[:, 1],
                     a[:, 2] * b[:, 0] - a[:, 0] * b[:, 2],
                     a[:, 0] * b[:, 1] - a[:, 1] * b[:, 0]], axis=1)


# Assimp stores the bitangent as `cross(N, T) * w`, which the engine mirrors and recovers w from.
def _engine_tangents(normals: np.ndarray, tangents: np.ndarray) -> np.ndarray:
    normal = normals.reshape(-1, 3)
    tangent = tangents.reshape(-1, 4)
    handedness = tangent[:, 3]
    bitangent = _cross(normal, tangent[:, :3]) * handedness[:, None]
    engine_cross = _cross(_mirror(normal), _mirror(tangent[:, :3]))
    mirrored_bitangent = _mirror(bitangent)
    dot = engine_cross[:, 0] * mirrored_bitangent[:, 0] + engine_cross[:, 1] * mirrored_bitangent[:, 1] + engine_cross[:, 2] * mirrored_bitangent[:, 2]
    return np.concatenate([_mirror(tangent[:, :3]), np.where(dot <= 0, _ONE, -_ONE).astype(np.float32)[:, None]], axis=1)


# The importer stores 1 - V, and floats near 1 are coarser, so some V values do not come back.
def flip_reverses(original: np.ndarray, flipped: np.ndarray) -> np.ndarray:
    return (_ONE - flipped).view(np.int32) == original.view(np.int32)


def _triangles(indices: np.ndarray, mode: int) -> np.ndarray:
    if mode == TRIANGLES_MODE:
        if len(indices) % 3:
            raise AssetFormatError(f"A triangle primitive has {len(indices)} indices.")
        return indices.reshape(-1, 3)
    starts = np.arange(max(len(indices) - 2, 0))
    if mode == STRIP_MODE:
        even = starts % 2 == 0
        return np.stack([indices[starts], np.where(even, indices[starts + 1], indices[starts + 2]),
                         np.where(even, indices[starts + 2], indices[starts + 1])], axis=1)
    starts = starts + 1
    return np.stack([indices[starts], indices[starts + 1], np.full(len(starts), indices[0] if len(indices) else 0, indices.dtype)], axis=1)


def _known_attribute(name: str, texcoord_count: int, skin_set_count: int) -> bool:
    if name in ("POSITION", "NORMAL", "TANGENT", "COLOR_0") or name.startswith("COLOR_"):
        return True
    for prefix, limit in (("TEXCOORD_", texcoord_count), ("JOINTS_", skin_set_count), ("WEIGHTS_", skin_set_count)):
        if name.startswith(prefix):
            number = _channel_number(name[len(prefix):])
            return number is not None and number < limit
    return False


# ASCII digits only, so every language reads the same names: no sign, spaces or other scripts' digits.
def _channel_number(suffix: str) -> int | None:
    if not suffix or any(character not in "0123456789" for character in suffix):
        return None
    number = int(suffix)
    return number if number <= INT32_MAX else None


# Primitives that name the same accessor for every attribute and morph target share their vertices.
def _vertex_key(primitive: dict) -> str:
    def pairs(attributes: dict) -> str:
        return ",".join(sorted(f"{name}={accessor}" for name, accessor in attributes.items()))
    return pairs(primitive["attributes"]) + ";" + "|".join(pairs(target) for target in primitive.get("targets", ()))


# BoneBinding.AddBone, Sort, FillInEmpty(0), rescaling only a trimmed vertex (docs/formats/gltf.md).
def _require_joints(influences: list[list[tuple[int, float]]], first_vertex: int, joint_count: int) -> None:
    for vertex, vertex_influences in enumerate(influences, first_vertex):
        if any(joint >= joint_count for joint, _ in vertex_influences):
            highest = max(joint for joint, _ in vertex_influences)
            raise AssetFormatError(f"Vertex {vertex} names joint {highest}; the skin has {joint_count}.")


# Every element of an accessor, in pieces small enough to hold one at a time.
def _stretches(count: int):
    for start in range(0, count, _SCAN_STRIDE):
        yield np.arange(start, min(start + _SCAN_STRIDE, count), dtype=np.int64)


@dataclass
class _VertexBlock:
    positions: np.ndarray
    normals: np.ndarray | None
    tangents: np.ndarray | None
    colors: np.ndarray | None
    uv_channels: list[np.ndarray]
    influences: list[list[tuple[int, float]]]


@dataclass
class _TargetBlock:
    start: int
    positions: np.ndarray | None
    normals: np.ndarray | None
    tangents: np.ndarray | None


class _MeshBuilder:
    def __init__(self, file: GltfFile, mesh: dict, skin: int | None, ledger: LossLedger, options: GltfMeshOptions):
        self._file = file
        self._mesh = mesh
        self._skin = skin
        self._ledger = ledger
        self._influence_trim = options.influence_trim
        self._leave_out = options.leave_out_unused_vertices
        # The vertices of the set being read that are used, or None for all of them.
        self._picked: np.ndarray | None = None
        self._picked_by_key: dict[str, np.ndarray | None] = {}
        self._primitives_by_key: dict[str, list[dict]] | None = None
        self._index_reads: dict[int, np.ndarray] = {}
        # Skinned vertex sets: first vertex number with nothing left out, count, skin accessors.
        self._skinned: list[tuple[int, int, list[tuple[int, int]]]] = []
        self._full_vertex_count = 0
        self.left_out = 0
        self._blocks: list[_VertexBlock] = []
        self._vertex_count = 0
        self._targets: list[list[_TargetBlock]] = []
        self._submeshes: list[Submesh] = []
        self._shared_vertex_base: dict[str, int] = {}
        self._any_joints = False

    def add_primitive(self, primitive: dict) -> None:
        mode = primitive.get("mode", TRIANGLES_MODE)
        if mode not in _KEPT_MODES:
            self._ledger.add(LINE_PRIMITIVES)
            return
        attributes = primitive["attributes"]
        key = _vertex_key(primitive)
        vertex_base = self._shared_vertex_base.get(key)
        if vertex_base is None:
            vertex_base = self._vertex_count
            self._shared_vertex_base[key] = vertex_base
            self._picked = self._used_by(key, self._file.accessor_count(attributes["POSITION"])) if self._leave_out else None
            self._picked_by_key[key] = self._picked
            self._add_vertices(attributes)
            self._add_targets(primitive, vertex_base)
        vertex_count = self._file.accessor_count(attributes["POSITION"])
        indices = (self._indices(primitive["indices"]) if "indices" in primitive
                   else np.arange(vertex_count, dtype=np.uint32))
        if np.any(indices >= vertex_count):
            raise AssetFormatError(f"A primitive index is outside its {vertex_count} vertices.")
        indices = indices.astype(np.int64)
        picked = self._picked_by_key[key]
        if picked is not None:
            indices = np.searchsorted(picked, indices)
        if mode == POINTS_MODE:
            self._submeshes.append(Submesh(SubmeshTopology.Points, (vertex_base + indices).astype(np.int32)))
        else:
            # Assimp's FlipWindingOrder reverses every face, so (a, b, c) becomes (c, b, a).
            reversed_triangles = _triangles(indices, mode)[:, ::-1]
            self._submeshes.append(Submesh(SubmeshTopology.Triangles, (vertex_base + reversed_triangles).reshape(-1).astype(np.int32)))

    def _indices(self, accessor: int) -> np.ndarray:
        if not self._leave_out:
            return self._file.read_unsigned(accessor)
        if accessor not in self._index_reads:
            self._index_reads[accessor] = self._file.read_unsigned(accessor)
        return self._index_reads[accessor]

    # Every primitive sharing the vertices counts, lines too, though MeshX leaves lines out.
    def _used_by(self, key: str, vertex_count: int) -> np.ndarray | None:
        used = [np.zeros(0, np.int64)]
        if self._primitives_by_key is None:
            self._primitives_by_key = {}
            for primitive in self._mesh["primitives"]:
                if "attributes" in primitive:
                    self._primitives_by_key.setdefault(_vertex_key(primitive), []).append(primitive)
        for primitive in self._primitives_by_key[key]:
            if "indices" not in primitive:
                return None
            try:
                indices = self._indices(primitive["indices"]).astype(np.int64)
            except AssetFormatError:
                # A line primitive's indices were never read before, so damage in them refuses nothing.
                if primitive.get("mode", TRIANGLES_MODE) in _KEPT_MODES:
                    raise
                continue
            used.append(indices[indices < vertex_count])
        picked = np.unique(np.concatenate(used))
        return None if len(picked) == vertex_count else picked

    # An accessor shorter or wider than the primitive's vertices is refused instead of read past.
    def _read(self, attributes: dict, name: str, vertex_count: int, *components: int) -> np.ndarray | None:
        if name not in attributes:
            return None
        self._require_shape(attributes[name], name, vertex_count, components)
        return self._file.read_floats(attributes[name], self._picked)

    def _require_shape(self, accessor: int, name: str, vertex_count: int, components: tuple[int, ...]) -> None:
        count = self._file.accessor_count(accessor)
        if count != vertex_count:
            raise AssetFormatError(f"{name} has {count} elements; POSITION has {vertex_count}.")
        found = self._file.accessor_components(accessor)
        if found not in components:
            raise AssetFormatError(f"{name} has {found} components; expected {' or '.join(map(str, components))}.")

    def _add_vertices(self, attributes: dict) -> None:
        count = self._file.accessor_count(attributes["POSITION"])
        position = self._read(attributes, "POSITION", count, 3)
        normal = self._read(attributes, "NORMAL", count, 3)
        tangent = None if normal is None else self._read(attributes, "TANGENT", count, 4)
        color = self._read(attributes, "COLOR_0", count, 3, 4)
        texcoords = []
        while (values := self._read(attributes, f"TEXCOORD_{len(texcoords)}", count, 2)) is not None:
            texcoords.append(values.reshape(-1, 2))
        skin_sets = []
        skin_accessors = []
        while f"JOINTS_{len(skin_sets)}" in attributes and f"WEIGHTS_{len(skin_sets)}" in attributes:
            set_name = len(skin_sets)
            self._require_shape(attributes[f"JOINTS_{set_name}"], f"JOINTS_{set_name}", count, (SLOT_COUNT,))
            weights = self._read(attributes, f"WEIGHTS_{set_name}", count, SLOT_COUNT).reshape(-1, SLOT_COUNT)
            infinite = self._first_not_finite(attributes[f"WEIGHTS_{set_name}"], count, weights)
            if infinite is not None:
                raise AssetFormatError(f"Vertex {infinite} has a weight that is not finite; weights must be finite.")
            skin_sets.append((self._file.read_unsigned(attributes[f"JOINTS_{set_name}"], self._picked).reshape(-1, SLOT_COUNT), weights))
            skin_accessors.append((attributes[f"JOINTS_{set_name}"], attributes[f"WEIGHTS_{set_name}"]))
        self._count_unsupported_attributes(attributes, len(texcoords), len(skin_sets))
        if skin_sets and self._skin is None:
            self._ledger.add(UNSKINNED_JOINTS)
            skin_sets = []
            skin_accessors = []
        self._any_joints |= bool(skin_sets)
        rows = count if self._picked is None else len(self._picked)
        self.left_out += count - rows
        if self._leave_out and skin_accessors:
            self._skinned.append((self._full_vertex_count, count, skin_accessors))
        self._full_vertex_count += count

        tangents = None
        if tangent is not None:
            tangents = _engine_tangents(normal, tangent)
            self._ledger.add(TANGENT_HANDEDNESS, int(np.count_nonzero(tangents[:, 3] != tangent.reshape(-1, 4)[:, 3])))
        colors = None
        if color is not None:
            if self._file.accessor_components(attributes["COLOR_0"]) == 4:
                colors = color.reshape(-1, 4)
            else:
                colors = np.concatenate([color.reshape(-1, 3), np.ones((rows, 1), np.float32)], axis=1)
        uv_channels = []
        for texcoord in texcoords:
            flipped = np.stack([texcoord[:, 0], _ONE - texcoord[:, 1]], axis=1)
            self._ledger.add(UV_FLIP_ROUNDING, int(np.count_nonzero(~flip_reverses(texcoord[:, 1].copy(), flipped[:, 1].copy()))))
            uv_channels.append(flipped)
        self._blocks.append(_VertexBlock(
            positions=_mirror(position),
            normals=None if normal is None else _mirror(normal),
            tangents=tangents,
            colors=colors,
            uv_channels=uv_channels,
            influences=[self._influences(skin_sets, vertex) for vertex in range(rows)]))
        self._vertex_count += rows

    def _first_not_finite(self, weights_accessor: int, count: int, read: np.ndarray) -> int | None:
        if not self._leave_out:
            infinite = np.flatnonzero(~np.isfinite(read).all(axis=1))
            return int(infinite[0]) if len(infinite) else None
        key = ("not-finite", weights_accessor)
        if key not in self._file.skin_set_values:
            found = None
            for elements in _stretches(count):
                infinite = np.flatnonzero(~np.isfinite(self._file.read_floats(weights_accessor, elements).reshape(-1, SLOT_COUNT)).all(axis=1))
                if len(infinite):
                    found = int(elements[infinite[0]])
                    break
            self._file.skin_set_values[key] = found
        return self._file.skin_set_values[key]

    # The highest joint a positive weight names and whether a weight is large enough to overflow a sum.
    def _joint_values(self, accessors: tuple[int, int], count: int) -> tuple[int, bool]:
        if accessors not in self._file.skin_set_values:
            highest, huge = -1, False
            for elements in _stretches(count):
                weights = self._file.read_floats(accessors[1], elements)
                joints = self._file.read_unsigned(accessors[0], elements)
                positive = weights > 0
                if positive.any():
                    highest = max(highest, int(joints[positive].max()))
                    huge |= bool(weights[positive].max() > np.finfo(np.float32).max / 16)
            self._file.skin_set_values[accessors] = (highest, huge)
        return self._file.skin_set_values[accessors]

    # Refuses in vertex order what a vertex left out would have been refused for.
    def _require_bindable(self, joint_count: int) -> None:
        def stretches(accessors: list[tuple[int, int]], count: int):
            for elements in _stretches(count):
                sets = [(self._file.read_unsigned(joints, elements).reshape(-1, SLOT_COUNT),
                         self._file.read_floats(weights, elements).reshape(-1, SLOT_COUNT)) for joints, weights in accessors]
                yield int(elements[0]), [self._influences(sets, row) for row in range(len(elements))]

        for start, count, accessors in self._skinned:
            if any(self._joint_values(pair, count)[0] >= joint_count for pair in accessors):
                for first, influences in stretches(accessors, count):
                    _require_joints(influences, start + first, joint_count)
        if self._influence_trim != BoneInfluenceTrim.RENORMALIZE:
            return
        for start, count, accessors in self._skinned:
            if any(self._joint_values(pair, count)[1] for pair in accessors):
                for first, influences in stretches(accessors, count):
                    engine_bindings(influences, True, start + first)

    def _count_unsupported_attributes(self, attributes: dict, texcoord_count: int, skin_set_count: int) -> None:
        for name in attributes:
            if name.startswith("COLOR_") and name != "COLOR_0":
                self._ledger.add(COLOUR_SETS_BEYOND_FIRST)
            elif name.startswith("_") or not _known_attribute(name, texcoord_count, skin_set_count):
                self._ledger.add(CUSTOM_ATTRIBUTES)

    # Assimp adds every positive influence in joint order, and BoneBinding.AddBone keeps four.
    @staticmethod
    def _influences(skin_sets: list[tuple[np.ndarray, np.ndarray]], vertex: int) -> list[tuple[int, float]]:
        found = []
        for joints, weights in skin_sets:
            for slot in range(SLOT_COUNT):
                weight = weights[vertex, slot]
                if weight > 0:
                    found.append((int(joints[vertex, slot]), float(weight)))
        return sorted(found, key=lambda influence: influence[0])

    def _add_targets(self, primitive: dict, vertex_base: int) -> None:
        count = self._file.accessor_count(primitive["attributes"]["POSITION"])
        primitive_targets = primitive.get("targets", [])
        while len(self._targets) < len(primitive_targets):
            self._targets.append([])
        for index, blocks in enumerate(self._targets):
            attributes = primitive_targets[index] if index < len(primitive_targets) else {}
            for name in attributes:
                if name not in ("POSITION", "NORMAL", "TANGENT"):
                    self._ledger.add(MORPH_TARGET_ATTRIBUTES)
            mirrored = {name: _mirror(values) for name in ("POSITION", "NORMAL", "TANGENT")
                        if (values := self._read(attributes, name, count, 3)) is not None}
            blocks.append(_TargetBlock(vertex_base, mirrored.get("POSITION"), mirrored.get("NORMAL"), mirrored.get("TANGENT")))

    def build(self, target_names: list[str]) -> Mesh:
        mesh = Mesh(positions=self._stacked(lambda block: block.positions, 3, 0.0))
        if any(block.normals is not None for block in self._blocks):
            mesh.normals = self._stacked(lambda block: block.normals, 3, 0.0)
        if any(block.tangents is not None for block in self._blocks):
            mesh.tangents = self._stacked(lambda block: block.tangents, 4, 0.0)
        if any(block.colors is not None for block in self._blocks):
                        mesh.colors = self._stacked(lambda block: block.colors, 4, _WHITE)
        for channel in range(max((len(block.uv_channels) for block in self._blocks), default=0)):
            values = self._stacked(lambda block: block.uv_channels[channel] if channel < len(block.uv_channels) else None, 2, 0.0)
            mesh.uv_channels.append(UvChannel(2, values.reshape(-1)))
        mesh.submeshes.extend(self._submeshes)
        if self._skin is not None and self._any_joints:
            self._add_skin(mesh, self._skin)
        taken: set[str] = set()
        for index, blocks in enumerate(self._targets):
            name = unique_name(target_names[index] if index < len(target_names) else "", taken)
            mesh.blend_shapes.append(self._blend_shape(blocks, name))
        return mesh

    def _stacked(self, select, columns: int, fill) -> np.ndarray:
        parts = []
        for block in self._blocks:
            values = select(block)
            parts.append(values.astype(np.float32) if values is not None else np.full((len(block.positions), columns), fill, np.float32))
        return np.concatenate(parts) if parts else np.zeros((0, columns), np.float32)

    def _add_skin(self, mesh: Mesh, skin_index: int) -> None:
        skin = self._file.item("skins", skin_index)
        joints = list(skin["joints"])
        inverse_bind_matrices = None
        if "inverseBindMatrices" in skin:
            matrices = self._file.accessor_count(skin["inverseBindMatrices"])
            if self._file.accessor_components(skin["inverseBindMatrices"]) != 16 or matrices < len(joints):
                raise AssetFormatError(f"The skin has {len(joints)} joints and {matrices} inverse bind matrices.")
            inverse_bind_matrices = self._file.read_floats(skin["inverseBindMatrices"])
        for joint, node in enumerate(joints):
            bind_pose = FLOAT4X4_IDENTITY if inverse_bind_matrices is None else mirrored_column_major(inverse_bind_matrices, joint)
            mesh.bones.append(Bone(self._bone_name(node), bind_pose))

        influences = [influence for block in self._blocks for influence in block.influences]
        self._require_bindable(len(joints))
        _require_joints(influences, 0, len(joints))
        mesh.bone_indices, mesh.bone_weights, trimmed = engine_bindings(influences, self._influence_trim == BoneInfluenceTrim.RENORMALIZE)
        self._ledger.add(BONE_INFLUENCES_OVER_4, trimmed)

    def _bone_name(self, node: int) -> str:
        # Assimp names an unnamed node after its place in the file.
        return name_of(self._file.item("nodes", node)) or f"nodes[{node}]"

    def _blend_shape(self, blocks: list[_TargetBlock], name: str) -> BlendShape:
        def dense(select) -> np.ndarray | None:
            if all(select(block) is None for block in blocks):
                return None
            values = np.zeros((self._vertex_count, 3), np.float32)
            for block in blocks:
                part = select(block)
                if part is not None:
                    values[block.start:block.start + len(part)] = part
            return values

        positions = dense(lambda block: block.positions)
        normals = dense(lambda block: block.normals)
        tangents = dense(lambda block: block.tangents)
        frame = BlendShapeFrame(1.0, positions if positions is not None else np.zeros((self._vertex_count, 3), np.float32), normals, tangents)
        return BlendShape(name, has_normals=normals is not None, has_tangents=tangents is not None, frames=[frame])
