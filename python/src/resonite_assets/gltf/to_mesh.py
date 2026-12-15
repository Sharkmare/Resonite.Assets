# One glTF mesh as the MeshX Resonite's model importer makes of it (FrooxEngine.ModelImporter with Assimp):
# X is negated to reach the engine's left-handed space, triangles are reversed, V becomes 1 - V, and the
# inverse bind matrices are mirrored the same way. Vertex order and triangle order are kept as the file has them,
# and so are values the importer would round or drop: blendshape deltas, weights of up to four influences, tiny weights.
# Vertex colours keep the profile glTF gives them unless the options ask for the importer's double conversion.
from __future__ import annotations

import enum
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from ..conversion import ConversionLoss, LossLedger
from ..meshes import (BlendShape, BlendShapeFrame, Bone, ColorProfile, Mesh, Submesh, SubmeshTopology, UvChannel,
                      normalized_weights)
from ..values import FLOAT4X4_IDENTITY
from .file import GltfFile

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
SLOT_COUNT = 4
_ONE = np.float32(1)
_WHITE = (1.0, 1.0, 1.0, 1.0)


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
    # COLOR_0 is linear in glTF. Linear stores it as it is, so the package shows the colours the author meant. sRGB stores
    # the same values under the sRGB profile, which the renderer linearises again: the colours the model importer gives
    # (vertex-colours-linearised-twice). sRGBAlpha is refused.
    vertex_colour_profile: ColorProfile = ColorProfile.Linear


@dataclass
class GltfMeshConversion:
    mesh: Mesh
    losses: list[ConversionLoss]
    warnings: list[str] = field(default_factory=list)


def convert_file(path: str | Path, options: GltfMeshOptions | None = None) -> GltfMeshConversion:
    return convert(GltfFile.read_file(path), options)


def convert(file: GltfFile, options: GltfMeshOptions | None = None) -> GltfMeshConversion:
    options = options or GltfMeshOptions()
    if options.vertex_colour_profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {options.vertex_colour_profile.name}.")
    ledger = LossLedger(LOSS_NAMES, options.allowed_losses)
    mesh_index = _select_mesh(file, options)
    mesh_element = file.item("meshes", mesh_index)
    skin, skins_disagree = _find_skin(file, mesh_index)

    builder = _MeshBuilder(file, skin, ledger, options.influence_trim)
    for primitive in mesh_element["primitives"]:
        builder.add_primitive(primitive)
    mesh = builder.build(target_names(mesh_element))
    if mesh.colors is not None:
        mesh.color_profile = options.vertex_colour_profile
    mesh.validate()

    losses = ledger.require_allowed()
    return GltfMeshConversion(mesh, losses, _scene_warnings(file, mesh_index, mesh_element, skins_disagree))


def _name_of(element: dict) -> str:
    return element.get("name") or ""


def _select_mesh(file: GltfFile, options: GltfMeshOptions) -> int:
    count = file.count("meshes")
    if options.mesh_index is not None:
        if 0 <= options.mesh_index < count:
            return options.mesh_index
        raise ValueError(f"Mesh {options.mesh_index} does not exist; the file has {count}.")
    if options.mesh_name is not None:
        matches = [candidate for candidate in range(count) if _name_of(file.item("meshes", candidate)) == options.mesh_name]
        if len(matches) == 1:
            return matches[0]
        raise ValueError(f"{len(matches)} meshes are named '{options.mesh_name}'.")
    if count == 1:
        return 0
    if count == 0:
        raise AssetFormatError("The file has no meshes.")
    listed = ", ".join(f"{candidate}: '{_name_of(file.item('meshes', candidate))}'" for candidate in range(count))
    raise ValueError(f"The file has {count} meshes ({listed}); choose one by index or name.")


def _find_skin(file: GltfFile, mesh_index: int) -> tuple[int | None, bool]:
    skins = [node.get("skin") for node in file.root.get("nodes", ()) if node.get("mesh") == mesh_index]
    return next((skin for skin in skins if skin is not None), None), len(set(skins)) > 1


