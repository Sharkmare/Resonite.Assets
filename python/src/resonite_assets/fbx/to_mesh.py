# One FBX mesh as the MeshX Resonite's model import builds of it: Assimp's FBX reader (FBXMeshGeometry.cpp and
# FBXConverter.cpp, behaviour measured with the engine's own Assimp), the engine's mirror of X, Assimp's
# FlipWindingOrder and ModelImporter.ImportMesh's fan of every polygon. One submesh per material the mesh uses, in
# ascending material index, as Assimp splits it.
from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path

import numpy as np

from ..binary import AssetFormatError
from ..conversion import ConversionLoss, LossLedger
from ..engine_import import engine_bindings, mirrored_column_major
from ..gltf.to_mesh import BoneInfluenceTrim
from ..meshes import BlendShape, BlendShapeFrame, Bone, ColorProfile, Mesh, Submesh, SubmeshTopology, UvChannel
from .document import FbxDocument, FbxNode

BONE_INFLUENCES_OVER_4 = "bone-influences-over-4"
COLOUR_SETS_BEYOND_FIRST = "colour-sets-beyond-first"
LINE_POLYGONS = "line-polygons"
LOSS_NAMES = (BONE_INFLUENCES_OVER_4, COLOUR_SETS_BEYOND_FIRST, LINE_POLYGONS)

_MAXIMUM_UV_SETS = 8
_INT32_MIN = -0x80000000
_INT32_MAX = 0x7FFFFFFF
_ONE = np.float32(1)
_HUNDRED = 100.0


@dataclass
class FbxMeshOptions:
    # The name of the mesh's model node, as the import names its slot. Needed when the file has more than one mesh.
    mesh_name: str | None = None
    allowed_losses: tuple[str, ...] | list[str] = ()
    influence_trim: BoneInfluenceTrim = BoneInfluenceTrim.RENORMALIZE
    # Blender's FBX exporter writes vertex colours as sRGB unless told otherwise, so sRGB keeps what the author painted.
    vertex_colour_profile: ColorProfile = ColorProfile.sRGB


@dataclass
class FbxMeshConversion:
    mesh: Mesh
    losses: list[ConversionLoss]
    warnings: list[str] = field(default_factory=list)


def convert_file(path: str | Path, options: FbxMeshOptions | None = None) -> FbxMeshConversion:
    return convert(FbxDocument.read_file(path), options)


def convert(document: FbxDocument, options: FbxMeshOptions | None = None) -> FbxMeshConversion:
    options = options or FbxMeshOptions()
    if options.vertex_colour_profile not in (ColorProfile.Linear, ColorProfile.sRGB):
        raise ValueError(f"Vertex colours are stored as Linear or sRGB, not {options.vertex_colour_profile.name}.")
    ledger = LossLedger(LOSS_NAMES, options.allowed_losses)
    scene = _Scene(document)
    model = _select_model(scene, options)
    geometries = [child for child in scene.children(model) if child.name == "Geometry" and _kind(child) == "Mesh"]
    if len(geometries) != 1:
        raise AssetFormatError(f"Model '{object_name(model)}' has {len(geometries)} mesh geometries.")
    warnings: list[str] = []
    mesh = _MeshBuilder(scene, geometries[0], ledger, options.influence_trim, warnings).build()
    if mesh.colors is not None:
        mesh.color_profile = options.vertex_colour_profile
    mesh.validate()
    return FbxMeshConversion(mesh, ledger.require_allowed(), warnings)


def _select_model(scene: "_Scene", options: FbxMeshOptions) -> FbxNode:
    models = [node for node in scene.objects if node.name == "Model" and _kind(node) == "Mesh"]
    if options.mesh_name is not None:
        matches = [model for model in models if object_name(model) == options.mesh_name]
        if len(matches) != 1:
            raise ValueError(f"{len(matches)} meshes are named '{options.mesh_name}'.")
        return matches[0]
    if len(models) == 1:
        return models[0]
    if not models:
        raise AssetFormatError("The file has no meshes.")
    names = ", ".join(f"'{object_name(model)}'" for model in models)
    raise ValueError(f"The file has {len(models)} meshes ({names}); choose one by name.")


