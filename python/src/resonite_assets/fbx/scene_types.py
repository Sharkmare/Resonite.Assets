from __future__ import annotations

import enum
from dataclasses import dataclass, field

import numpy as np

from ..binary import AssetFormatError
from .document import FbxNode
from .scene import as_text

Vector3 = tuple[float, float, float]
Quaternion = tuple[float, float, float, float]


@dataclass(frozen=True)
class FbxPropertyValue:
    """One Properties70 entry with its type, label and values after the flags."""

    type: str
    label: str
    values: list

    def number(self, index: int = 0) -> float:
        value = self.values[index]
        if isinstance(value, (bool, int, float, np.integer, np.floating)):
            return float(value)
        raise AssetFormatError(f"Property value {index} is not a number.")

    def text(self, index: int = 0) -> str:
        value = self.values[index]
        if isinstance(value, str):
            return value
        raise AssetFormatError(f"Property value {index} is not text.")


@dataclass(frozen=True)
class FbxGlobalSettings:
    """The file's GlobalSettings: axes, unit scale and time mode, as written."""

    up_axis: int
    up_axis_sign: int
    front_axis: int
    front_axis_sign: int
    coord_axis: int
    coord_axis_sign: int
    unit_scale_factor: float
    original_unit_scale_factor: float
    time_mode: int
    custom_frame_rate: float


# FbxEuler::EOrder: the first axis named turns first.
class FbxRotationOrder(enum.IntEnum):
    XYZ = 0
    XZY = 1
    YZX = 2
    YXZ = 3
    ZXY = 4
    ZYX = 5
    SPHERIC_XYZ = 6


# FbxTransform::EInheritType: only RSrs, the parent as one matrix, is read.
class FbxInheritType(enum.IntEnum):
    RrSs = 0
    RSrs = 1
    Rrs = 2


@dataclass(frozen=True)
class FbxTransformProperties:
    """The properties of a Model's local transform, with the SDK's defaults for what the file omits."""

    translation: Vector3
    rotation_offset: Vector3
    rotation_pivot: Vector3
    pre_rotation: Vector3
    rotation: Vector3
    post_rotation: Vector3
    scaling_offset: Vector3
    scaling_pivot: Vector3
    scaling: Vector3
    geometric_translation: Vector3
    geometric_rotation: Vector3
    geometric_scaling: Vector3
    rotation_order: FbxRotationOrder
    rotation_active: bool
    inherit_type: FbxInheritType


@dataclass(frozen=True)
class FbxEngineTransform:
    """A node's transform after the import's X mirror, in float32 values."""

    position: Vector3
    rotation: Quaternion
    scale: Vector3


IDENTITY_ENGINE_TRANSFORM = FbxEngineTransform((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0))


@dataclass(frozen=True)
class FbxMeshGeometry:
    id: int
    name: str
    polygon_count: int


@dataclass(eq=False)
class FbxTexture:
    id: int
    name: str
    file_name: str
    relative_file_name: str
    # The Video object the texture reads its image from, which may hold the file's bytes.
    video_name: str | None
    embedded_content: bytes | None
    properties: dict[str, FbxPropertyValue]


@dataclass(frozen=True, eq=False)
class FbxTextureLink:
    """A texture linked to a material property, such as DiffuseColor or NormalMap."""

    slot: str
    texture: FbxTexture


@dataclass(eq=False)
class FbxMaterial:
    id: int
    name: str
    shading_model: str
    properties: dict[str, FbxPropertyValue]
    textures: list[FbxTextureLink] = field(default_factory=list)


@dataclass(eq=False)
class FbxModel:
    """An FBX Model with its local transform in the file's space and the engine's."""

    node: FbxNode
    id: int
    name: str
    # The Model's subclass: Mesh, LimbNode, Null, Camera, Light.
    kind: str
    transform: FbxTransformProperties
    properties: dict[str, FbxPropertyValue]
    parent: FbxModel | None = None
    children: list[FbxModel] = field(default_factory=list)
    # The SDK's composition of every transform property, row-major, in the file's space.
    local_matrix: list[float] = field(default_factory=list)
    # The geometric translation, rotation and scale, which move the node's geometry and not its children.
    geometric_matrix: list[float] = field(default_factory=list)
    engine_transform: FbxEngineTransform = IDENTITY_ENGINE_TRANSFORM
    # True when the local matrix is no rotation and scale, so the engine transform is only the nearest.
    has_shear: bool = False
    geometry: FbxMeshGeometry | None = None
    materials: list[FbxMaterial] = field(default_factory=list)


@dataclass(frozen=True, eq=False)
class FbxCluster:
    """One skin cluster: its joint, its two bind matrices and the vertices it weights."""

    joint: FbxModel
    transform: list[float]
    transform_link: list[float]
    control_points: np.ndarray
    weights: np.ndarray


@dataclass(frozen=True, eq=False)
class FbxBindPoseEntry:
    model: FbxModel
    matrix: list[float]


@dataclass(frozen=True, eq=False)
class FbxBindPose:
    name: str
    is_bind_pose: bool
    entries: list[FbxBindPoseEntry]


@dataclass(frozen=True, eq=False)
class FbxSkin:
    """The skin deformer of a mesh with its clusters, and the bind pose entries that name its joints."""

    mesh: FbxModel
    clusters: list[FbxCluster]
    bind_poses: list[FbxBindPose]


@dataclass(frozen=True)
class FbxAnimationStackInfo:
    id: int
    name: str
    layer_count: int
    curve_node_count: int
    local_start_seconds: float
    local_stop_seconds: float


def read_properties(owner: FbxNode) -> dict[str, FbxPropertyValue]:
    properties: dict[str, FbxPropertyValue] = {}
    block = owner.child("Properties70")
    for entry in block.children if block is not None else []:
        if entry.name != "P" or len(entry.properties) < 4:
            continue
        name = as_text(entry.properties[0].value)
        if name is None:
            continue
        properties[name] = FbxPropertyValue(as_text(entry.properties[1].value) or "", as_text(entry.properties[2].value) or "",
                                            [property.value for property in entry.properties[4:]])
    return properties
