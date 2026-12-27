from __future__ import annotations

import json
import math
import os
import subprocess
import tempfile
import dataclasses
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from . import jsontext

from .binary import AssetFormatError
from .fbx.document import FbxDocument
from .fbx import to_mesh as fbx_to_mesh
from .fbx.scene import FbxScene, as_integer, as_text, object_kind, imported_shape_name, node_ints, node_text, number_property, object_name, vector3_property
from .fbx.to_mesh import FbxBlendShapeLayout, FbxMeshOptions
from .gltf import GltfFile, GltfMeshOptions, to_mesh
from .gltf.file import int32_of
from .meshes import BlendShape, Mesh


NO_SCENE = "no-scene"
NEGATIVE_TEXCOORD = "negative-texcoord"
TEXCOORD_NOT_UINT = "texcoord-not-uint"
SKIN_WITHOUT_INVERSE_BIND_MATRICES = "skin-without-inverse-bind-matrices"
BONE_INFLUENCES_OVER_4 = "bone-influences-over-4"
EMPTY_BLENDSHAPE_STRIPPED = "empty-blendshape-stripped"
DUPLICATE_BLENDSHAPE_NAME = "duplicate-blendshape-name"
MORPH_TARGET_WEIGHTS_IGNORED = "morph-target-weights-ignored"
VERTEX_COLOURS_LINEARISED_TWICE = "vertex-colours-linearised-twice"
NEUTRAL_BONE_VERTICES = "neutral-bone-vertices"
ACCESSOR_WITHOUT_BUFFER_VIEW = "accessor-without-buffer-view"
METALLIC_ROUGHNESS_FACTORS_IGNORED = "metallic-roughness-factors-ignored"
METALLIC_ROUGHNESS_TEXTURE_MISREAD = "metallic-roughness-texture-misread"
OCCLUSION_TEXTURE_IGNORED = "occlusion-texture-ignored"
ALPHA_MODE_IGNORED = "alpha-mode-ignored"
DOUBLE_SIDED_IGNORED = "double-sided-ignored"
UNLIT_IGNORED = "unlit-ignored"
NORMAL_SCALE_IGNORED = "normal-scale-ignored"
TEXTURE_TRANSFORM_IGNORED = "texture-transform-ignored"
TEXTURE_UV_SET_IGNORED = "texture-uv-set-ignored"
EMISSIVE_STRENGTH_IGNORED = "emissive-strength-ignored"
MATERIAL_EXTENSION_IGNORED = "material-extension-ignored"
SAMPLER_WRAP_MODE_LOST = "sampler-wrap-mode-lost"
SAMPLER_FILTER_IGNORED = "sampler-filter-ignored"
TEXTURE_WITHOUT_IMAGE = "texture-without-image"
UNNAMED_BLENDSHAPE = "unnamed-blendshape"
NEGATIVE_SCALE_NODE = "negative-scale-node"
EXPECTED_MATERIAL_MISSING = "expected-material-missing"
EXPECTED_TEXTURE_MISSING = "expected-texture-missing"

FINDING_IDS = (
    NO_SCENE, NEGATIVE_TEXCOORD, TEXCOORD_NOT_UINT, SKIN_WITHOUT_INVERSE_BIND_MATRICES, BONE_INFLUENCES_OVER_4, EMPTY_BLENDSHAPE_STRIPPED, DUPLICATE_BLENDSHAPE_NAME,
    MORPH_TARGET_WEIGHTS_IGNORED, VERTEX_COLOURS_LINEARISED_TWICE, NEUTRAL_BONE_VERTICES,
    ACCESSOR_WITHOUT_BUFFER_VIEW, METALLIC_ROUGHNESS_FACTORS_IGNORED, METALLIC_ROUGHNESS_TEXTURE_MISREAD, OCCLUSION_TEXTURE_IGNORED,
    ALPHA_MODE_IGNORED, DOUBLE_SIDED_IGNORED, UNLIT_IGNORED, NORMAL_SCALE_IGNORED, TEXTURE_TRANSFORM_IGNORED, TEXTURE_UV_SET_IGNORED,
    EMISSIVE_STRENGTH_IGNORED, MATERIAL_EXTENSION_IGNORED, SAMPLER_WRAP_MODE_LOST, SAMPLER_FILTER_IGNORED, TEXTURE_WITHOUT_IMAGE,
    UNNAMED_BLENDSHAPE, NEGATIVE_SCALE_NODE, EXPECTED_MATERIAL_MISSING, EXPECTED_TEXTURE_MISSING,
)

