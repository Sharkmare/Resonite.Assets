from __future__ import annotations

from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from . import to_animation, to_mesh, transforms
from .document import FbxDocument, FbxNode
from .scene import FbxScene, as_integer, as_text, node_doubles, node_integer, node_ints, node_text, object_kind, object_name
from .scene_types import (FbxAnimationStackInfo, FbxBindPose, FbxBindPoseEntry, FbxCluster, FbxGlobalSettings, FbxInheritType,
                          FbxMaterial, FbxMeshGeometry, FbxModel, FbxPropertyValue, FbxRotationOrder, FbxSkin, FbxTexture,
                          FbxTextureLink, FbxTransformProperties, read_properties)

_TICKS_PER_SECOND = 46186158000.0
_MATRIX_ENTRIES = 16


class FbxSceneFile:
    CUBIC_TANGENTS = to_animation.CUBIC_TANGENTS
    MIXED_INTERPOLATION = to_animation.MIXED_INTERPOLATION
    BETWEEN_KEY_MOTION = to_animation.BETWEEN_KEY_MOTION
    SHEARED_KEYS = to_animation.SHEARED_KEYS
    NEGATIVE_KEY_TIMES = to_animation.NEGATIVE_KEY_TIMES
    UNSUPPORTED_CURVE_NODES = to_animation.UNSUPPORTED_CURVE_NODES
    ANIMATION_LOSS_NAMES = to_animation.ANIMATION_LOSS_NAMES

    def __init__(self, document: FbxDocument, scene: FbxScene):
        self.document = document
        self.scene = scene
        self.settings: FbxGlobalSettings | None = None
        self.models: list[FbxModel] = []
        self.roots: list[FbxModel] = []
        self.materials: list[FbxMaterial] = []
        self.skins: list[FbxSkin] = []
        self.animation_stacks: list[FbxAnimationStackInfo] = []

    @staticmethod
    def read_file(path: str | Path) -> "FbxSceneFile":
        return FbxSceneFile.read(FbxDocument.read_file(path))

    @staticmethod
    def read(document: FbxDocument) -> "FbxSceneFile":
        return _SceneReader(document).read()

    def convert_mesh(self, model: FbxModel, options: to_mesh.FbxMeshOptions | None = None) -> to_mesh.FbxMeshConversion:
        return to_mesh.convert_model(self.scene, model.node, options or to_mesh.FbxMeshOptions())

    def convert_animation(self, options: to_animation.FbxAnimationOptions | None = None) -> to_animation.FbxAnimationConversion:
        return to_animation.FbxAnimationConverter(self, options or to_animation.FbxAnimationOptions()).convert()


def _node_id(node: FbxNode) -> int:
    identifier = as_integer(node.properties[0].value) if node.properties else None
    if identifier is None:
        raise AssetFormatError(f"A {node.name} has no id.")
    return identifier


def _matrix(owner: FbxNode, name: str) -> list[float]:
    values = node_doubles(owner.child(name), name)
    if values is None or len(values) != _MATRIX_ENTRIES:
        raise AssetFormatError(f"'{object_name(owner)}' has no 4x4 {name}.")
    return transforms.from_file_order(values)


def _transform_of(properties: dict[str, FbxPropertyValue], model: str) -> FbxTransformProperties:
    def vector(name: str, fill: float) -> tuple[float, float, float]:
        if name not in properties:
            return fill, fill, fill
        value = properties[name]
        if len(value.values) < 3:
            raise AssetFormatError(f"Property '{name}' is not three numbers.")
        numbers = value.number(0), value.number(1), value.number(2)
        transforms.require_usable(numbers, f"Model '{model}' property '{name}'")
        return numbers

    order = int(properties["RotationOrder"].number()) if "RotationOrder" in properties else 0
    if order < 0 or order > FbxRotationOrder.SPHERIC_XYZ:
        raise AssetFormatError(f"Rotation order {order} is not an FBX Euler order.")
    inherit = int(properties["InheritType"].number()) if "InheritType" in properties else int(FbxInheritType.RSrs)
    if inherit != FbxInheritType.RSrs:
        raise NotImplementedError(f"fbx-inherit-type: inherit type {inherit} composes a child with its parent differently "
                                  "from the plain matrix product this reader applies.")
    if "RotationActive" in properties and properties["RotationActive"].number() == 0:
        raise NotImplementedError("fbx-rotation-inactive: a model with RotationActive off takes its pre and post rotation "
                                  "differently from the composition this reader applies.")
    return FbxTransformProperties(
        vector("Lcl Translation", 0), vector("RotationOffset", 0), vector("RotationPivot", 0), vector("PreRotation", 0),
        vector("Lcl Rotation", 0), vector("PostRotation", 0), vector("ScalingOffset", 0), vector("ScalingPivot", 0),
        vector("Lcl Scaling", 1), vector("GeometricTranslation", 0), vector("GeometricRotation", 0), vector("GeometricScaling", 1),
        FbxRotationOrder(order), True, FbxInheritType.RSrs)


