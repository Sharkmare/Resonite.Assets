from __future__ import annotations

import enum
import os
import sys
import uuid
from pathlib import Path
from typing import TextIO

from . import animj, animx, datatrees, describe, image_cli, meshes, model_check, packages, unity_cli
from .animations import Animation
from .binary import AssetFormatError
from .compression import AssetEncoding
from .datatrees import DataTreeCompression

SUCCEEDED, FAILED, MISUSED = 0, 1, 2

USAGE = """usage:
  resonite-assets info <file>
  resonite-assets convert <input> <output> [--encoding plain|lz4|lzma|brotli]
  resonite-assets package tree <package> [<output>]
  resonite-assets package extract <package> <folder>
  resonite-assets package pack <folder> <package>
  resonite-assets unity package <file.unitypackage>
  resonite-assets unity documents <file> | unity meta <file.meta> | unity material <file.mat> | unity documents-each <list file> | unity materials-each <list file> | unity texture-importer <file.meta> | unity texture-importers-each <list file> | unity human-description <file.meta> | unity human-descriptions-each <list file> | unity mesh <file.asset> | unity meshes-each <list file> | unity mesh-to-meshx <file.asset> <out.meshx> [--bone-names <file> | --bone-paths <file>] [--vertex-colours linear|srgb]
  resonite-assets image decode <file> | image to-png <input> <output.png> | image to-dds <input> <output.dds> [--storage bgra8|rgba16f|rgba32f] [--filter NAME] [--edge wrap|clamp] [--colour-space srgb|linear] [--normal-map] [--alpha-cutoff N] | image atlas <file>
  resonite-assets check <model> [--import-vertex-colours] [--fixed ID[,ID]] [--fail-on ID[,ID]] [--expect-materials <file.json>] [--accept-strip NAME] [--accept-strips-below UNITS] [--blender <blender.exe>]

The extension names the format: .meshx, .animx, .animj, .bson, .json (data tree as typed JSON),
.brson, .lz4bson, .7zbson, .frdt (data tree files) and .resonitepackage.
convert stays within one kind: mesh to mesh, animation to animation, data tree to data tree.
check reads .glb, .gltf, .fbx or .blend and prints what Resonite's model import does to it; exit 3 means it would not import.
"""


UsageError = model_check.UsageError


class AssetKind(enum.Enum):
    MESH = "mesh"
    ANIMATION = "animation"
    DATA_TREE = "data tree"
    PACKAGE = "package"


class FileFormat(enum.Enum):
    MESHX = "meshx"
    ANIMX = "animx"
    ANIMJ = "animj"
    BSON = "bson"
    DATA_TREE_JSON = "data tree json"
    DATA_TREE_FILE = "data tree file"
    PACKAGE = "package"

    @property
    def kind(self) -> AssetKind:
        return _KINDS[self]


_KINDS = {
    FileFormat.MESHX: AssetKind.MESH,
    FileFormat.ANIMX: AssetKind.ANIMATION,
    FileFormat.ANIMJ: AssetKind.ANIMATION,
    FileFormat.BSON: AssetKind.DATA_TREE,
    FileFormat.DATA_TREE_JSON: AssetKind.DATA_TREE,
    FileFormat.DATA_TREE_FILE: AssetKind.DATA_TREE,
    FileFormat.PACKAGE: AssetKind.PACKAGE,
}

_EXTENSIONS = {
    ".meshx": FileFormat.MESHX,
    ".animx": FileFormat.ANIMX,
    ".animj": FileFormat.ANIMJ,
    ".bson": FileFormat.BSON,
    ".json": FileFormat.DATA_TREE_JSON,
    **{extension: FileFormat.DATA_TREE_FILE for extension in datatrees.HEADERLESS_COMPRESSION},
    ".frdt": FileFormat.DATA_TREE_FILE,
    ".resonitepackage": FileFormat.PACKAGE,
}


class Encoding(enum.Enum):
    PLAIN = "plain"
    LZ4 = "lz4"
    LZMA = "lzma"
    BROTLI = "brotli"


def format_of(path: str | Path) -> FileFormat:
    extension = Path(path).suffix.lower()
    if extension not in _EXTENSIONS:
        raise UsageError(f"No asset format uses the extension '{extension}'.")
    return _EXTENSIONS[extension]


def parse_encoding(name: str) -> Encoding:
    try:
        return Encoding(name.lower())
    except ValueError:
        raise UsageError(f"'{name}' is not an encoding: use plain, lz4, lzma or brotli.") from None


def _asset_encoding(encoding: Encoding) -> AssetEncoding:
    if encoding == Encoding.BROTLI:
        raise UsageError("MeshX and AnimX are stored plain, lz4 or lzma.")
    return AssetEncoding[encoding.name]


def _data_tree_compression(encoding: Encoding) -> DataTreeCompression:
    if encoding == Encoding.PLAIN:
        raise UsageError("A data tree file is stored lz4, lzma or brotli; write .bson for the plain tree.")
    return DataTreeCompression[encoding.name]


def check_encoding_fits(path: str | Path, encoding: Encoding | None) -> None:
    if encoding is None:
        return
    file_format = format_of(path)
    if file_format in (FileFormat.MESHX, FileFormat.ANIMX):
        _asset_encoding(encoding)
    elif file_format == FileFormat.DATA_TREE_FILE:
        _data_tree_compression(encoding)
    else:
        raise UsageError(f"{Path(path).suffix} has no encoding to choose.")