# The material textures the engine maps, by the name of their texture info in glTF without "Texture".
TEXTURE_SLOTS = ("baseColor", "metallicRoughness", "normal", "occlusion", "emissive")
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

BLOCKING = frozenset({NO_SCENE, NEGATIVE_TEXCOORD, TEXCOORD_NOT_UINT, SKIN_WITHOUT_INVERSE_BIND_MATRICES, ACCESSOR_WITHOUT_BUFFER_VIEW})

BLEND_WITHOUT_BLENDER = "blend-without-blender"
BLEND_EXPORT_FAILED = "blend-export-failed"
BLEND_FINDING_IDS = (BLEND_WITHOUT_BLENDER, BLEND_EXPORT_FAILED)
FBX_IN_BETWEEN_SHAPES_SPLIT = "fbx-in-between-shapes-split"
FBX_SHAPE_WITHOUT_NORMALS_DROPPED = "fbx-shape-without-normals-dropped"
FBX_BLENDSHAPE_RENAMED = "fbx-blendshape-renamed"
FBX_UNNAMED_BLENDSHAPE = "fbx-unnamed-blendshape"
FBX_ANIMATION_TIME_SCALED = "fbx-animation-time-scaled"
FBX_TEXTURE_IGNORED = "fbx-texture-ignored"
FBX_METALLIC_TEXTURE_IGNORED = "fbx-metallic-texture-ignored"
FBX_OPACITY_IGNORED = "fbx-opacity-ignored"
# Texture connections the import carries to a material map, by slot.
_FBX_SLOT_OF_PROPERTY = {"DiffuseColor": "baseColor", "Maya|TEX_color_map": "baseColor", "Maya|baseColor": "baseColor", "3dsMax|Parameters|base_color_map": "baseColor", "Maya|TEX_roughness_map": "metallicRoughness", "Maya|diffuseRoughness": "metallicRoughness", "3dsMax|Parameters|roughness_map": "metallicRoughness", "NormalMap": "normal", "Bump": "normal", "Maya|TEX_normal_map": "normal", "Maya|normalCamera": "normal", "3dsMax|Parameters|bump_map": "normal", "AmbientColor": "occlusion", "Maya|TEX_ao_map": "occlusion", "EmissiveColor": "emissive", "EmissiveFactor": "emissive", "Maya|TEX_emissive_map": "emissive", "Maya|emissionColor": "emissive", "ReflectionFactor": "metallicRoughness", "Maya|TEX_metallic_map": "metallicRoughness", "Maya|metalness": "metallicRoughness", "3dsMax|Parameters|metalness_map": "metallicRoughness"}
_FBX_METALLIC_PROPERTIES = frozenset(("ReflectionFactor", "Maya|TEX_metallic_map", "Maya|metalness", "3dsMax|Parameters|metalness_map"))
FBX_FINDING_IDS = (FBX_IN_BETWEEN_SHAPES_SPLIT, FBX_SHAPE_WITHOUT_NORMALS_DROPPED, FBX_BLENDSHAPE_RENAMED, FBX_UNNAMED_BLENDSHAPE, FBX_TEXTURE_IGNORED, FBX_METALLIC_TEXTURE_IGNORED, FBX_OPACITY_IGNORED,
                   FBX_ANIMATION_TIME_SCALED)
ALL_FINDING_IDS = BLEND_FINDING_IDS + FINDING_IDS + FBX_FINDING_IDS
# Every finding the FBX check reports, including the glTF findings it shares, in catalog order.
FBX_CHECK_FINDING_IDS = (BONE_INFLUENCES_OVER_4, EMPTY_BLENDSHAPE_STRIPPED, DUPLICATE_BLENDSHAPE_NAME, *FBX_FINDING_IDS, NEGATIVE_SCALE_NODE, EXPECTED_MATERIAL_MISSING, EXPECTED_TEXTURE_MISSING)

