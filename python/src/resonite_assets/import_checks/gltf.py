from __future__ import annotations

import math
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from ..engine_import import SLOT_COUNT
from ..gltf import GltfFile, GltfMeshOptions, to_mesh
from ..gltf.file import int32_of
from .ids import (ACCESSOR_WITHOUT_BUFFER_VIEW, ALPHA_MODE_IGNORED, BONE_INFLUENCES_OVER_4, DOUBLE_SIDED_IGNORED, DUPLICATE_BLENDSHAPE_NAME, EMISSIVE_STRENGTH_IGNORED, EMPTY_BLENDSHAPE_STRIPPED, EXPECTED_MATERIAL_MISSING, EXPECTED_TEXTURE_MISSING, FINDING_IDS, MATERIAL_EXTENSION_IGNORED, METALLIC_ROUGHNESS_FACTORS_IGNORED, METALLIC_ROUGHNESS_TEXTURE_MISREAD, MORPH_TARGET_WEIGHTS_IGNORED, NEGATIVE_SCALE_NODE, NEGATIVE_TEXCOORD, NEUTRAL_BONE_VERTICES, NORMAL_SCALE_IGNORED, NO_SCENE, OCCLUSION_TEXTURE_IGNORED, SAMPLER_FILTER_IGNORED, SAMPLER_WRAP_MODE_LOST, SKIN_WITHOUT_INVERSE_BIND_MATRICES, TEXCOORD_NOT_UINT, TEXTURE_TRANSFORM_IGNORED, TEXTURE_UV_SET_IGNORED, TEXTURE_WITHOUT_IMAGE, UNLIT_IGNORED, UNNAMED_BLENDSHAPE, VERTEX_COLOURS_LINEARISED_TWICE)
from .report import ImportCheckOptions, ImportCheckReport, ImportFinding, TEXTURE_SLOTS, _name, _strips, _validate


PBR_SLOTS = ("baseColor", "metallicRoughness")
_LARGEST_UINT = 0xFFFFFFFF
_EXTENSION_TEXTURE_SLOTS = (
    ("KHR_materials_pbrSpecularGlossiness", ("diffuseTexture", "specularGlossinessTexture")),
    ("KHR_materials_specular", ("specularTexture", "specularColorTexture")),
    ("KHR_materials_clearcoat", ("clearcoatTexture", "clearcoatRoughnessTexture", "clearcoatNormalTexture")),
    ("KHR_materials_sheen", ("sheenColorTexture", "sheenRoughnessTexture")),
    ("KHR_materials_transmission", ("transmissionTexture",)),
    ("KHR_materials_volume", ("thicknessTexture",)),
)

# The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
NEUTRAL_BONE_NAME = "neutral_bone"

# PBS_Metallic.OnAwake sets these, and the engine's PBS material mapper never changes them.
ENGINE_METALLIC = np.float32(0.0)
ENGINE_ROUGHNESS = np.float32(0.75)

REPEAT_WRAP = 10497
NEAREST_FILTER = 9728
UNLIT_EXTENSION = "KHR_materials_unlit"
EMISSIVE_STRENGTH_EXTENSION = "KHR_materials_emissive_strength"
TEXTURE_TRANSFORM_EXTENSION = "KHR_texture_transform"
SKINNING_ATTRIBUTES = ("JOINTS_0", "WEIGHTS_0")