# Binary files write "Name\0\x01Class", ASCII files "Class::Name"; the import names a node by the Name part.
def object_name(node: FbxNode) -> str:
    full = node.properties[1].value if len(node.properties) > 1 and isinstance(node.properties[1].value, str) else ""
    if "\x00\x01" in full:
        return full[:full.index("\x00\x01")]
    if "::" in full:
        return full[full.index("::") + 2:]
    return full


def _kind(node: FbxNode) -> str:
    return node.properties[2].value if len(node.properties) > 2 and isinstance(node.properties[2].value, str) else ""


def _as_int(value) -> int | None:
    return int(value) if isinstance(value, (int, np.integer)) and not isinstance(value, bool) else None


def _text(node: FbxNode | None) -> str | None:
    return node.properties[0].value if node is not None and node.properties and isinstance(node.properties[0].value, str) else None


def _integer(node: FbxNode | None) -> int | None:
    return _as_int(node.properties[0].value) if node is not None and node.properties else None


def _doubles(node: FbxNode | None, what: str) -> np.ndarray | None:
    if node is None or not node.properties:
        return None
    values = node.properties[0].value
    if not isinstance(values, np.ndarray) or values.dtype == np.bool_:
        raise AssetFormatError(f"{what} is not a number array.")
    return values.astype(np.float64)


def _ints(node: FbxNode | None, what: str) -> np.ndarray | None:
    if node is None or not node.properties:
        return None
    values = node.properties[0].value
    if not isinstance(values, np.ndarray) or values.dtype.kind != "i":
        raise AssetFormatError(f"{what} is not an integer array.")
    if values.size and (values.min() < _INT32_MIN or values.max() > _INT32_MAX):
        raise AssetFormatError(f"{what} is not an integer array.")
    return values.astype(np.int64)


# The objects of an FBX document and the connections between them. An object is a child of Objects whose first
# property is its id; a connection "C" names a child id, then a parent id, and children keep the order the file lists.
class _Scene:
    def __init__(self, document: FbxDocument):
        objects_node = document.node("Objects")
        self.objects = objects_node.children if objects_node is not None else []
        self._by_id: dict[int, FbxNode] = {}
        self._id_of: dict[int, int] = {}
        for node in self.objects:
            identifier = _as_int(node.properties[0].value) if node.properties else None
            if identifier is None:
                continue
            self._by_id.setdefault(identifier, node)
            self._id_of.setdefault(id(node), identifier)
        self._children_of: dict[int, list[int]] = {}
        connections = document.node("Connections")
        for connection in connections.children if connections is not None else []:
            if connection.name != "C" or len(connection.properties) < 3:
                continue
            child, parent = _as_int(connection.properties[1].value), _as_int(connection.properties[2].value)
            if child is None or parent is None:
                continue
            self._children_of.setdefault(parent, []).append(child)

    def children(self, node: FbxNode) -> list[FbxNode]:
        identifier = self._id_of.get(id(node))
        if identifier is None:
            return []
        return [self._by_id[child] for child in self._children_of.get(identifier, []) if child in self._by_id]


_INDEX_NAMES = {"Colors": "ColorIndex", "Normals": "NormalsIndex", "Tangents": "TangentsIndex", "Binormals": "BinormalsIndex"}