# MeshX.IsValidBlendshapeValue keeps a shape when some delta component reaches this, in mesh units.
BLENDSHAPE_KEEP_THRESHOLD = np.float32(0.001)

# The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
NEUTRAL_BONE_NAME = "neutral_bone"

SLOT_COUNT = 4

# PBS_Metallic.OnAwake sets these, and the engine's PBS material mapper never changes them.
ENGINE_METALLIC = np.float32(0.0)
ENGINE_ROUGHNESS = np.float32(0.75)

REPEAT_WRAP = 10497
NEAREST_FILTER = 9728
UNLIT_EXTENSION = "KHR_materials_unlit"
EMISSIVE_STRENGTH_EXTENSION = "KHR_materials_emissive_strength"
TEXTURE_TRANSFORM_EXTENSION = "KHR_texture_transform"
SKINNING_ATTRIBUTES = ("JOINTS_0", "WEIGHTS_0")


@dataclass
class ImportCheckOptions:
    # Off as in ModelImportSettings.PBS, since only with it on are vertex colours linearised twice.
    import_vertex_colours: bool = False
    # Findings a client no longer has because a mod there fixes them, each a known finding id.
    fixed_findings: tuple[str, ...] | list[str] = ()
    # The caller's own demand on the file: each named material must have a texture in each slot.
    expected_materials: dict[str, list[str]] = field(default_factory=dict)
    # Blendshapes the caller agreed to lose to the import's strip, each a shape name or "mesh/shape".
    accepted_strips: tuple[str, ...] | list[str] = ()
    # A stripped blendshape whose largest delta component is under this is accepted too.
    accept_strips_below: float = 0.0


# A JSON object from material name to the texture slots it must have.
def read_expected_materials(path: str | Path) -> dict[str, list[str]]:
    document = json.loads(jsontext.checked_text(Path(path).read_bytes()))
    if not isinstance(document, dict):
        raise ValueError(f"{path}: expected materials are a JSON object from material name to an array of texture slots.")
    for material, slots in document.items():
        if not isinstance(slots, list) or not all(isinstance(slot, str) for slot in slots):
            raise ValueError(f"{path}: material '{material}' needs an array of texture slot names.")
    return document


# names lists what was counted, for the findings whose items have a name a caller acts on.
@dataclass(frozen=True)
class ImportFinding:
    id: str
    count: int
    names: tuple[str, ...] = ()


@dataclass
class ImportCheckReport:
    findings: list[ImportFinding] = field(default_factory=list)

    @property
    def imports_at_all(self) -> bool:
        return not any(finding.id in BLOCKING or finding.id in BLEND_FINDING_IDS for finding in self.findings)


