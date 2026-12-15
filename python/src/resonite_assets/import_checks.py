from __future__ import annotations

import os
import subprocess
import tempfile
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from .gltf import GltfFile, GltfMeshOptions, to_mesh
from .meshes import BlendShape, Mesh

# What Resonite's model import does to a glTF or glb file, found from the file alone. Every finding is described,
# with its engine source and who is responsible, in catalog/import_findings.json.

NEGATIVE_TEXCOORD = "negative-texcoord"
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

FINDING_IDS = (
    NEGATIVE_TEXCOORD, SKIN_WITHOUT_INVERSE_BIND_MATRICES, BONE_INFLUENCES_OVER_4, EMPTY_BLENDSHAPE_STRIPPED, DUPLICATE_BLENDSHAPE_NAME,
    MORPH_TARGET_WEIGHTS_IGNORED, VERTEX_COLOURS_LINEARISED_TWICE, NEUTRAL_BONE_VERTICES,
    ACCESSOR_WITHOUT_BUFFER_VIEW, METALLIC_ROUGHNESS_FACTORS_IGNORED, METALLIC_ROUGHNESS_TEXTURE_MISREAD, OCCLUSION_TEXTURE_IGNORED,
    ALPHA_MODE_IGNORED, DOUBLE_SIDED_IGNORED, UNLIT_IGNORED, NORMAL_SCALE_IGNORED, TEXTURE_TRANSFORM_IGNORED, TEXTURE_UV_SET_IGNORED,
    EMISSIVE_STRENGTH_IGNORED, MATERIAL_EXTENSION_IGNORED, SAMPLER_WRAP_MODE_LOST, SAMPLER_FILTER_IGNORED,
)
BLOCKING = frozenset({NEGATIVE_TEXCOORD, SKIN_WITHOUT_INVERSE_BIND_MATRICES, ACCESSOR_WITHOUT_BUFFER_VIEW})

BLEND_WITHOUT_BLENDER = "blend-without-blender"
BLEND_EXPORT_FAILED = "blend-export-failed"
BLEND_FINDING_IDS = (BLEND_WITHOUT_BLENDER, BLEND_EXPORT_FAILED)
ALL_FINDING_IDS = BLEND_FINDING_IDS + FINDING_IDS

# MeshX.IsValidBlendshapeValue: a blendshape survives when some delta component reaches this, in mesh units.
BLENDSHAPE_KEEP_THRESHOLD = np.float32(0.001)

# The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
NEUTRAL_BONE_NAME = "neutral_bone"

SLOT_COUNT = 4

# PBS_Metallic.OnAwake sets Metallic 0 and Smoothness 0.25, and the engine's PBS material mapper never changes them.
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
    # Off, as in the PBS preset (ModelImportSettings.PBS); only with it on are vertex colours linearised twice. A loss that
    # follows only from a setting the user chose is not a finding.
    import_vertex_colours: bool = False
    # Findings a client no longer has, because a mod there fixes them; each must be a known finding id.
    fixed_findings: tuple[str, ...] | list[str] = ()


@dataclass(frozen=True)
class ImportFinding:
    id: str
    count: int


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
    unknown = sorted(set(options.fixed_findings) - set(FINDING_IDS))
    if unknown:
        raise ValueError(f"Unknown finding ids: {', '.join(unknown)}.")

    counts = dict.fromkeys(FINDING_IDS, 0)
    counts[NEGATIVE_TEXCOORD] = sum(_negative_texcoords(file.item("materials", index)) for index in range(file.count("materials")))
    counts[SKIN_WITHOUT_INVERSE_BIND_MATRICES] = sum(
        "inverseBindMatrices" not in file.item("skins", index) for index in range(file.count("skins")))
    counts[ACCESSOR_WITHOUT_BUFFER_VIEW] = sum(
        "bufferView" not in file.item("accessors", index) and "sparse" not in file.item("accessors", index)
        for index in _primitive_accessors(file))
    for mesh_index in range(file.count("meshes")):
        _check_mesh(file, mesh_index, options, counts)
    for material_index in _used_materials(file):
        _check_material(file, file.item("materials", material_index), counts)

    return ImportCheckReport([ImportFinding(finding_id, counts[finding_id]) for finding_id in FINDING_IDS
                              if counts[finding_id] > 0 and finding_id not in options.fixed_findings])