# Checked before the input opens, so a bad argument exits 2 even when the input is broken.
def check_convertible(source: str, target: str, encoding: Encoding | None) -> None:
    kind = format_of(source).kind
    if kind != format_of(target).kind:
        raise UsageError(f"{Path(source).name} and {Path(target).name} hold different kinds of asset.")
    if kind == AssetKind.PACKAGE:
        raise UsageError("Packages are rebuilt with 'package extract' and 'package pack'.")
    check_encoding_fits(target, encoding)


def check_data_tree_target(target: str) -> None:
    if format_of(target).kind != AssetKind.DATA_TREE:
        raise UsageError(f"{Path(target).name} is not a data tree format.")


# A failed write leaves no file behind.
def write_whole(target: str | Path, write) -> None:
    target = Path(target)
    staged = target.resolve().parent / f".{uuid.uuid4().hex}{target.suffix}"
    try:
        write(staged)
        os.replace(staged, target)
    finally:
        staged.unlink(missing_ok=True)


def read_animation(path: str | Path) -> Animation:
    return animj.read_file(path) if format_of(path) == FileFormat.ANIMJ else animx.read_file(path)


def write_animation(path: str | Path, animation: Animation, encoding: Encoding | None) -> None:
    if format_of(path) == FileFormat.ANIMJ:
        animj.write_file(path, animation)
    elif encoding is not None:
        animx.write_file(path, animation, _asset_encoding(encoding))
    else:
        animx.write_file(path, animation)


def write_mesh(path: str | Path, mesh: meshes.Mesh, encoding: Encoding | None) -> None:
    if encoding is not None:
        meshes.write_file(path, mesh, _asset_encoding(encoding))
    else:
        meshes.write_file(path, mesh)


def read_data_tree(path: str | Path) -> dict:
    file_format = format_of(path)
    if file_format == FileFormat.BSON:
        tree = datatrees.bson_read(Path(path).read_bytes())
    elif file_format == FileFormat.DATA_TREE_JSON:
        tree = datatrees.json_loads(Path(path).read_bytes())
    else:
        return datatrees.read_file(path)
    if not isinstance(tree, dict):
        raise AssetFormatError("The root of a data tree is a dictionary.")
    return tree


def write_data_tree(path: str | Path, tree: dict, encoding: Encoding | None) -> None:
    file_format = format_of(path)
    if file_format == FileFormat.BSON:
        Path(path).write_bytes(datatrees.bson_write(tree))
    elif file_format == FileFormat.DATA_TREE_JSON:
        Path(path).write_text(datatrees.json_dumps(tree), encoding="utf-8", newline="")
    else:
        compression = _data_tree_compression(encoding) if encoding is not None else datatrees.headerless_compression_for(path) or datatrees.DataTreeCompression.BROTLI
        datatrees.write_file(path, tree, compression)


def describe_file(path: str, output: TextIO) -> None:
    kind = format_of(path).kind
    if kind == AssetKind.MESH:
        describe.describe_mesh(meshes.read_file(path), output)
    elif kind == AssetKind.ANIMATION:
        describe.describe_animation(read_animation(path), output)
    elif kind == AssetKind.DATA_TREE:
        describe.describe_data_tree(read_data_tree(path), output)
    else:
        with packages.ResonitePackage(path) as package:
            describe.describe_package(package, output)


def convert(source: str, target: str | Path, encoding: Encoding | None) -> None:
    kind = format_of(source).kind
    if kind == AssetKind.MESH:
        write_mesh(target, meshes.read_file(source), encoding)
    elif kind == AssetKind.ANIMATION:
        write_animation(target, read_animation(source), encoding)
    else:
        write_data_tree(target, read_data_tree(source), encoding)


def _encoding_option(options: list[str]) -> Encoding | None:
    if not options:
        return None
    if len(options) == 2 and options[0] == "--encoding":
        return parse_encoding(options[1])
    raise UsageError(f"Unknown options: {' '.join(options)}")


def run(args: list[str], output: TextIO, errors: TextIO) -> int:
    try:
        match args:
            case ["unity", *unity_arguments]:
                return unity_cli.run(unity_arguments, output)
            case ["image", *image_arguments]:
                return image_cli.run(image_arguments, output, write_whole)
            case ["check", model, *options]:
                return model_check.run(model, options, output)
            case ["info", path]:
                describe_file(path, output)
            case ["convert", source, target, *options]:
                encoding = _encoding_option(options)
                check_convertible(source, target, encoding)
                write_whole(target, lambda staged: convert(source, staged, encoding))
            case ["package", "tree", package_path]:
                with packages.ResonitePackage(package_path) as package:
                    output.write(datatrees.json_dumps(package.read_main_tree()) + "\n")
            case ["package", "tree", package_path, target]:
                check_data_tree_target(target)
                with packages.ResonitePackage(package_path) as package:
                    tree = package.read_main_tree()
                write_whole(target, lambda staged: write_data_tree(staged, tree, None))
            case ["package", "extract", package_path, folder]:
                with packages.ResonitePackage(package_path) as package:
                    packages.extract(package, folder)
            case ["package", "pack", folder, package_path]:
                write_whole(package_path, lambda staged: _pack_to(folder, staged))
            case _:
                errors.write(USAGE)
                return MISUSED
        return SUCCEEDED
    except UsageError as error:
        errors.write(f"{error}\n")
        return MISUSED
    # Past argument checking, anything raised is a file that could not be read or written.
    except Exception as error:
        errors.write(f"{error or type(error).__name__}\n")
        return FAILED


def _pack_to(folder: str, package_path: Path) -> None:
    with open(package_path, "wb") as package_file:
        packages.pack(folder, package_file)


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    return run(sys.argv[1:], sys.stdout, sys.stderr)