def check_file(path: str | Path, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    return check(GltfFile.read_file(path), options)


def check(file: GltfFile, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    options = options or ImportCheckOptions()
    _validate(options)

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


def _validate(options: ImportCheckOptions) -> None:
    unknown = sorted(set(options.fixed_findings) - set(FINDING_IDS))
    if unknown:
        raise ValueError(f"Unknown finding ids: {', '.join(unknown)}.")
    _refuse_unknown_slots(options)
    if not math.isfinite(options.accept_strips_below) or options.accept_strips_below < 0:
        raise ValueError("accept_strips_below is a distance in mesh units, zero or more.")


def _name(counts: dict[str, int], names: dict[str, list[str]], finding_id: str, name: str) -> None:
    counts[finding_id] += 1
    names[finding_id].append(name)


def _refuse_unknown_slots(options: ImportCheckOptions) -> None:
    unknown_slots = sorted({slot for slots in options.expected_materials.values() for slot in slots} - set(TEXTURE_SLOTS))
    if unknown_slots:
        raise ValueError(f"Unknown texture slots: {', '.join(unknown_slots)}; known are {', '.join(TEXTURE_SLOTS)}.")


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
        largest = _largest_delta(mesh, shape)
        accepted = (largest < options.accept_strips_below or shape.name in options.accepted_strips
                    or f"{mesh_label}/{shape.name}" in options.accepted_strips)
        if largest < BLENDSHAPE_KEEP_THRESHOLD and not accepted:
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


# MeshX.StripEmptyBlendshapes measures ImportMesh's float32 deltas (docs/formats/gltf.md).
def _largest_delta(mesh: Mesh, shape: BlendShape) -> np.float32:
    count = mesh.vertex_count
    base_positions = np.asarray(mesh.positions, np.float32)
    largest = np.float32(0)
    for frame in shape.frames:
        positions = frame.dense(frame.position_deltas, count).astype(np.float32, copy=False)
        largest = max(largest, _largest_component((base_positions + positions) - base_positions))
        normals = frame.dense(frame.normal_deltas, count) if shape.has_normals else None
        if normals is not None and mesh.normals is not None:
            base_normals = np.asarray(mesh.normals, np.float32)
            largest = max(largest, _largest_component(
                _normalized(base_normals + normals.astype(np.float32, copy=False)) - _normalized(base_normals)))
    return largest


# Order matters for a NaN, as in the engine, and a NaN never becomes the largest.
def _largest_component(deltas: np.ndarray) -> np.float32:
    x, y, z = np.abs(deltas).reshape(-1, 3).T
    rows = np.where(y > x, np.where(y > z, y, z), np.where(x > z, x, z))
    return np.float32(np.fmax.reduce(rows, initial=0))


# float3.Normalized keeps zero and scales the rest by 1 / sqrt(x*x + y*y + z*z), left to right.
def _normalized(rows: np.ndarray) -> np.ndarray:
    x, y, z = rows[:, 0], rows[:, 1], rows[:, 2]
    length = np.sqrt((x * x + y * y) + z * z)
    zero = (x == 0) & (y == 0) & (z == 0)
    with np.errstate(divide="ignore"):
        scale = np.where(zero, np.float32(1), np.float32(1) / length).astype(np.float32)
    return rows * scale[:, None]


# Where Elements.Assets.BlenderInterface looks after Tools\Blender in the client's folder.
ENGINE_SEARCH_LOCATIONS = (r"C:\Program Files", r"C:\Program Files (x86)", r"C:\Program Files (x86)\Steam\steamapps\common\Blender")
BLENDER_EXECUTABLE = "blender.exe"
FOUNDATION_FOLDER = "blender foundation"
DEFAULT_CLIENT_DIRECTORY = r"C:\Program Files (x86)\Steam\steamapps\common\Resonite"
DEFAULT_EXPORT_TIMEOUT_SECONDS = 600


# Searches as BlenderInterface does, in the unsorted directory order the engine sees.
def find_blender(client_directory: str | Path, search_locations=None) -> str | None:
    local = Path(client_directory) / "Tools" / "Blender" / BLENDER_EXECUTABLE
    if local.is_file():
        return str(local)
    for location in ENGINE_SEARCH_LOCATIONS if search_locations is None else search_locations:
        if not os.path.isdir(location):
            continue
        if "blender" not in str(location).lower():
            for foundation in os.scandir(location):
                if not foundation.is_dir() or FOUNDATION_FOLDER not in foundation.name.lower():
                    continue
                for version in os.scandir(foundation.path):
                    candidate = Path(version.path) / BLENDER_EXECUTABLE
                    if version.is_dir() and candidate.is_file():
                        return str(candidate)
        direct = Path(location) / BLENDER_EXECUTABLE
        if direct.is_file():
            return str(direct)
    return None


@dataclass
class BlendCheckOptions:
    import_options: ImportCheckOptions = field(default_factory=ImportCheckOptions)
    # The Blender to export with, found the way the engine finds it when left out.
    blender: str | None = None
    # The folder the client runs from, whose Tools\Blender the engine looks in first.
    client_directory: str = field(default_factory=lambda: os.environ.get("RESONITE_DIR", DEFAULT_CLIENT_DIRECTORY))
    search_locations: tuple[str, ...] | list[str] | None = None
    # The engine waits for Blender without a limit, but a check gives up after this and raises.
    export_timeout_seconds: float = DEFAULT_EXPORT_TIMEOUT_SECONDS


@dataclass
class BlendImportReport:
    blender: str | None
    export_exit_code: int | None
    report: ImportCheckReport


# BlenderInterface.ExportToGLTF's script, escaping above U+007F per UTF-16 unit as .NET does.
def export_script(output: str) -> str:
    escaped = output.replace("/", "\\").replace("\\", "\\\\")
    units = escaped.encode("utf-16-le")
    text = "".join(chr(unit) if unit <= 0x7F else f"\\u{unit:04x}"
                   for unit in (int.from_bytes(units[index:index + 2], "little") for index in range(0, len(units), 2)))
    return 'import bpy\nbpy.ops.export_scene.gltf(filepath=u"' + text + '")'


# Returns Blender's exit code, and the glb exists only if the export worked.
def export_to_glb(blender: str, blend_path: str | Path, glb_path: str | Path, timeout_seconds: float) -> int:
    source, output = Path(blend_path).resolve(), Path(glb_path).resolve()
    script = output.with_suffix(".export.py")
    script.write_text(export_script(str(output)), encoding="utf-8", newline="\n")
    try:
        completed = subprocess.run([blender, "--disable-autoexec", str(source), "--background", "--python", str(script)],
                                   capture_output=True, timeout=timeout_seconds, check=False)
        return completed.returncode
    finally:
        script.unlink(missing_ok=True)


def check_blend(blend_path: str | Path, options: BlendCheckOptions | None = None) -> BlendImportReport:
    options = options or BlendCheckOptions()
    if not Path(blend_path).is_file():
        raise FileNotFoundError(blend_path)
    fixed = options.import_options.fixed_findings
    unknown = sorted(set(fixed) - set(ALL_FINDING_IDS))
    if unknown:
        raise ValueError(f"Unknown finding ids: {', '.join(unknown)}.")
    gltf_options = dataclasses.replace(options.import_options,
                                       fixed_findings=[finding_id for finding_id in fixed if finding_id in FINDING_IDS])

    blender = options.blender or find_blender(options.client_directory, options.search_locations)
    if blender is None:
        return BlendImportReport(None, None, _only(BLEND_WITHOUT_BLENDER, fixed))
    with tempfile.TemporaryDirectory(prefix="resonite-assets-blend-") as folder:
        glb = Path(folder) / "export.glb"
        exit_code = export_to_glb(blender, blend_path, glb, options.export_timeout_seconds)
        report = check_file(glb, gltf_options) if glb.is_file() else _only(BLEND_EXPORT_FAILED, fixed)
    return BlendImportReport(blender, exit_code, report)


def _only(finding_id: str, fixed) -> ImportCheckReport:
    return ImportCheckReport([] if finding_id in fixed else [ImportFinding(finding_id, 1)])


# What the model import does to the blendshapes, skins and node transforms of an FBX file.
def check_fbx_file(path: str | Path, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    return check_fbx(FbxDocument.read_file(path), options)


def check_fbx(document: FbxDocument, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    options = options or ImportCheckOptions()
    _validate_fbx(options)
    scene = FbxScene(document)
    counts = dict.fromkeys(FBX_CHECK_FINDING_IDS, 0)
    names: dict[str, list[str]] = {finding_id: [] for finding_id in FBX_CHECK_FINDING_IDS}
    for model in (node for node in scene.objects if node.name == "Model" and object_kind(node) == "Mesh"):
        geometry = next((child for child in scene.children(model) if child.name == "Geometry" and object_kind(child) == "Mesh"), None)
        if geometry is not None:
            _check_fbx_geometry(scene, model, geometry, options, counts, names)
    for stack in (node for node in scene.objects if node.name == "AnimationStack" and _fbx_stack_holds_transform_keys(scene, document, node)):
        _name(counts, names, FBX_ANIMATION_TIME_SCALED, object_name(stack))
    for model in _imported_models(scene):
        if _fbx_mirrors(model):
            _name(counts, names, NEGATIVE_SCALE_NODE, object_name(model))
    for material in _fbx_drawn_materials(scene):
        _check_fbx_material(scene, material, counts, names)
    _check_fbx_expected_materials(scene, options, counts, names)
    return ImportCheckReport([ImportFinding(finding_id, counts[finding_id], tuple(names[finding_id])) for finding_id in FBX_CHECK_FINDING_IDS
                              if counts[finding_id] > 0 and finding_id not in options.fixed_findings])


def _validate_fbx(options: ImportCheckOptions) -> None:
    unknown = sorted(set(options.fixed_findings) - set(ALL_FINDING_IDS))
    if unknown:
        raise ValueError(f"Unknown finding ids: {', '.join(unknown)}.")
    _refuse_unknown_slots(options)
    if not math.isfinite(options.accept_strips_below) or options.accept_strips_below < 0:
        raise ValueError("accept_strips_below is a distance in mesh units, zero or more.")


# The import makes a material only for a mesh part, so one that no polygon uses never arrives.
def _fbx_drawn_materials(scene: FbxScene) -> list:
    drawn = {}
    for model in _imported_models(scene):
        geometry = next((child for child in scene.children(model) if child.name == "Geometry" and object_kind(child) == "Mesh"), None)
        layer = geometry.child("LayerElementMaterial") if geometry is not None else None
        if layer is None:
            continue
        indices = node_ints(layer.child("Materials"), "Materials")
        if indices is None or len(indices) == 0:
            continue
        materials = [child for child in scene.children(model) if child.name == "Material"]
        used = indices[:1] if node_text(layer.child("MappingInformationType")) == "AllSame" else np.unique(indices)
        for index in used:
            if 0 <= index < len(materials):
                drawn.setdefault(id(materials[index]), materials[index])
    return list(drawn.values())


def _fbx_texture_properties(scene: FbxScene, material) -> list[str]:
    return [name for child, name in scene.property_children(material) if child.name == "Texture"]


def _check_fbx_material(scene: FbxScene, material, counts: dict[str, int], names: dict[str, list[str]]) -> None:
    label = object_name(material)
    for connected in _fbx_texture_properties(scene, material):
        if connected in _FBX_METALLIC_PROPERTIES:
            _name(counts, names, FBX_METALLIC_TEXTURE_IGNORED, f"{label}/{connected}")
        elif connected not in _FBX_SLOT_OF_PROPERTY:
            _name(counts, names, FBX_TEXTURE_IGNORED, f"{label}/{connected}")
    opacity = number_property(material, "Opacity")
    if opacity is not None and opacity < 1:
        _name(counts, names, FBX_OPACITY_IGNORED, label)


def _check_fbx_expected_materials(scene: FbxScene, options: ImportCheckOptions, counts: dict[str, int], names: dict[str, list[str]]) -> None:
    for expected in sorted(options.expected_materials):
        found = next((node for node in _fbx_drawn_materials(scene) if object_name(node) == expected), None)
        if found is None:
            _name(counts, names, EXPECTED_MATERIAL_MISSING, expected)
            continue
        filled = {_FBX_SLOT_OF_PROPERTY.get(connected) for connected in _fbx_texture_properties(scene, found)}
        for slot in TEXTURE_SLOTS:
            if slot in options.expected_materials[expected] and slot not in filled:
                _name(counts, names, EXPECTED_TEXTURE_MISSING, f"{expected}/{slot}")


def _check_fbx_geometry(scene: FbxScene, model, geometry, options: ImportCheckOptions, counts: dict[str, int], names: dict[str, list[str]]) -> None:
    geometry_label = object_name(geometry)
    shapes = []
    for channel in _fbx_children(scene, geometry, "BlendShape", "BlendShapeChannel"):
        in_channel = [child for child in scene.children(channel) if child.name == "Geometry" and object_kind(child) == "Shape"]
        if len(in_channel) > 1:
            _name(counts, names, FBX_IN_BETWEEN_SHAPES_SPLIT, f"{geometry_label}/{object_name(channel)}")
        shapes += [(channel, shape, len(in_channel)) for shape in in_channel]
    for channel, shape, _ in shapes:
        if not _fbx_shape_arrives(shape):
            _name(counts, names, FBX_SHAPE_WITHOUT_NORMALS_DROPPED, f"{geometry_label}/{object_name(channel)}.{object_name(shape)}")

    conversion = fbx_to_mesh.convert_model(scene, model, FbxMeshOptions(
        allowed_losses=fbx_to_mesh.LOSS_NAMES, blend_shape_layout=FbxBlendShapeLayout.PER_SHAPE_AS_IMPORTED))
    counts[BONE_INFLUENCES_OVER_4] += next((loss.count for loss in conversion.losses if loss.name == fbx_to_mesh.BONE_INFLUENCES_OVER_4), 0)

    # The import drops a shape without normals before renaming duplicates.
    taken: set[str] = set()
    for index, (channel, shape, shapes_in_channel) in enumerate(shapes):
        if not _fbx_shape_arrives(shape):
            continue
        written = f"{imported_shape_name(channel)}.{imported_shape_name(shape)}"
        imported = written
        while imported in taken:
            imported += "_"
        taken.add(imported)
        if imported != written:
            counts[DUPLICATE_BLENDSHAPE_NAME] += 1
        if not object_name(channel) or not object_name(shape):
            _name(counts, names, FBX_UNNAMED_BLENDSHAPE, f"{geometry_label}/{imported}")
        if shapes_in_channel == 1:
            _name(counts, names, FBX_BLENDSHAPE_RENAMED, f"{geometry_label}/{object_name(channel)}")
        largest = _largest_delta(conversion.mesh, conversion.mesh.blend_shapes[index])
        accepted = (largest < options.accept_strips_below or imported in options.accepted_strips
                    or f"{geometry_label}/{imported}" in options.accepted_strips)
        if largest < BLENDSHAPE_KEEP_THRESHOLD and not accepted:
            _name(counts, names, EMPTY_BLENDSHAPE_STRIPPED, f"{geometry_label}/{imported}")


# Assimp's ShapeGeometry skips a shape that lacks Indexes, Vertices or Normals.
def _fbx_shape_arrives(shape) -> bool:
    return shape.child("Normals") is not None


FBX_TRANSFORM_PROPERTIES = ("Lcl Translation", "Lcl Rotation", "Lcl Scaling")


def _fbx_stack_holds_transform_keys(scene: FbxScene, document: FbxDocument, stack) -> bool:
    connections = document.node("Connections")
    transform_curve_nodes = {
        as_integer(connection.properties[1].value) for connection in (connections.children if connections is not None else [])
        if connection.name == "C" and len(connection.properties) >= 4 and as_text(connection.properties[0].value) == "OP"
        and as_text(connection.properties[3].value) in FBX_TRANSFORM_PROPERTIES}
    for layer in (child for child in scene.children(stack) if child.name == "AnimationLayer"):
        for curve_node in (child for child in scene.children(layer) if child.name == "AnimationCurveNode"):
            if not curve_node.properties or as_integer(curve_node.properties[0].value) not in transform_curve_nodes:
                continue
            for curve in (child for child in scene.children(curve_node) if child.name == "AnimationCurve"):
                key_time = curve.child("KeyTime")
                listed = key_time.properties[0].value if key_time is not None and key_time.properties else None
                if isinstance(listed, np.ndarray) and listed.size > 0:
                    return True
    return False


def _fbx_children(scene: FbxScene, geometry, deformer_kind: str, channel_kind: str):
    for deformer in scene.children(geometry):
        if deformer.name == "Deformer" and object_kind(deformer) == deformer_kind:
            yield from (child for child in scene.children(deformer) if child.name == "Deformer" and object_kind(child) == channel_kind)


def _imported_models(scene: FbxScene):
    seen: set[int] = set()
    pending = [node for node in scene.root_children() if node.name == "Model"][::-1]
    while pending:
        model = pending.pop()
        if id(model) in seen:
            continue
        seen.add(id(model))
        yield model
        pending += [child for child in scene.children(model) if child.name == "Model"][::-1]


# Only Lcl Scaling can mirror a node: rotations keep the handedness.
def _fbx_mirrors(model) -> bool:
    scale = vector3_property(model, "Lcl Scaling")
    return scale is not None and scale[0] * scale[1] * scale[2] < 0