# Each accessor a mesh primitive reads: its attributes, its indices and its morph targets.
def _primitive_accessors(file: GltfFile) -> set[int]:
    accessors: set[int] = set()
    for mesh_index in range(file.count("meshes")):
        for primitive in file.item("meshes", mesh_index)["primitives"]:
            accessors.update(primitive["attributes"].values())
            if "indices" in primitive:
                accessors.add(primitive["indices"])
            for target in primitive.get("targets", []):
                accessors.update(target.values())
    return accessors


# Every texture reference in a material, its extensions included, is an object holding "index"; one with a negative
# texCoord makes Assimp refuse the file.
def _negative_texcoords(element) -> int:
    if isinstance(element, dict):
        return sum(1 if name == "texCoord" and _is_number(value) and value < 0 else _negative_texcoords(value)
                   for name, value in element.items())
    if isinstance(element, list):
        return sum(_negative_texcoords(value) for value in element)
    return 0


def _is_number(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


# The engine imports a material only when a mesh uses it (ModelImporter.ImportMaterial per mesh MaterialIndex).
def _used_materials(file: GltfFile) -> list[int]:
    return sorted({primitive["material"] for mesh_index in range(file.count("meshes"))
                   for primitive in file.item("meshes", mesh_index)["primitives"] if "material" in primitive})


# What ModelImportSettings.PBS, the import dialog's default material, does with a glTF material: it reads the base and
# emissive colours and maps the texture slots by type, and reads nothing else Assimp hands it.
def _check_material(file: GltfFile, material: dict, counts: dict[str, int]) -> None:
    pbr = _child(material, "pbrMetallicRoughness")
    extensions = _child(material, "extensions")
    unlit = isinstance(extensions, dict) and UNLIT_EXTENSION in extensions
    textures = list(_texture_infos(material))
    samplers = [file.item("samplers", texture["sampler"]) for texture in
                (file.item("textures", info["index"]) for info in textures) if "sampler" in texture]
    findings = {
        METALLIC_ROUGHNESS_FACTORS_IGNORED: not unlit and (_number(pbr, "metallicFactor", 1) != ENGINE_METALLIC
                                                           or _number(pbr, "roughnessFactor", 1) != ENGINE_ROUGHNESS),
        METALLIC_ROUGHNESS_TEXTURE_MISREAD: _child(pbr, "metallicRoughnessTexture") is not None,
        OCCLUSION_TEXTURE_IGNORED: _child(material, "occlusionTexture") is not None,
        ALPHA_MODE_IGNORED: _child(material, "alphaMode") in ("BLEND", "MASK"),
        DOUBLE_SIDED_IGNORED: _child(material, "doubleSided") is True,
        UNLIT_IGNORED: unlit,
        NORMAL_SCALE_IGNORED: _number(_child(material, "normalTexture"), "scale", 1) != 1,
        TEXTURE_TRANSFORM_IGNORED: any(_child(_child(info, "extensions"), TEXTURE_TRANSFORM_EXTENSION) is not None for info in textures),
        TEXTURE_UV_SET_IGNORED: any(_number(info, "texCoord", 0) > 0 for info in textures),
        EMISSIVE_STRENGTH_IGNORED: _number(_child(extensions, EMISSIVE_STRENGTH_EXTENSION), "emissiveStrength", 1) != 1,
        MATERIAL_EXTENSION_IGNORED: isinstance(extensions, dict)
        and any(name not in (UNLIT_EXTENSION, EMISSIVE_STRENGTH_EXTENSION) for name in extensions),
        SAMPLER_WRAP_MODE_LOST: any(_number(sampler, "wrapS", REPEAT_WRAP) != REPEAT_WRAP
                                    or _number(sampler, "wrapT", REPEAT_WRAP) != REPEAT_WRAP for sampler in samplers),
        SAMPLER_FILTER_IGNORED: any(_number(sampler, "magFilter", 0) == NEAREST_FILTER for sampler in samplers),
    }
    for finding_id, found in findings.items():
        counts[finding_id] += bool(found)


def _child(parent, name: str):
    return parent.get(name) if isinstance(parent, dict) else None


# Compared in single precision, as Assimp hands the engine a float.
def _number(parent, name: str, fallback: float) -> np.float32:
    value = _child(parent, name)
    return np.float32(value if _is_number(value) else fallback)


# Every texture reference in a material: an object under a key ending in "Texture" that holds an index, at any depth, so
# the textures of material extensions count too.
def _texture_infos(element):
    if not isinstance(element, dict):
        return
    for name, value in element.items():
        if name.endswith("Texture") and isinstance(value, dict) and "index" in value:
            yield value
        yield from _texture_infos(value)


def _check_mesh(file: GltfFile, mesh_index: int, options: ImportCheckOptions, counts: dict[str, int]) -> None:
    mesh_element = file.item("meshes", mesh_index)
    for primitive in mesh_element["primitives"]:
        attributes = primitive["attributes"]
        vertices = file.accessor_count(attributes["POSITION"])
        if options.import_vertex_colours and "COLOR_0" in attributes:
            counts[VERTEX_COLOURS_LINEARISED_TWICE] += vertices
        counts[NEUTRAL_BONE_VERTICES] += _neutral_bone_weighted_vertices(file, attributes)
    counts[MORPH_TARGET_WEIGHTS_IGNORED] += sum(weight != 0 for weight in mesh_element.get("weights", []))

    conversion = to_mesh.convert(file, GltfMeshOptions(mesh_index=mesh_index, allowed_losses=to_mesh.LOSS_NAMES))
    counts[BONE_INFLUENCES_OVER_4] += next((loss.count for loss in conversion.losses if loss.name == to_mesh.BONE_INFLUENCES_OVER_4), 0)
    mesh = conversion.mesh
    counts[EMPTY_BLENDSHAPE_STRIPPED] += sum(not _survives_strip(mesh, shape) for shape in mesh.blend_shapes)
    counts[DUPLICATE_BLENDSHAPE_NAME] += len(mesh.blend_shapes) - len({shape.name for shape in mesh.blend_shapes})


def _neutral_bone_weighted_vertices(file: GltfFile, attributes: dict) -> int:
    neutral = _neutral_joint(file)
    if neutral is None or not all(name in attributes for name in SKINNING_ATTRIBUTES):
        return 0
    joints = file.read_unsigned(attributes["JOINTS_0"]).reshape(-1, SLOT_COUNT)
    weights = file.read_floats(attributes["WEIGHTS_0"]).reshape(-1, SLOT_COUNT)
    return int(np.count_nonzero(((joints == neutral) & (weights > 0)).any(axis=1)))


# The joint index of the node named neutral_bone in the first skin that lists it.
def _neutral_joint(file: GltfFile) -> int | None:
    for skin_index in range(file.count("skins")):
        for joint, node in enumerate(file.item("skins", skin_index)["joints"]):
            if file.item("nodes", node).get("name") == NEUTRAL_BONE_NAME:
                return joint
    return None


# MeshX.StripEmptyBlendshapes on the deltas ModelImporter.ImportMesh computes: Assimp stores each morphed position and
# normal as base plus delta; the importer subtracts the base position, and takes the difference of the two normals each
# normalized. Assimp drops TANGENT targets, so tangents never keep a shape. All of it in single precision, as the engine.
def _survives_strip(mesh: Mesh, shape: BlendShape) -> bool:
    count = mesh.vertex_count
    base_positions = np.asarray(mesh.positions, np.float32)
    for frame in shape.frames:
        positions = frame.dense(frame.position_deltas, count).astype(np.float32, copy=False)
        if _reaches((base_positions + positions) - base_positions):
            return True
        normals = frame.dense(frame.normal_deltas, count) if shape.has_normals else None
        if normals is not None and mesh.normals is not None:
            base_normals = np.asarray(mesh.normals, np.float32)
            if _reaches(_normalized(base_normals + normals.astype(np.float32, copy=False)) - _normalized(base_normals)):
                return True
    return False


def _reaches(deltas: np.ndarray) -> bool:
    return bool((np.abs(deltas) >= BLENDSHAPE_KEEP_THRESHOLD).any())


# float3.Normalized: zero stays zero, anything else is scaled by 1 / sqrt(x*x + y*y + z*z), summed left to right.
def _normalized(rows: np.ndarray) -> np.ndarray:
    x, y, z = rows[:, 0], rows[:, 1], rows[:, 2]
    length = np.sqrt((x * x + y * y) + z * z)
    zero = (x == 0) & (y == 0) & (z == 0)
    with np.errstate(divide="ignore"):
        scale = np.where(zero, np.float32(1), np.float32(1) / length).astype(np.float32)
    return rows * scale[:, None]


# Where Elements.Assets.BlenderInterface looks for Blender, after Tools\Blender in the client's folder.
ENGINE_SEARCH_LOCATIONS = (r"C:\Program Files", r"C:\Program Files (x86)", r"C:\Program Files (x86)\Steam\steamapps\common\Blender")
BLENDER_EXECUTABLE = "blender.exe"
FOUNDATION_FOLDER = "blender foundation"
DEFAULT_CLIENT_DIRECTORY = r"C:\Program Files (x86)\Steam\steamapps\common\Resonite"
DEFAULT_EXPORT_TIMEOUT_SECONDS = 600


# Finds Blender where BlenderInterface does: Tools\Blender\blender.exe in the client's folder, then the first
# "Blender Foundation\*\blender.exe" in directory order under each search location, then blender.exe directly in a
# location whose path says Blender. Directory order is the file system's, not sorted, as the engine sees it.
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
    # The Blender to export with. Left out, it is found the way the engine finds it.
    blender: str | None = None
    # The folder the client runs from, whose Tools\Blender the engine looks in first.
    client_directory: str = field(default_factory=lambda: os.environ.get("RESONITE_DIR", DEFAULT_CLIENT_DIRECTORY))
    search_locations: tuple[str, ...] | list[str] | None = None
    # The engine waits for Blender without a limit; a check gives up after this and raises.
    export_timeout_seconds: float = DEFAULT_EXPORT_TIMEOUT_SECONDS


@dataclass
class BlendImportReport:
    blender: str | None
    export_exit_code: int | None
    report: ImportCheckReport


# BlenderInterface.ExportToGLTF: the output path with every slash made a doubled backslash and every character above
# U+007F written as \uXXXX (one per UTF-16 unit, as .NET strings hold them), in a two-line script.
def export_script(output: str) -> str:
    escaped = output.replace("/", "\\").replace("\\", "\\\\")
    units = escaped.encode("utf-16-le")
    text = "".join(chr(unit) if unit <= 0x7F else f"\\u{unit:04x}"
                   for unit in (int.from_bytes(units[index:index + 2], "little") for index in range(0, len(units), 2)))
    return 'import bpy\nbpy.ops.export_scene.gltf(filepath=u"' + text + '")'


# Runs the engine's export of one .blend to glb and returns Blender's exit code; the glb exists only if it worked.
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
    gltf_options = ImportCheckOptions(options.import_options.import_vertex_colours,
                                      [finding_id for finding_id in fixed if finding_id in FINDING_IDS])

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