def check_file(path: str | Path, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    return check(GltfFile.read_file(path), options)


def check(file: GltfFile, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    options = options or ImportCheckOptions()
    _validate(options, FINDING_IDS)

    counts = dict.fromkeys(FINDING_IDS, 0)
    names: dict[str, list[str]] = {finding_id: [] for finding_id in FINDING_IDS}
    counts[NO_SCENE] = int(_default_scene(file) is None)
    imported = _imported_nodes(file)
    _check_texcoords(file, imported, counts, names)
    counts[SKIN_WITHOUT_INVERSE_BIND_MATRICES] = sum(
        "inverseBindMatrices" not in file.item("skins", index) for index in range(file.count("skins")))
    _check_accessor_data(file, counts, names)
    meshes_drawn = _drawn_meshes(file, imported)
    neutral = _NeutralBones(file, imported)
    for mesh_index in meshes_drawn:
        _check_mesh(file, mesh_index, neutral, options, counts, names)
    materials_drawn = _drawn_materials(file, meshes_drawn)
    for material_index in materials_drawn:
        material = file.item("materials", material_index)
        _check_material(file, material_index, counts)
        for slot in TEXTURE_SLOTS:
            info = _texture_of(material, slot)
            if info is not None and not _has_image(file, info):
                _name(counts, names, TEXTURE_WITHOUT_IMAGE, f"{_label(material, material_index)}/{slot}")
    for node_index in imported:
        if _mirrors(file.item("nodes", node_index), f"nodes[{node_index}]"):
            _name(counts, names, NEGATIVE_SCALE_NODE, _label(file.item("nodes", node_index), node_index))
    _check_expected_materials(file, materials_drawn, options, counts, names)

    return ImportCheckReport([ImportFinding(finding_id, counts[finding_id], tuple(names[finding_id])) for finding_id in FINDING_IDS
                              if counts[finding_id] > 0 and finding_id not in options.fixed_findings])


def _check_expected_materials(file: GltfFile, drawn: list[int], options: ImportCheckOptions, counts: dict[str, int], names: dict[str, list[str]]) -> None:
    materials = [file.item("materials", index) for index in drawn]
    for expected in sorted(options.expected_materials):
        found = next((material for material in materials if material.get("name") == expected), None)
        if found is None:
            _name(counts, names, EXPECTED_MATERIAL_MISSING, expected)
            continue
        for slot in TEXTURE_SLOTS:
            if slot in options.expected_materials[expected] and _texture_of(found, slot) is None:
                _name(counts, names, EXPECTED_TEXTURE_MISSING, f"{expected}/{slot}")


# Assimp imports the scene the file names, scene 0 when it names none, and refuses a file without it.
def _default_scene(file: GltfFile) -> int | None:
    scenes = file.root.get("scenes")
    scene = file.root.get("scene", 0)
    return scene if isinstance(scenes, list) and _is_uint(scene) and scene < len(scenes) else None


def _imported_nodes(file: GltfFile) -> list[int]:
    scene = _default_scene(file)
    if scene is None:
        return []
    found: set[int] = set()
    pending = list(_child(file.item("scenes", scene), "nodes") or [])
    while pending:
        node_index = pending.pop()
        if node_index not in found:
            found.add(node_index)
            pending.extend(_child(file.item("nodes", node_index), "children") or [])
    return sorted(found)


# float4x4.Decompose rebuilds X from Y and Z, so a negative-determinant transform loses its mirror.
def _mirrors(node: dict, where: str) -> bool:
    matrix = node.get("matrix")
    if isinstance(matrix, list):
        m = [_narrowable(value, f"{where}.matrix[{at}]") for at, value in enumerate(matrix)]
        return m[0] * (m[5] * m[10] - m[6] * m[9]) - m[4] * (m[1] * m[10] - m[2] * m[9]) + m[8] * (m[1] * m[6] - m[2] * m[5]) < 0
    scale = node.get("scale")
    return isinstance(scale, list) and math.prod(_narrowable(value, f"{where}.scale[{at}]") for at, value in enumerate(scale)) < 0


def _texture_of(material: dict, slot: str) -> dict | None:
    owner = material.get("pbrMetallicRoughness") if slot in PBR_SLOTS else material
    info = owner.get(slot + "Texture") if isinstance(owner, dict) else None
    return info if isinstance(info, dict) else None


# A texture with no source leaves the import nothing to load.
def _has_image(file: GltfFile, info: dict) -> bool:
    return "index" in info and "source" in file.item("textures", int(info["index"]))


def _label(element: dict, index: int) -> str:
    name = element.get("name")
    return name if isinstance(name, str) and name else str(index)


def _check_accessor_data(file: GltfFile, counts: dict[str, int], names: dict[str, list[str]]) -> None:
    empty = set()
    seen = set()
    for accessor, use in _accessor_uses(file):
        found = file.item("accessors", accessor)
        if "bufferView" in found or "sparse" in found:
            continue
        empty.add(accessor)
        if use not in seen:
            seen.add(use)
            names[ACCESSOR_WITHOUT_BUFFER_VIEW].append(use)
    counts[ACCESSOR_WITHOUT_BUFFER_VIEW] = len(empty)


def _accessor_uses(file: GltfFile):
    for index in range(file.count("meshes")):
        mesh = file.item("meshes", index)
        shape_names = to_mesh.target_names(mesh)
        for primitive in mesh["primitives"]:
            material = _label(file.item("materials", primitive["material"]), primitive["material"]) if "material" in primitive else "no material"
            owner = f"{_label(mesh, index)}/{material}"
            for attribute, accessor in primitive["attributes"].items():
                yield accessor, f"{owner}/{attribute}"
            if "indices" in primitive:
                yield primitive["indices"], f"{owner}/indices"
            for shape, target in enumerate(primitive.get("targets", [])):
                shape_name = shape_names[shape] if shape < len(shape_names) and shape_names[shape] else str(shape)
                for attribute, accessor in target.items():
                    yield accessor, f"{owner}/{shape_name}/{attribute}"


# Assimp reads texCoord only in these places, and refuses the file for anything but a uint there.
def _check_texcoords(file: GltfFile, imported: list[int], counts: dict[str, int], names: dict[str, list[str]]) -> None:
    for material_index in _materials_assimp_reads(file, imported):
        material = file.item("materials", material_index)
        for slot, info in _read_texture_infos(file, material):
            if "texCoord" not in info or _is_uint(info["texCoord"]):
                continue
            negative = _is_number(info["texCoord"]) and info["texCoord"] < 0
            finding_id = NEGATIVE_TEXCOORD if negative else TEXCOORD_NOT_UINT
            _name(counts, names, finding_id, f"{_label(material, material_index)}/{slot}")


# The parser gives int only for a number without fraction or exponent, the reader's own rule.
def _is_uint(value) -> bool:
    return type(value) is int and 0 <= value <= _LARGEST_UINT


def _read_texture_infos(file: GltfFile, material: dict):
    for slot in TEXTURE_SLOTS:
        info = _texture_of(material, slot)
        if info is not None:
            yield slot, info
    used = file.root.get("extensionsUsed")
    used = used if isinstance(used, list) else []
    for extension, slots in _EXTENSION_TEXTURE_SLOTS:
        owner = _child(_child(material, "extensions"), extension)
        if extension not in used or owner is None:
            continue
        for slot in slots:
            info = _child(owner, slot)
            if isinstance(info, dict):
                yield f"{extension}.{slot}", info


# Assimp reads the default scene, every skin's joints and every animated node, with their children.
def _materials_assimp_reads(file: GltfFile, imported: list[int]) -> list[int]:
    pending = list(imported)
    for skin_index in range(file.count("skins")):
        pending.extend(_child(file.item("skins", skin_index), "joints") or [])
    for animation_index in range(file.count("animations")):
        for channel in _child(file.item("animations", animation_index), "channels") or []:
            target = _child(_child(channel, "target"), "node")
            if target is not None:
                pending.append(target)
    reached: set[int] = set()
    materials: set[int] = set()
    while pending:
        node_index = pending.pop()
        if node_index in reached:
            continue
        reached.add(node_index)
        node = file.item("nodes", node_index)
        pending.extend(_child(node, "children") or [])
        mesh_index = _child(node, "mesh")
        if mesh_index is not None:
            materials.update(primitive["material"] for primitive in file.item("meshes", mesh_index)["primitives"] if "material" in primitive)
    return sorted(materials)


def _is_number(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


# The engine imports a material per mesh of the imported tree (ModelImporter.ImportNode).
def _drawn_meshes(file: GltfFile, imported: list[int]) -> list[int]:
    meshes = {_child(file.item("nodes", node_index), "mesh") for node_index in imported}
    return sorted(meshes - {None})


def _drawn_materials(file: GltfFile, meshes_drawn: list[int]) -> list[int]:
    return sorted({primitive["material"] for mesh_index in meshes_drawn
                   for primitive in file.item("meshes", mesh_index)["primitives"] if "material" in primitive})


# ModelImportSettings.PBS reads only base and emissive colours and maps texture slots by type.
def _check_material(file: GltfFile, index: int, counts: dict[str, int]) -> None:
    material = file.item("materials", index)
    where = f"materials[{index}]"
    pbr = _child(material, "pbrMetallicRoughness")
    extensions = _child(material, "extensions")
    unlit = isinstance(extensions, dict) and UNLIT_EXTENSION in extensions
    textures = list(_texture_infos(material, where))
    samplers = []
    for path, info in textures:
        texture_index = int32_of(info["index"], f"{path}.index")
        texture = file.item("textures", texture_index)
        if "sampler" in texture:
            sampler_index = int32_of(texture["sampler"], f"textures[{texture_index}].sampler")
            samplers.append((file.item("samplers", sampler_index), f"samplers[{sampler_index}]"))
    metallic = _number(pbr, "metallicFactor", 1, f"{where}.pbrMetallicRoughness")
    roughness = _number(pbr, "roughnessFactor", 1, f"{where}.pbrMetallicRoughness")
    uv_sets = [_number(info, "texCoord", 0, path) for path, info in textures]
    modes = [(_number(sampler, "wrapS", REPEAT_WRAP, at), _number(sampler, "wrapT", REPEAT_WRAP, at),
              _number(sampler, "magFilter", 0, at)) for sampler, at in samplers]
    findings = {
        METALLIC_ROUGHNESS_FACTORS_IGNORED: not unlit and (metallic != ENGINE_METALLIC or roughness != ENGINE_ROUGHNESS),
        METALLIC_ROUGHNESS_TEXTURE_MISREAD: _child(pbr, "metallicRoughnessTexture") is not None,
        OCCLUSION_TEXTURE_IGNORED: _child(material, "occlusionTexture") is not None,
        ALPHA_MODE_IGNORED: _child(material, "alphaMode") in ("BLEND", "MASK"),
        DOUBLE_SIDED_IGNORED: _child(material, "doubleSided") is True,
        UNLIT_IGNORED: unlit,
        NORMAL_SCALE_IGNORED: _number(_child(material, "normalTexture"), "scale", 1, f"{where}.normalTexture") != 1,
        TEXTURE_TRANSFORM_IGNORED: any(_child(_child(info, "extensions"), TEXTURE_TRANSFORM_EXTENSION) is not None for _, info in textures),
        TEXTURE_UV_SET_IGNORED: any(uv_set > 0 for uv_set in uv_sets),
        EMISSIVE_STRENGTH_IGNORED: _number(_child(extensions, EMISSIVE_STRENGTH_EXTENSION), "emissiveStrength", 1,
                                           f"{where}.extensions.{EMISSIVE_STRENGTH_EXTENSION}") != 1,
        MATERIAL_EXTENSION_IGNORED: isinstance(extensions, dict)
        and any(name not in (UNLIT_EXTENSION, EMISSIVE_STRENGTH_EXTENSION) for name in extensions),
        SAMPLER_WRAP_MODE_LOST: any(wrap_s != REPEAT_WRAP or wrap_t != REPEAT_WRAP for wrap_s, wrap_t, _ in modes),
        SAMPLER_FILTER_IGNORED: any(mag_filter == NEAREST_FILTER for _, _, mag_filter in modes),
    }
    for finding_id, found in findings.items():
        counts[finding_id] += bool(found)


def _child(parent, name: str):
    return parent.get(name) if isinstance(parent, dict) else None


# Compared in single precision, as Assimp hands the engine a float.
def _number(parent, name: str, fallback: float, where: str) -> np.float32:
    value = _child(parent, name)
    if not _is_number(value):
        return np.float32(fallback)
    return np.float32(_narrowable(value, f"{where}.{name}"))


def _narrowable(value, where: str) -> float:
    text = getattr(value, "text", str(value))
    try:
        number = float(value)
    except OverflowError:
        number = math.inf
    with np.errstate(over="ignore", under="ignore"):
        narrowed = np.float32(number)
    if np.isfinite(narrowed):
        return number
    raise AssetFormatError(f"{where} is {text}, which does not fit a 32-bit float.")


# Any depth, so the textures of material extensions count too.
def _texture_infos(element, path: str):
    if not isinstance(element, dict):
        return
    for name, value in element.items():
        if name.endswith("Texture") and isinstance(value, dict) and "index" in value:
            yield f"{path}.{name}", value
        yield from _texture_infos(value, f"{path}.{name}")


def _check_mesh(file: GltfFile, mesh_index: int, neutral: _NeutralBones, options: ImportCheckOptions, counts: dict[str, int],
                names: dict[str, list[str]]) -> None:
    mesh_element = file.item("meshes", mesh_index)
    for primitive in mesh_element["primitives"]:
        attributes = primitive["attributes"]
        vertices = file.accessor_count(attributes["POSITION"])
        if options.import_vertex_colours and "COLOR_0" in attributes:
            counts[VERTEX_COLOURS_LINEARISED_TWICE] += vertices
        counts[NEUTRAL_BONE_VERTICES] += _neutral_bone_weighted_vertices(file, neutral.joints_of(mesh_index), attributes)
    counts[MORPH_TARGET_WEIGHTS_IGNORED] += sum(
        (_narrowable(weight, f"meshes[{mesh_index}].weights[{at}]") if _is_number(weight) else weight) != 0 for at, weight in enumerate(mesh_element.get("weights", [])))

    conversion = to_mesh.convert(file, GltfMeshOptions(mesh_index=mesh_index, allowed_losses=to_mesh.LOSS_NAMES))
    counts[BONE_INFLUENCES_OVER_4] += next((loss.count for loss in conversion.losses if loss.name == to_mesh.BONE_INFLUENCES_OVER_4), 0)
    mesh = conversion.mesh
    mesh_label = _label(mesh_element, mesh_index)
    for shape in mesh.blend_shapes:
        if _strips(mesh, shape, shape.name, mesh_label, options):
            _name(counts, names, EMPTY_BLENDSHAPE_STRIPPED, f"{mesh_label}/{shape.name}")
    counts[UNNAMED_BLENDSHAPE] += sum(not shape.name for shape in mesh.blend_shapes)
    # The conversion renames a duplicate as the import does, so a changed name was a duplicate.
    file_names = to_mesh.target_names(mesh_element)
    counts[DUPLICATE_BLENDSHAPE_NAME] += sum(shape.name != (file_names[index] if index < len(file_names) else "")
                                             for index, shape in enumerate(mesh.blend_shapes))


def _neutral_bone_weighted_vertices(file: GltfFile, neutral: set[int], attributes: dict) -> int:
    if not neutral or not all(name in attributes for name in SKINNING_ATTRIBUTES):
        return 0
    joints = file.read_unsigned(attributes["JOINTS_0"]).reshape(-1, SLOT_COUNT)
    weights = file.read_floats(attributes["WEIGHTS_0"]).reshape(-1, SLOT_COUNT)
    return int(np.count_nonzero((np.isin(joints, list(neutral)) & (weights > 0)).any(axis=1)))


# Assimp makes bones only from a node's skin, so a mesh no skinned node places imports rigid.
class _NeutralBones:
    def __init__(self, file: GltfFile, imported: list[int]):
        self._file = file
        self._skins_of_mesh: dict[int, list[int]] = {}
        self._joints_of_mesh: dict[int, set[int]] = {}
        self._joints_of_skin: dict[int, list[int]] = {}
        for node_index in imported:
            node = file.item("nodes", node_index)
            if "mesh" in node and "skin" in node:
                self._skins_of_mesh.setdefault(node["mesh"], []).append(node["skin"])

    def joints_of(self, mesh_index: int) -> set[int]:
        found = self._joints_of_mesh.get(mesh_index)
        if found is None:
            found = self._joints_of_mesh[mesh_index] = set()
            for skin in self._skins_of_mesh.get(mesh_index, ()):
                found.update(self._named_joints(skin))
        return found

    def _named_joints(self, skin: int) -> list[int]:
        named = self._joints_of_skin.get(skin)
        if named is None:
            named = self._joints_of_skin[skin] = [
                joint for joint, joint_node in enumerate(self._file.item("skins", skin)["joints"])
                if self._file.item("nodes", joint_node).get("name") == NEUTRAL_BONE_NAME]
        return named