# ModelImporter.ImportMesh appends "_" to a blendshape name until the mesh has no shape of that name, and the engine's MeshX refuses to load two shapes of one name.
def _unique_name(name: str, taken: set[str]) -> str:
    while name in taken:
        name += "_"
    taken.add(name)
    return name


def target_names(mesh: dict) -> list[str]:
    extras = mesh.get("extras")
    if not isinstance(extras, dict) or "targetNames" not in extras:
        return []
    return [name or "" for name in extras["targetNames"]]


# A node that only places this mesh at the origin adds nothing a MeshX leaves out.
def _is_bare_holder(node: dict, mesh_index: int) -> bool:
    return node.get("mesh") == mesh_index and not any(key in node for key in ("children", "matrix", "translation", "rotation", "scale"))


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
    count(sum(not _is_bare_holder(node, mesh_index) for node in file.root.get("nodes", ())), "node with its transform", "nodes with their transforms")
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


# Assimp stores the bitangent as cross(N, T) * w; the engine mirrors all three and recovers w from them.
def _engine_tangents(normals: np.ndarray, tangents: np.ndarray) -> np.ndarray:
    normal = normals.reshape(-1, 3)
    tangent = tangents.reshape(-1, 4)
    handedness = tangent[:, 3]
    bitangent = _cross(normal, tangent[:, :3]) * handedness[:, None]
    engine_cross = _cross(_mirror(normal), _mirror(tangent[:, :3]))
    mirrored_bitangent = _mirror(bitangent)
    dot = engine_cross[:, 0] * mirrored_bitangent[:, 0] + engine_cross[:, 1] * mirrored_bitangent[:, 1] + engine_cross[:, 2] * mirrored_bitangent[:, 2]
    return np.concatenate([_mirror(tangent[:, :3]), np.where(dot <= 0, _ONE, -_ONE).astype(np.float32)[:, None]], axis=1)


# The importer stores V as 1 - V. Below 0.5 a float is finer than it is near 1, so some values do not come back.
def flip_reverses(original: np.ndarray, flipped: np.ndarray) -> np.ndarray:
    return (_ONE - flipped).view(np.int32) == original.view(np.int32)


# glTF stores matrices column by column; the mirror is conjugation by diag(-1, 1, 1, 1), which negates
# every element in row 0 or column 0 except the corner.
def _mirrored_matrix(column_major: np.ndarray, index: int) -> tuple:
    elements = []
    for row in range(4):
        for column in range(4):
            value = float(column_major[index * 16 + column * 4 + row])
            elements.append(-value if (row == 0) != (column == 0) else value)
    return tuple(elements)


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