# Builds the scene from a document, composing each transform as the FBX SDK does.
class _SceneReader:
    def __init__(self, document: FbxDocument):
        self._document = document
        self._scene = FbxScene(document)
        self._models_by_id: dict[int, FbxModel] = {}
        self._connections: list[tuple[str | None, int, int, str | None]] = []

    def read(self) -> FbxSceneFile:
        scene = self._scene
        file = FbxSceneFile(self._document, scene)
        self._read_connections()
        file.settings = self._read_settings()
        models = []
        for node in (node for node in scene.objects if node.name == "Model"):
            identifier = _node_id(node)
            properties = read_properties(node)
            model = FbxModel(node, identifier, object_name(node), object_kind(node), _transform_of(properties, object_name(node)), properties)
            model.local_matrix = transforms.local_matrix(model.transform)
            model.geometric_matrix = transforms.geometric_matrix(model.transform)
            model.engine_transform, model.has_shear = transforms.to_engine(model.local_matrix)
            self._models_by_id[identifier] = model
            models.append(model)
        for model in models:
            for child in (child for child in scene.children(model.node) if child.name == "Model"):
                child_model = self._models_by_id[_node_id(child)]
                child_model.parent = model
                model.children.append(child_model)
        file.models = models
        file.roots = [self._models_by_id[_node_id(node)] for node in scene.root_children() if node.name == "Model"]
        materials: dict[int, FbxMaterial] = {}
        for model in models:
            self._attach_geometry(model, materials)
        file.materials = list(materials.values())
        skins = (self._read_skin(model) for model in models if model.geometry is not None)
        file.skins = [skin for skin in skins if skin is not None]
        file.animation_stacks = [self._read_stack(node) for node in scene.objects if node.name == "AnimationStack"]
        return file

    def _read_connections(self) -> None:
        connections = self._document.node("Connections")
        for connection in connections.children if connections is not None else []:
            if connection.name != "C" or len(connection.properties) < 3:
                continue
            kind = as_text(connection.properties[0].value)
            child, parent = as_integer(connection.properties[1].value), as_integer(connection.properties[2].value)
            if kind is None or child is None or parent is None:
                continue
            self._connections.append((kind, child, parent, as_text(connection.properties[3].value) if len(connection.properties) > 3 else None))

    def _read_settings(self) -> FbxGlobalSettings:
        block = self._document.node("GlobalSettings")
        settings = read_properties(block) if block is not None else {}

        def integer(name: str, fallback: int) -> int:
            return int(settings[name].number()) if name in settings else fallback

        def number(name: str, fallback: float) -> float:
            return settings[name].number() if name in settings else fallback

        return FbxGlobalSettings(
            integer("UpAxis", 1), integer("UpAxisSign", 1), integer("FrontAxis", 2), integer("FrontAxisSign", 1),
            integer("CoordAxis", 0), integer("CoordAxisSign", 1), number("UnitScaleFactor", 1.0), number("OriginalUnitScaleFactor", 1.0),
            integer("TimeMode", 0), number("CustomFrameRate", -1.0))

    def _attach_geometry(self, model: FbxModel, materials: dict[int, FbxMaterial]) -> None:
        for child in self._scene.children(model.node):
            if child.name == "Geometry" and object_kind(child) == "Mesh":
                indices = node_ints(child.child("PolygonVertexIndex"), "PolygonVertexIndex")
                polygons = int((indices < 0).sum()) if indices is not None else 0
                model.geometry = FbxMeshGeometry(_node_id(child), object_name(child), polygons)
            elif child.name == "Material":
                identifier = _node_id(child)
                if identifier not in materials:
                    materials[identifier] = self._read_material(child, identifier)
                model.materials.append(materials[identifier])

    def _read_material(self, node: FbxNode, identifier: int) -> FbxMaterial:
        material = FbxMaterial(identifier, object_name(node), node_text(node.child("ShadingModel")) or "", read_properties(node))
        for kind, child, parent, property_name in self._connections:
            texture = self._scene.find(child)
            if kind != "OP" or parent != identifier or property_name is None or texture is None or texture.name != "Texture":
                continue
            material.textures.append(FbxTextureLink(property_name, self._read_texture(texture, child)))
        return material

    def _read_texture(self, node: FbxNode, identifier: int) -> FbxTexture:
        linked = (self._scene.find(child) for kind, child, parent, _ in self._connections if kind == "OO" and parent == identifier)
        video = next((found for found in linked if found is not None and found.name == "Video"), None)
        content_node = video.child("Content") if video is not None else None
        content = content_node.properties[0].value if content_node is not None and content_node.properties else None
        embedded = content if isinstance(content, bytes) and len(content) > 0 else None
        return FbxTexture(identifier, object_name(node), node_text(node.child("FileName")) or "", node_text(node.child("RelativeFilename")) or "",
                          object_name(video) if video is not None else None, embedded, read_properties(node))

    def _read_skin(self, model: FbxModel) -> FbxSkin | None:
        scene = self._scene
        geometry = next((child for child in scene.children(model.node) if child.name == "Geometry" and object_kind(child) == "Mesh"), None)
        skin = None if geometry is None else next((child for child in scene.children(geometry) if child.name == "Deformer" and object_kind(child) == "Skin"), None)
        if skin is None:
            return None
        clusters = []
        for cluster in (child for child in scene.children(skin) if child.name == "Deformer" and object_kind(child) == "Cluster"):
            joint_node = next((child for child in scene.children(cluster) if child.name == "Model"), None)
            if joint_node is None:
                raise AssetFormatError(f"Cluster '{object_name(cluster)}' names no joint.")
            indices = node_ints(cluster.child("Indexes"), "Indexes")
            weights = node_doubles(cluster.child("Weights"), "Weights")
            indices = indices if indices is not None else np.zeros(0, dtype=np.int64)
            weights = weights if weights is not None else np.zeros(0, dtype=np.float64)
            if len(indices) != len(weights):
                raise AssetFormatError(f"Cluster '{object_name(cluster)}' has {len(indices)} indices and {len(weights)} weights.")
            clusters.append(FbxCluster(self._models_by_id[_node_id(joint_node)], _matrix(cluster, "Transform"), _matrix(cluster, "TransformLink"), indices, weights))
        poses = [self._read_pose(node) for node in scene.objects if node.name == "Pose" and object_kind(node) == "BindPose"]
        skin_poses = [pose for pose in poses if any(entry.model is model or any(cluster.joint is entry.model for cluster in clusters) for entry in pose.entries)]
        return FbxSkin(model, clusters, skin_poses)

    def _read_pose(self, pose: FbxNode) -> FbxBindPose:
        entries = []
        for pose_node in (child for child in pose.children if child.name == "PoseNode"):
            identifier = node_integer(pose_node.child("Node"))
            if identifier is None:
                raise AssetFormatError("A PoseNode names no node.")
            if identifier in self._models_by_id:
                entries.append(FbxBindPoseEntry(self._models_by_id[identifier], _matrix(pose_node, "Matrix")))
        return FbxBindPose(object_name(pose), True, entries)

    def _read_stack(self, stack: FbxNode) -> FbxAnimationStackInfo:
        scene = self._scene
        properties = read_properties(stack)

        def seconds(name: str) -> float:
            return properties[name].number() / _TICKS_PER_SECOND if name in properties else 0.0

        layers = [child for child in scene.children(stack) if child.name == "AnimationLayer"]
        curve_nodes = sum(1 for layer in layers for child in scene.children(layer) if child.name == "AnimationCurveNode")
        return FbxAnimationStackInfo(_node_id(stack), object_name(stack), len(layers), curve_nodes, seconds("LocalStart"), seconds("LocalStop"))
