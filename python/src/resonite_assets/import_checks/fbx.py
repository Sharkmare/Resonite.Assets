from __future__ import annotations

from pathlib import Path

import numpy as np

from ..engine_import import unique_name
from ..fbx.document import FbxDocument
from ..fbx import to_mesh as fbx_to_mesh
from ..fbx.scene import (FbxScene, as_integer, as_text, object_kind, imported_shape_name, mesh_geometries, node_ints, node_text, number_property, object_name, vector3_property)
from ..fbx.to_mesh import FbxBlendShapeLayout, FbxMeshOptions
from .ids import (ALL_FINDING_IDS, BONE_INFLUENCES_OVER_4, DUPLICATE_BLENDSHAPE_NAME, EMPTY_BLENDSHAPE_STRIPPED, EXPECTED_MATERIAL_MISSING, EXPECTED_TEXTURE_MISSING, FBX_ANIMATION_TIME_SCALED, FBX_BLENDSHAPE_RENAMED, FBX_CHECK_FINDING_IDS, FBX_IN_BETWEEN_SHAPES_SPLIT, FBX_METALLIC_TEXTURE_IGNORED, FBX_OPACITY_IGNORED, FBX_SHAPE_WITHOUT_NORMALS_DROPPED, FBX_TEXTURE_IGNORED, FBX_UNNAMED_BLENDSHAPE, NEGATIVE_SCALE_NODE)
from .report import ImportCheckOptions, ImportCheckReport, ImportFinding, TEXTURE_SLOTS, _name, _strips, _validate


# Texture connections the import carries to a material map, by slot.
_FBX_SLOT_OF_PROPERTY = {"DiffuseColor": "baseColor", "Maya|TEX_color_map": "baseColor", "Maya|baseColor": "baseColor", "3dsMax|Parameters|base_color_map": "baseColor", "Maya|TEX_roughness_map": "metallicRoughness", "Maya|diffuseRoughness": "metallicRoughness", "3dsMax|Parameters|roughness_map": "metallicRoughness", "NormalMap": "normal", "Bump": "normal", "Maya|TEX_normal_map": "normal", "Maya|normalCamera": "normal", "3dsMax|Parameters|bump_map": "normal", "AmbientColor": "occlusion", "Maya|TEX_ao_map": "occlusion", "EmissiveColor": "emissive", "EmissiveFactor": "emissive", "Maya|TEX_emissive_map": "emissive", "Maya|emissionColor": "emissive", "ReflectionFactor": "metallicRoughness", "Maya|TEX_metallic_map": "metallicRoughness", "Maya|metalness": "metallicRoughness", "3dsMax|Parameters|metalness_map": "metallicRoughness"}
_FBX_METALLIC_PROPERTIES = frozenset(("ReflectionFactor", "Maya|TEX_metallic_map", "Maya|metalness", "3dsMax|Parameters|metalness_map"))


# What the model import does to the blendshapes, skins and node transforms of an FBX file.
def check_fbx_file(path: str | Path, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    return check_fbx(FbxDocument.read_file(path), options)


def check_fbx(document: FbxDocument, options: ImportCheckOptions | None = None) -> ImportCheckReport:
    options = options or ImportCheckOptions()
    _validate(options, ALL_FINDING_IDS)
    scene = FbxScene(document)
    counts = dict.fromkeys(FBX_CHECK_FINDING_IDS, 0)
    names: dict[str, list[str]] = {finding_id: [] for finding_id in FBX_CHECK_FINDING_IDS}
    for model in (node for node in scene.objects if node.name == "Model" and object_kind(node) == "Mesh"):
        geometry = next(mesh_geometries(scene, model), None)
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


# The import makes a material only for a mesh part, so one that no polygon uses never arrives.
def _fbx_drawn_materials(scene: FbxScene) -> list:
    drawn = {}
    for model in _imported_models(scene):
        geometry = next(mesh_geometries(scene, model), None)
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
        imported = unique_name(written, taken)
        if imported != written:
            counts[DUPLICATE_BLENDSHAPE_NAME] += 1
        if not object_name(channel) or not object_name(shape):
            _name(counts, names, FBX_UNNAMED_BLENDSHAPE, f"{geometry_label}/{imported}")
        if shapes_in_channel == 1:
            _name(counts, names, FBX_BLENDSHAPE_RENAMED, f"{geometry_label}/{object_name(channel)}")
        if _strips(conversion.mesh, conversion.mesh.blend_shapes[index], imported, geometry_label, options):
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
