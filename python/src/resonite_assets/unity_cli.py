from __future__ import annotations

import json
from pathlib import Path
from typing import Callable, TextIO

from .binary import AssetFormatError
from .model_check import UsageError
from . import meshes
from .meshes import ColorProfile
from .unity import bone_paths, UnityMeshOptions, unity_mesh_to_mesh, AssetBytes, UnityFile, UnityMaterial, UnityHumanDescription, UnityMesh, UnityPackage, UnityTextureImporter, json_form

USAGE = "unity takes: package <file.unitypackage> | documents <file> | meta <file.meta> | material <file.mat> | texture-importer <file.meta> | documents-each <list file> | materials-each <list file> | texture-importers-each <list file> | mesh <file.asset> | mesh-to-meshx <file.asset> <out.meshx> [--bone-names <file> | --bone-paths <file>] [--vertex-colours linear|srgb] | human-description <file.meta> | human-descriptions-each <list file> | meshes-each <list file>"


def run(arguments: list[str], output: TextIO) -> int:
    match arguments:
        case ["package", package]:
            _write(output, json_form.package(UnityPackage.read_file(package, AssetBytes.NONE)))
        case ["documents", path]:
            _write(output, json_form.documents(UnityFile.read_file(path)))
        case ["meta", path]:
            _write(output, json_form.node(UnityFile.read_meta(Path(path).read_bytes(), Path(path).name)))
        case ["material", path]:
            _write(output, json_form.material(UnityMaterial.read_file(path)))
        case ["texture-importer", path]:
            _write(output, json_form.texture_importer(UnityTextureImporter.read_file(path)))
        case ["documents-each", listing]:
            _each(listing, output, _listed_documents)
        case ["mesh", path]:
            _write(output, json_form.mesh(UnityMesh.read_file(path)))
        case ["mesh-to-meshx", path, target, *options]:
            _mesh_to_meshx(path, target, options, output)
        case ["meshes-each", listing]:
            _each(listing, output, lambda path: ("mesh", json_form.mesh(UnityMesh.read_file(path))))
        case ["human-description", path]:
            _write(output, json_form.human_description(UnityHumanDescription.read_file(path)))
        case ["human-descriptions-each", listing]:
            _each(listing, output, lambda path: ("human_description", json_form.human_description(UnityHumanDescription.read_file(path))))
        case ["texture-importers-each", listing]:
            _each(listing, output, lambda path: ("texture_importer", json_form.texture_importer(UnityTextureImporter.read_file(path))))
        case ["materials-each", listing]:
            _each(listing, output, lambda path: ("material", json_form.material(UnityMaterial.read_file(path))))
        case _:
            raise UsageError(USAGE)
    return 0


def _mesh_to_meshx(path: str, target: str, options: list[str], output: TextIO) -> None:
    bone_names = None
    bone_path_file = None
    profile = ColorProfile.Linear
    if len(options) % 2:
        raise UsageError(f"{options[-1]} needs a value.")
    for flag, value in zip(options[0::2], options[1::2]):
        if flag == "--bone-names":
            bone_names = Path(value).read_text(encoding="utf-8").splitlines()
        elif flag == "--bone-paths":
            bone_path_file = value
        elif flag == "--vertex-colours":
            if value not in ("linear", "srgb"):
                raise UsageError("--vertex-colours takes linear or srgb.")
            profile = ColorProfile.Linear if value == "linear" else ColorProfile.sRGB
        else:
            raise UsageError(f"mesh-to-meshx has no option {flag}.")
    unity_mesh = UnityMesh.read_file(path)
    if bone_path_file is not None:
        if bone_names is not None:
            raise UsageError("Give --bone-names or --bone-paths, not both.")
        bone_names = bone_paths.bone_names(unity_mesh, Path(bone_path_file).read_text(encoding="utf-8").splitlines())
    mesh = unity_mesh_to_mesh(unity_mesh, UnityMeshOptions(bone_names, profile))
    meshes.write_file(target, mesh)
    _write(output, {"vertices": mesh.vertex_count, "submeshes": len(mesh.submeshes), "bones": len(mesh.bones),
                    "blend_shapes": len(mesh.blend_shapes), "uv_channels": len(mesh.uv_channels)})


def _each(listing: str, output: TextIO, convert: Callable[[str], tuple[str, object]]) -> None:
    """One JSON line per file named in the list: what convert makes of it, or why it was refused."""
    for path in Path(listing).read_text(encoding="utf-8").split("\n"):
        path = path.rstrip("\r")
        if not path:
            continue
        line = {"file": path}
        try:
            key, value = convert(path)
            line[key] = value
        except AssetFormatError as error:
            line["refused"] = str(error)
        output.write(json.dumps(line, ensure_ascii=False, separators=(",", ":")) + "\n")


def _listed_documents(path: str) -> tuple[str, object]:
    if path.lower().endswith(".meta"):
        return "meta", json_form.node(UnityFile.read_meta(Path(path).read_bytes(), Path(path).name))
    return "documents", json_form.documents(UnityFile.read_file(path))


def _write(output: TextIO, value) -> None:
    output.write(json.dumps(value, ensure_ascii=False, indent=2) + "\n")