# BoneBinding.AddBone, Sort and FillInEmpty(0), as ModelImporter.ImportMesh leaves every vertex. The engine also
# normalizes every vertex and drops influences under 0.0001; here only a vertex that lost influences is rescaled.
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
    def __init__(self, file: GltfFile, skin: int | None, ledger: LossLedger, influence_trim: BoneInfluenceTrim):
        self._file = file
        self._skin = skin
        self._ledger = ledger
        self._influence_trim = influence_trim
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
            self._add_vertices(attributes)
            self._add_targets(primitive, vertex_base)
        vertex_count = self._file.accessor_count(attributes["POSITION"])
        indices = (self._file.read_unsigned(primitive["indices"]) if "indices" in primitive
                   else np.arange(vertex_count, dtype=np.uint32))
        if np.any(indices >= vertex_count):
            raise AssetFormatError(f"A primitive index is outside its {vertex_count} vertices.")
        indices = indices.astype(np.int64)
        if mode == POINTS_MODE:
            self._submeshes.append(Submesh(SubmeshTopology.Points, (vertex_base + indices).astype(np.int32)))
        else:
            # Assimp's FlipWindingOrder reverses every face, so (a, b, c) becomes (c, b, a).
            reversed_triangles = _triangles(indices, mode)[:, ::-1]
            self._submeshes.append(Submesh(SubmeshTopology.Triangles, (vertex_base + reversed_triangles).reshape(-1).astype(np.int32)))

    # Every attribute is read for each of the primitive's vertices, so a shorter or wider accessor is refused rather than read past.
    def _read(self, attributes: dict, name: str, vertex_count: int, *components: int) -> np.ndarray | None:
        if name not in attributes:
            return None
        self._require_shape(attributes[name], name, vertex_count, components)
        return self._file.read_floats(attributes[name])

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
        while f"JOINTS_{len(skin_sets)}" in attributes and f"WEIGHTS_{len(skin_sets)}" in attributes:
            set_name = len(skin_sets)
            self._require_shape(attributes[f"JOINTS_{set_name}"], f"JOINTS_{set_name}", count, (SLOT_COUNT,))
            weights = self._read(attributes, f"WEIGHTS_{set_name}", count, SLOT_COUNT).reshape(-1, SLOT_COUNT)
            infinite = np.flatnonzero(~np.isfinite(weights).all(axis=1))
            if len(infinite):
                raise AssetFormatError(f"Vertex {infinite[0]} has a weight that is not finite; weights must be finite.")
            skin_sets.append((self._file.read_unsigned(attributes[f"JOINTS_{set_name}"]).reshape(-1, SLOT_COUNT), weights))
        self._count_unsupported_attributes(attributes, len(texcoords), len(skin_sets))
        if skin_sets and self._skin is None:
            self._ledger.add(UNSKINNED_JOINTS)
            skin_sets = []
        self._any_joints |= bool(skin_sets)

        tangents = None
        if tangent is not None:
            tangents = _engine_tangents(normal, tangent)
            self._ledger.add(TANGENT_HANDEDNESS, int(np.count_nonzero(tangents[:, 3] != tangent.reshape(-1, 4)[:, 3])))
        colors = None
        if color is not None:
            if self._file.accessor_components(attributes["COLOR_0"]) == 4:
                colors = color.reshape(-1, 4)
            else:
                colors = np.concatenate([color.reshape(-1, 3), np.ones((count, 1), np.float32)], axis=1)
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
            influences=[self._influences(skin_sets, vertex) for vertex in range(count)]))
        self._vertex_count += count

    def _count_unsupported_attributes(self, attributes: dict, texcoord_count: int, skin_set_count: int) -> None:
        for name in attributes:
            if name.startswith("COLOR_") and name != "COLOR_0":
                self._ledger.add(COLOUR_SETS_BEYOND_FIRST)
            elif name.startswith("_") or not _known_attribute(name, texcoord_count, skin_set_count):
                self._ledger.add(CUSTOM_ATTRIBUTES)

    # Assimp adds every positive influence bone by bone, in joint order, and the engine keeps four by BoneBinding.AddBone.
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
            name = _unique_name(target_names[index] if index < len(target_names) else "", taken)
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
            bind_pose = FLOAT4X4_IDENTITY if inverse_bind_matrices is None else _mirrored_matrix(inverse_bind_matrices, joint)
            mesh.bones.append(Bone(self._bone_name(node), bind_pose))

        indices = np.empty((self._vertex_count, SLOT_COUNT), np.int32)
        weights = np.empty((self._vertex_count, SLOT_COUNT), np.float32)
        normalize = np.zeros(self._vertex_count, bool)
        influences = [influence for block in self._blocks for influence in block.influences]
        for vertex, vertex_influences in enumerate(influences):
            if any(joint >= len(joints) for joint, _ in vertex_influences):
                highest = max(joint for joint, _ in vertex_influences)
                raise AssetFormatError(f"Vertex {vertex} names joint {highest}; the skin has {len(joints)}.")
            trimmed = len(vertex_influences) > SLOT_COUNT
            if trimmed:
                self._ledger.add(BONE_INFLUENCES_OVER_4)
            normalize[vertex] = trimmed and self._influence_trim == BoneInfluenceTrim.RENORMALIZE
            indices[vertex], weights[vertex] = _engine_binding(vertex_influences)
        weights[normalize] = normalized_weights(weights[normalize])
        unbound = np.all(indices < 0, axis=1)
        indices[unbound, 0] = 0
        weights[unbound, 0] = 1
        mesh.bone_indices = indices
        mesh.bone_weights = weights

    def _bone_name(self, node: int) -> str:
        # Assimp names an unnamed node after its place in the file.
        return _name_of(self._file.item("nodes", node)) or f"nodes[{node}]"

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
