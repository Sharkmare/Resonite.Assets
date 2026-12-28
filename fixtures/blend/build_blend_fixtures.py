"""Writes the .blend fixtures, kept as committed because Blender writes timestamps and pointers into each file.

Run from the repository root:
    blender --background --factory-startup --python fixtures/blend/build_blend_fixtures.py -- fixtures/blend
"""
import struct
import sys
import zlib
from pathlib import Path

import bpy
import zstandard

TRIANGLE = [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)]
FAINT_OFFSET = 0.0005
CLEAR_OFFSET = 0.25


def white_pixel_png() -> bytes:
    def chunk(kind: bytes, body: bytes) -> bytes:
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    header = struct.pack(">IIBBBBB", 1, 1, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(b"\x00\xff\xff\xff\xff")) + chunk(b"IEND", b"")


def empty_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def triangle(name: str, with_uv: bool) -> bpy.types.Object:
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(TRIANGLE, [], [(0, 1, 2)])
    if with_uv:
        layer = mesh.uv_layers.new(name="UVMap")
        for loop, coordinate in zip(layer.data, [(0.0, 0.0), (1.0, 0.0), (0.0, 1.0)]):
            loop.uv = coordinate
    item = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(item)
    return item


def textured_material(name: str) -> bpy.types.Material:
    image = bpy.data.images.new(name, 1, 1, alpha=True)
    image.pack(data=white_pixel_png(), data_len=len(white_pixel_png()))
    image.source = "FILE"
    material = bpy.data.materials.new(name)
    material.use_nodes = True
    nodes = material.node_tree.nodes
    texture = nodes.new("ShaderNodeTexImage")
    texture.image = image
    material.node_tree.links.new(texture.outputs["Color"], nodes["Principled BSDF"].inputs["Base Color"])
    return material


def save(directory: Path, name: str, compress: bool = True) -> None:
    bpy.context.preferences.filepaths.save_version = 0
    path = directory / f"{name}.blend"
    bpy.ops.wm.save_as_mainfile(filepath=str(path), compress=False)
    # Blender stores the home folder, so a neutral name of the same length replaces it before compressing.
    home = Path.home()
    neutral = home.with_name(("owner" * len(home.name))[: len(home.name)])
    content = path.read_bytes().replace(str(home).encode(), str(neutral).encode())
    path.write_bytes(zstandard.ZstdCompressor().compress(content) if compress else content)


def textured_triangle(directory: Path) -> None:
    empty_scene()
    triangle("Triangle", with_uv=True).data.materials.append(textured_material("White"))
    save(directory, "textured_triangle")
    save(directory, "uncompressed_triangle", compress=False)


def textured_without_uv(directory: Path) -> None:
    empty_scene()
    triangle("Triangle", with_uv=False).data.materials.append(textured_material("White"))
    save(directory, "textured_without_uv")


# Both keys lift a vertex out of the triangle's plane, so the normals change with them.
def shape_keys(directory: Path) -> None:
    empty_scene()
    item = triangle("Face", with_uv=True)
    item.shape_key_add(name="Basis")
    for name, offset in (("Faint", FAINT_OFFSET), ("Clear", CLEAR_OFFSET)):
        key = item.shape_key_add(name=name)
        key.data[1].co.z += offset
    save(directory, "shape_keys")


# The key slides a vertex within the plane, so no normal changes and Blender writes its NORMAL target with no data.
def rigid_shape_key(directory: Path) -> None:
    empty_scene()
    item = triangle("Face", with_uv=True)
    item.shape_key_add(name="Basis")
    item.shape_key_add(name="Slide").data[1].co.y += CLEAR_OFFSET
    save(directory, "rigid_shape_key")


def main(arguments: list[str]) -> None:
    directory = Path(arguments[0]).resolve()
    directory.mkdir(parents=True, exist_ok=True)
    for build in (textured_triangle, textured_without_uv, shape_keys, rigid_shape_key):
        build(directory)
    # Blender cannot open this, so the export the engine runs writes nothing.
    (directory / "not_a_blend.blend").write_bytes(b"This is not a Blender file.\n")


if __name__ == "__main__":
    main(sys.argv[sys.argv.index("--") + 1:])
