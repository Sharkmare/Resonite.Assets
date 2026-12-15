# Writes the FBX fixtures that Blender's own exporter makes. Run inside Blender, from the repository root:
#   blender --background --factory-startup --python fixtures/fbx/export_blender_fixtures.py -- fixtures/fbx
# The exporter writes a creation time into each file, so the files are kept as committed and not rebuilt by the tests.
# Every export uses the exporter's defaults, which is what a user who presses Export gets, except that the tangent
# fixture turns on tangent space, which is off by default.
import sys
from pathlib import Path

import bpy

# A quad, a triangle and a pentagon sharing edges, so the import has to split corners and fan an n-gon.
POLYGON_POINTS = [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (1.0, 1.0, 0.0), (0.0, 1.0, 0.0), (2.0, 0.5, 0.0),
                  (0.5, 2.0, 0.0), (-0.5, 1.8, 0.3), (-0.8, 1.0, 0.2)]
POLYGON_FACES = [(0, 1, 2, 3), (1, 4, 2), (3, 2, 5, 6, 7)]
OBJECT_LOCATION = (0.25, -0.5, 1.0)
OBJECT_ROTATION = (0.3, 0.0, 0.7)
COLOURS = [(1.0, 0.0, 0.0, 1.0), (0.0, 1.0, 0.0, 0.5), (0.0, 0.0, 1.0, 1.0), (0.2, 0.4, 0.6, 0.8)]
STRIP_SEGMENTS = 4
STRIP_LENGTH = 2.0
SHAPE_OFFSETS = {"Raise": (0.0, 0.0, 0.5), "Widen": (0.25, 0.0, 0.0)}


def empty_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def mesh_object(name: str, points, faces) -> bpy.types.Object:
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(points, [], faces)
    mesh.update()
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    return obj


def export(directory: Path, name: str, **options) -> None:
    bpy.ops.export_scene.fbx(filepath=str(directory / f"{name}.fbx"), **options)


def polygons(directory: Path) -> None:
    empty_scene()
    obj = mesh_object("Polygons", POLYGON_POINTS, POLYGON_FACES)
    obj.location, obj.rotation_euler = OBJECT_LOCATION, OBJECT_ROTATION
    mesh = obj.data
    for layer, scale in (("UVMap", 1.0), ("Second", 0.5)):
        uv = mesh.uv_layers.new(name=layer)
        for loop in mesh.loops:
            x, y, _ = POLYGON_POINTS[loop.vertex_index]
            uv.data[loop.index].uv = (x * scale, y * scale + 0.125)
    colours = mesh.color_attributes.new("Col", "BYTE_COLOR", "CORNER")
    for loop in mesh.loops:
        colours.data[loop.index].color = COLOURS[loop.index % len(COLOURS)]
    for material_name in ("First", "Second"):
        mesh.materials.append(bpy.data.materials.new(material_name))
    mesh.polygons[2].material_index = 1
    mesh.polygons[2].use_smooth = True
    export(directory, "blender_polygons")


def strip(name: str) -> bpy.types.Object:
    points, faces = [], []
    for segment in range(STRIP_SEGMENTS + 1):
        z = STRIP_LENGTH * segment / STRIP_SEGMENTS
        points += [(-0.25, 0.0, z), (0.25, 0.0, z)]
        if segment:
            first = 2 * (segment - 1)
            faces.append((first, first + 1, first + 3, first + 2))
    return mesh_object(name, points, faces)


def skinned(directory: Path) -> None:
    empty_scene()
    armature = bpy.data.armatures.new("Rig")
    rig = bpy.data.objects.new("Rig", armature)
    bpy.context.scene.collection.objects.link(rig)
    bpy.context.view_layer.objects.active = rig
    bpy.ops.object.mode_set(mode="EDIT")
    lower = armature.edit_bones.new("Lower")
    lower.head, lower.tail = (0.0, 0.0, 0.0), (0.0, 0.0, STRIP_LENGTH / 2)
    upper = armature.edit_bones.new("Upper")
    upper.head, upper.tail, upper.parent = (0.0, 0.0, STRIP_LENGTH / 2), (0.0, 0.0, STRIP_LENGTH), lower
    bpy.ops.object.mode_set(mode="OBJECT")
    body = strip("Body")
    body.parent = rig
    body.modifiers.new("Armature", "ARMATURE").object = rig
    groups = {name: body.vertex_groups.new(name=name) for name in ("Lower", "Upper")}
    for vertex in body.data.vertices:
        upper_weight = vertex.co.z / STRIP_LENGTH
        groups["Lower"].add([vertex.index], 1.0 - upper_weight, "REPLACE")
        groups["Upper"].add([vertex.index], upper_weight, "REPLACE")
    export(directory, "blender_skinned")


def shape_keys(directory: Path) -> None:
    empty_scene()
    body = strip("Shapes")
    body.shape_key_add(name="Basis")
    for name, (dx, dy, dz) in SHAPE_OFFSETS.items():
        key = body.shape_key_add(name=name)
        for index, point in enumerate(key.data):
            if index % 2:
                point.co = (point.co.x + dx, point.co.y + dy, point.co.z + dz)
    export(directory, "blender_shape_keys")


def tangents(directory: Path) -> None:
    empty_scene()
    body = strip("Tangents")
    uv = body.data.uv_layers.new(name="UVMap")
    for loop in body.data.loops:
        x, _, z = body.data.vertices[loop.vertex_index].co
        uv.data[loop.index].uv = (x + 0.5, z / STRIP_LENGTH)
    body.data.polygons[1].use_smooth = True
    export(directory, "blender_tangents", use_tspace=True)


def main(arguments: list[str]) -> None:
    directory = Path(arguments[0]).resolve()
    directory.mkdir(parents=True, exist_ok=True)
    polygons(directory)
    skinned(directory)
    shape_keys(directory)
    tangents(directory)


if __name__ == "__main__":
    main(sys.argv[sys.argv.index("--") + 1:])