# One layer element: its values and how a polygon corner finds its value among them.
class _Layer:
    def __init__(self, element: FbxNode, values_name: str, components: int, builder: "_MeshBuilder"):
        self.mapping = _text(element.child("MappingInformationType")) or ""
        reference = _text(element.child("ReferenceInformationType")) or ""
        values = _doubles(element.child(values_name), values_name)
        self.values = values if values is not None else np.zeros(0)
        if self.values.size % components:
            raise AssetFormatError(f"{element.name} has {self.values.size} values, not a multiple of {components}.")
        if reference == "Direct":
            self.indices = None
        elif reference in ("IndexToDirect", "Index"):
            index_name = _INDEX_NAMES.get(values_name, values_name + "Index")
            indices = _ints(element.child(index_name), index_name)
            self.indices = indices if indices is not None else np.zeros(0, np.int64)
        else:
            raise AssetFormatError(f"{element.name} has reference type '{reference}'.")
        expected = {"ByPolygonVertex": builder.corner_count, "ByVertice": builder.control_point_count,
                    "ByVertex": builder.control_point_count, "ByPolygon": builder.polygon_count, "AllSame": 1}.get(self.mapping)
        if expected is None:
            raise AssetFormatError(f"{element.name} has mapping type '{self.mapping}'.")
        count = len(self.indices) if self.indices is not None else self.values.size // components
        if count < expected:
            raise AssetFormatError(f"{element.name} maps {count} values {self.mapping}; the geometry needs {expected}.")
        value_count = self.values.size // components
        if self.indices is not None and self.indices.size and (self.indices.min() < 0 or self.indices.max() >= value_count):
            raise AssetFormatError(f"{element.name} indexes a value outside its {value_count}.")

    def index(self, control_point: int, corner: int, polygon: int) -> int:
        slot = {"ByPolygonVertex": corner, "ByVertice": control_point, "ByVertex": control_point, "ByPolygon": polygon}.get(self.mapping, 0)
        return slot if self.indices is None else int(self.indices[slot])


def _mirrored(values: np.ndarray, index: int) -> tuple[np.float32, np.float32, np.float32]:
    return -np.float32(values[index * 3]), np.float32(values[index * 3 + 1]), np.float32(values[index * 3 + 2])


# ImportMesh takes the handedness from the mirrored normal, tangent and bitangent the file holds.
def _engine_tangent(normal, tangent, bitangent) -> tuple:
    cross_x = normal[1] * tangent[2] - normal[2] * tangent[1]
    cross_y = normal[2] * tangent[0] - normal[0] * tangent[2]
    cross_z = normal[0] * tangent[1] - normal[1] * tangent[0]
    dot = cross_x * bitangent[0] + cross_y * bitangent[1] + cross_z * bitangent[2]
    return tangent[0], tangent[1], tangent[2], (_ONE if dot <= 0 else -_ONE)


class _MeshBuilder:
    def __init__(self, scene: _Scene, geometry: FbxNode, ledger: LossLedger, influence_trim: BoneInfluenceTrim, warnings: list[str]):
        self._scene = scene
        self._geometry = geometry
        self._ledger = ledger
        self._influence_trim = influence_trim
        self._warnings = warnings
        self._control_points = np.zeros(0)
        self._polygons: list[list[int]] = []
        self._polygon_corners: list[list[int]] = []
        self._normals: _Layer | None = None
        self._tangents: _Layer | None = None
        self._binormals: _Layer | None = None
        self._colours: _Layer | None = None
        self._uvs: list[_Layer] = []
        self._materials: np.ndarray | None = None

    @property
    def polygon_count(self) -> int:
        return len(self._polygons)

    @property
    def corner_count(self) -> int:
        return sum(len(corners) for corners in self._polygon_corners)

    @property
    def control_point_count(self) -> int:
        return self._control_points.size // 3

    def build(self) -> Mesh:
        # Assimp's MeshGeometry requires both arrays.
        control_points = _doubles(self._geometry.child("Vertices"), "Vertices")
        if control_points is None:
            raise AssetFormatError("The geometry has no Vertices array.")
        if control_points.size % 3:
            raise AssetFormatError(f"The geometry has {control_points.size} vertex components, not a multiple of 3.")
        self._control_points = control_points
        self._read_polygons()
        self._read_layers()

        positions, normals, tangents, colours = [], [], [], []
        uv_values: list[list[float]] = [[] for _ in self._uvs]
        vertex_control_points: list[int] = []
        submeshes: list[Submesh] = []
        has_tangents = self._normals is not None and self._tangents is not None and self._binormals is not None
        for material in sorted({self._material_of(polygon) for polygon in range(len(self._polygons))}):
            vertex_of: dict[tuple, int] = {}
            points: list[int] | None = None
            triangles: list[int] | None = None
            points_at = triangles_at = -1

            def vertex_for(polygon: int, place: int) -> int:
                control_point = self._polygons[polygon][place]
                corner = self._polygon_corners[polygon][place]
                key = (control_point,
                       self._normals.index(control_point, corner, polygon) if self._normals is not None else -1,
                       self._tangents.index(control_point, corner, polygon) if has_tangents else -1,
                       self._binormals.index(control_point, corner, polygon) if has_tangents else -1,
                       self._colours.index(control_point, corner, polygon) if self._colours is not None else -1,
                       tuple(uv.index(control_point, corner, polygon) for uv in self._uvs))
                vertex = vertex_of.get(key)
                if vertex is not None:
                    return vertex
                vertex = len(positions)
                vertex_of[key] = vertex
                vertex_control_points.append(control_point)
                positions.append(_mirrored(self._control_points, control_point))
                if self._normals is not None:
                    normals.append(_mirrored(self._normals.values, key[1]))
                if has_tangents:
                    tangents.append(_engine_tangent(_mirrored(self._normals.values, key[1]), _mirrored(self._tangents.values, key[2]),
                                                    _mirrored(self._binormals.values, key[3])))
                if self._colours is not None:
                    colours.append(self._colours.values[key[4] * 4:key[4] * 4 + 4].astype(np.float32))
                for channel, uv in enumerate(self._uvs):
                    at = key[5][channel] * 2
                    uv_values[channel].extend(uv.values[at:at + 2].astype(np.float32))
                return vertex

            for polygon in range(len(self._polygons)):
                if self._material_of(polygon) != material:
                    continue
                corners = [vertex_for(polygon, place) for place in range(len(self._polygons[polygon]))]
                if len(corners) == 2:
                    self._ledger.add(LINE_POLYGONS)
                    continue
                if len(corners) == 1:
                    if points is None:
                        points, points_at = [], len(submeshes)
                        submeshes.append(Submesh(SubmeshTopology.Points, np.zeros(0, np.int32)))
                    points.append(corners[0])
                    continue
                if triangles is None:
                    triangles, triangles_at = [], len(submeshes)
                    submeshes.append(Submesh(SubmeshTopology.Triangles, np.zeros(0, np.int32)))
                # FlipWindingOrder reverses the polygon; ImportMesh then fans it from its first corner.
                corners.reverse()
                for fan in range(1, len(corners) - 1):
                    triangles.extend((corners[0], corners[fan], corners[fan + 1]))
            if points is not None:
                submeshes[points_at] = Submesh(SubmeshTopology.Points, np.array(points, np.int32))
            if triangles is not None:
                submeshes[triangles_at] = Submesh(SubmeshTopology.Triangles, np.array(triangles, np.int32))

        mesh = Mesh(positions=np.array(positions, np.float32).reshape(-1, 3))
        if self._normals is not None:
            mesh.normals = np.array(normals, np.float32).reshape(-1, 3)
        if tangents:
            mesh.tangents = np.array(tangents, np.float32).reshape(-1, 4)
        if self._colours is not None:
            mesh.colors = np.array(colours, np.float32).reshape(-1, 4)
        for values in uv_values:
            mesh.uv_channels.append(UvChannel(2, np.array(values, np.float32)))
        mesh.submeshes.extend(submeshes)
        self._add_skin(mesh, vertex_control_points)
        self._add_blend_shapes(mesh, vertex_control_points)
        return mesh

    def _material_of(self, polygon: int) -> int:
        if self._materials is None:
            return 0
        return int(self._materials[0 if len(self._materials) == 1 else polygon])

    def _read_polygons(self) -> None:
        indices = _ints(self._geometry.child("PolygonVertexIndex"), "PolygonVertexIndex")
        if indices is None:
            raise AssetFormatError("The geometry has no PolygonVertexIndex array.")
        current: list[int] = []
        current_corners: list[int] = []
        for corner, index in enumerate(indices.tolist()):
            last = index < 0
            control_point = ~index if last else index
            if control_point >= self.control_point_count:
                raise AssetFormatError(f"Polygon corner {corner} names vertex {control_point}; the geometry has {self.control_point_count}.")
            current.append(control_point)
            current_corners.append(corner)
            if last:
                self._polygons.append(current)
                self._polygon_corners.append(current_corners)
                current, current_corners = [], []
        if current:
            raise AssetFormatError("The last polygon has no end marker (a negative index).")

    # Assimp reads the elements each Layer names, in file order: the first normal, tangent, binormal and material
    # element, every UV element (at most 8) and every colour element (at most 8, of which the engine keeps the first).
    def _read_layers(self) -> None:
        colour_sets = 0
        for layer in (child for child in self._geometry.children if child.name == "Layer"):
            for reference in (child for child in layer.children if child.name == "LayerElement"):
                element_type = _text(reference.child("Type")) or ""
                typed_index = _integer(reference.child("TypedIndex")) or 0
                element = next((child for child in self._geometry.children if child.name == element_type and child.properties
                                and _as_int(child.properties[0].value) == typed_index), None)
                if element is None:
                    self._warnings.append(f"A layer names {element_type} {typed_index}, which the geometry does not have.")
                    continue
                if element_type == "LayerElementNormal" and self._normals is None:
                    self._normals = _Layer(element, "Normals", 3, self)
                elif element_type == "LayerElementTangent" and self._tangents is None:
                    self._tangents = _Layer(element, "Tangents", 3, self)
                elif element_type == "LayerElementBinormal" and self._binormals is None:
                    self._binormals = _Layer(element, "Binormals", 3, self)
                elif element_type == "LayerElementUV" and len(self._uvs) < _MAXIMUM_UV_SETS:
                    self._uvs.append(_Layer(element, "UV", 2, self))
                elif element_type == "LayerElementColor":
                    if colour_sets == 0:
                        self._colours = _Layer(element, "Colors", 4, self)
                    else:
                        self._ledger.add(COLOUR_SETS_BEYOND_FIRST)
                    colour_sets += 1
                elif element_type == "LayerElementMaterial" and self._materials is None:
                    self._read_materials(element)

    def _read_materials(self, element: FbxNode) -> None:
        mapping = _text(element.child("MappingInformationType")) or ""
        values = _ints(element.child("Materials"), "Materials")
        values = values if values is not None else np.zeros(0, np.int64)
        if mapping == "AllSame" and len(values) > 0:
            self._materials = values[:1]
        elif mapping == "ByPolygon" and len(values) == len(self._polygons):
            self._materials = values
        else:
            raise AssetFormatError(f"The material layer maps {len(values)} values {mapping}; the geometry has {len(self._polygons)} polygons.")

    def _children(self, node: FbxNode, name: str, kind: str) -> list[FbxNode]:
        return [child for child in self._scene.children(node) if child.name == name and _kind(child) == kind]

    def _add_skin(self, mesh: Mesh, vertex_control_points: list[int]) -> None:
        skins = self._children(self._geometry, "Deformer", "Skin")
        if not skins:
            return
        influences: list[list[tuple[int, float]]] = [[] for _ in range(self.control_point_count)]
        for cluster in self._children(skins[0], "Deformer", "Cluster"):
            name = object_name(cluster)
            indices = _ints(cluster.child("Indexes"), "Indexes")
            weights = _doubles(cluster.child("Weights"), "Weights")
            indices = indices if indices is not None else np.zeros(0, np.int64)
            weights = weights if weights is not None else np.zeros(0)
            # Assimp makes no bone of a cluster that weights nothing.
            if len(indices) == 0:
                continue
            if len(weights) != len(indices):
                raise AssetFormatError(f"Cluster '{name}' has {len(indices)} indices and {len(weights)} weights.")
            bones = [child for child in self._scene.children(cluster) if child.name == "Model"]
            if not bones:
                raise AssetFormatError(f"Cluster '{name}' names no bone.")
            transform = _doubles(cluster.child("Transform"), "Transform")
            if transform is None or transform.size != 16:
                raise AssetFormatError(f"Cluster '{name}' has no 4x4 Transform.")
            # Measured on the engine's Assimp: the bone offset is the cluster's Transform alone; TransformLink and the
            # mesh node's own transform do not enter it.
            bone_index = len(mesh.bones)
            mesh.bones.append(Bone(object_name(bones[0]), mirrored_column_major(transform.astype(np.float32), 0)))
            for index, weight in zip(indices.tolist(), weights.tolist()):
                if index < 0 or index >= self.control_point_count:
                    raise AssetFormatError(f"Cluster '{name}' weights vertex {index}; the geometry has {self.control_point_count}.")
                influences[index].append((bone_index, float(np.float32(weight))))
        if not mesh.bones:
            return
        per_vertex = [influences[control_point] for control_point in vertex_control_points]
        mesh.bone_indices, mesh.bone_weights, trimmed = engine_bindings(per_vertex, self._influence_trim == BoneInfluenceTrim.RENORMALIZE)
        self._ledger.add(BONE_INFLUENCES_OVER_4, trimmed)

    # A channel is one blendshape, named as the author named it; each shape in it is a frame at its full weight.
    # Assimp instead makes a shape of every frame and names it "channel.shape".
    def _add_blend_shapes(self, mesh: Mesh, vertex_control_points: list[int]) -> None:
        taken: set[str] = set()
        for deformer in self._children(self._geometry, "Deformer", "BlendShape"):
            for channel in self._children(deformer, "Deformer", "BlendShapeChannel"):
                shapes = self._children(channel, "Geometry", "Shape")
                if not shapes:
                    continue
                full_weights = _doubles(channel.child("FullWeights"), "FullWeights")
                full_weights = full_weights if full_weights is not None else np.zeros(0)
                if len(shapes) > 1 and len(full_weights) < len(shapes):
                    raise AssetFormatError(f"Blendshape channel '{object_name(channel)}' has {len(shapes)} shapes and {len(full_weights)} full weights.")
                name = object_name(channel)
                while name in taken:
                    name += "_"
                taken.add(name)
                frames = [self._frame(shape, 1.0 if len(shapes) == 1 else float(np.float32(full_weights[index] / _HUNDRED)), vertex_control_points, mesh)
                          for index, shape in enumerate(shapes)]
                has_normals = all(frame.normal_deltas is not None for frame in frames)
                if not has_normals:
                    for frame in frames:
                        frame.normal_deltas = None
                mesh.blend_shapes.append(BlendShape(name, has_normals=has_normals, frames=frames))

    def _frame(self, shape: FbxNode, weight: float, vertex_control_points: list[int], mesh: Mesh) -> BlendShapeFrame:
        name = object_name(shape)
        indices = _ints(shape.child("Indexes"), "Indexes")
        indices = indices if indices is not None else np.zeros(0, np.int64)
        offsets = _doubles(shape.child("Vertices"), "Vertices")
        offsets = offsets if offsets is not None else np.zeros(0)
        normal_offsets = _doubles(shape.child("Normals"), "Normals")
        if offsets.size != len(indices) * 3 or (normal_offsets is not None and normal_offsets.size != len(indices) * 3):
            normal_count = normal_offsets.size if normal_offsets is not None else 0
            raise AssetFormatError(f"Shape '{name}' has {len(indices)} indices, {offsets.size} vertex and {normal_count} normal components.")
        position_by_control_point: dict[int, tuple] = {}
        normal_by_control_point: dict[int, tuple] = {}
        for index, control_point in enumerate(indices.tolist()):
            if control_point < 0 or control_point >= self.control_point_count:
                raise AssetFormatError(f"Shape '{name}' moves vertex {control_point}; the geometry has {self.control_point_count}.")
            position_by_control_point[control_point] = _mirrored(offsets, index)
            if normal_offsets is not None:
                normal_by_control_point[control_point] = _mirrored(normal_offsets, index)
        zero = (np.float32(0), np.float32(0), np.float32(0))
        positions = np.array([position_by_control_point.get(control_point, zero) for control_point in vertex_control_points], np.float32).reshape(-1, 3)
        normals = None
        if normal_offsets is not None and mesh.normals is not None:
            normals = np.array([normal_by_control_point.get(control_point, zero) for control_point in vertex_control_points], np.float32).reshape(-1, 3)
        return BlendShapeFrame(weight, positions, normals)
