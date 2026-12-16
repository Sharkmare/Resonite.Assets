from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

from ..binary import AssetFormatError
from . import yaml
from .documents import UnityFile

IMPORTER_NAME = "ModelImporter"
DESCRIPTION_NAME = "humanDescription"
_SETTING_FIELDS = (
    ("arm_twist", "armTwist"), ("fore_arm_twist", "foreArmTwist"), ("upper_leg_twist", "upperLegTwist"),
    ("leg_twist", "legTwist"), ("arm_stretch", "armStretch"), ("leg_stretch", "legStretch"),
    ("feet_spacing", "feetSpacing"), ("global_scale", "globalScale"), ("root_motion_bone_name", "rootMotionBoneName"),
    ("has_translation_dof", "hasTranslationDoF"), ("has_extra_root", "hasExtraRoot"),
    ("skeleton_has_parents", "skeletonHasParents"),
)
_IMPORTER_FIELDS = (("animation_type", "animationType"), ("avatar_setup", "avatarSetup"), ("copy_avatar", "copyAvatar"))


@dataclass(frozen=True)
class UnityHumanVector:
    """A vector as a file wrote it, with w only for a rotation."""
    x: str
    y: str
    z: str
    w: str | None = None


@dataclass(frozen=True)
class UnityHumanLimit:
    """The rotation limits of one humanoid bone, kept as written."""
    min: UnityHumanVector
    max: UnityHumanVector
    value: UnityHumanVector
    length: str | None
    modified: str | None


@dataclass(frozen=True)
class UnityHumanBone:
    """One humanoid slot mapped onto the model's bone of that name."""
    bone_name: str
    human_name: str
    limit: UnityHumanLimit


@dataclass(frozen=True)
class UnityHumanSkeletonBone:
    """One transform of the model's skeleton in its T-pose, with the parent when the file names it."""
    name: str
    parent_name: str | None
    position: UnityHumanVector
    rotation: UnityHumanVector
    scale: UnityHumanVector
    transform_modified: str | None


@dataclass(frozen=True)
class UnityHumanDescription:
    """The humanDescription of a ModelImporter .meta as written, None where a setting is absent."""
    guid: str
    serialized_version: str | None
    importer: tuple
    settings: tuple
    root_motion_bone_rotation: UnityHumanVector | None
    human: tuple
    skeleton: tuple

    @staticmethod
    def read_file(path) -> "UnityHumanDescription":
        name = Path(path).name
        return UnityHumanDescription.read(UnityFile.read_meta(Path(path).read_bytes(), name), name)

    @staticmethod
    def read(meta: yaml.YamlNode, source: str = "meta") -> "UnityHumanDescription":
        """The description of a .meta tree as `UnityFile.read_meta` returns it."""
        importer = meta.get(IMPORTER_NAME)
        if not isinstance(importer, yaml.YamlMapping):
            raise AssetFormatError(f"{source}: holds no {IMPORTER_NAME} section.")
        description = importer.get(DESCRIPTION_NAME)
        if not isinstance(description, yaml.YamlMapping):
            raise AssetFormatError(f"{source}: {IMPORTER_NAME} holds no {DESCRIPTION_NAME}.")
        guid = meta.get("guid")
        if not isinstance(guid, yaml.YamlScalar) or not guid.value:
            raise AssetFormatError(f"{source}: holds no guid.")
        where = f"{source}: {DESCRIPTION_NAME}"
        rotation = description.get("rootMotionBoneRotation")
        return UnityHumanDescription(
            guid=guid.value,
            serialized_version=_scalar(description, "serializedVersion", where),
            importer=tuple((name, _scalar(importer, key, f"{source}: {IMPORTER_NAME}")) for name, key in _IMPORTER_FIELDS),
            settings=tuple((name, _scalar(description, key, where)) for name, key in _SETTING_FIELDS),
            root_motion_bone_rotation=_vector(rotation, "rootMotionBoneRotation", True, where) if rotation is not None else None,
            human=tuple(_human_bone(entry, f"{where}.human[{index}]")
                        for index, entry in enumerate(_entries(description, "human", where))),
            skeleton=tuple(_skeleton_bone(entry, f"{where}.skeleton[{index}]")
                           for index, entry in enumerate(_entries(description, "skeleton", where))),
        )


def _scalar(scope, key: str, where: str) -> str | None:
    node = scope.get(key)
    if node is None:
        return None
    if not isinstance(node, yaml.YamlScalar):
        raise AssetFormatError(f"{where}.{key} is not a scalar.")
    return node.value


def _required_scalar(scope, key: str, where: str) -> str:
    value = _scalar(scope, key, where)
    if value is None:
        raise AssetFormatError(f"{where} has no {key}.")
    return value


def _entries(description, key: str, where: str) -> tuple:
    node = description.get(key)
    if node is None:
        return ()
    if isinstance(node, yaml.YamlSequence) and all(isinstance(item, yaml.YamlMapping) for item in node.items):
        return tuple(node.items)
    raise AssetFormatError(f"{where}.{key} is not a list of mappings.")


def _vector(node, key: str, with_w: bool, where: str) -> UnityHumanVector:
    if not isinstance(node, yaml.YamlMapping):
        raise AssetFormatError(f"{where}.{key} is not a mapping.")

    def component(name: str) -> str:
        value = _scalar(node, name, f"{where}.{key}")
        if value is None:
            raise AssetFormatError(f"{where}.{key} has no {name}.")
        return value

    return UnityHumanVector(component("x"), component("y"), component("z"), component("w") if with_w else None)


def _human_bone(entry, where: str) -> UnityHumanBone:
    limit = entry.get("limit")
    if limit is None:
        raise AssetFormatError(f"{where} has no limit.")
    limit_where = f"{where}.limit"
    return UnityHumanBone(
        _required_scalar(entry, "boneName", where), _required_scalar(entry, "humanName", where),
        UnityHumanLimit(_vector(limit.get("min"), "min", False, limit_where), _vector(limit.get("max"), "max", False, limit_where),
                        _vector(limit.get("value"), "value", False, limit_where), _scalar(limit, "length", limit_where),
                        _scalar(limit, "modified", limit_where)))


def _skeleton_bone(entry, where: str) -> UnityHumanSkeletonBone:
    return UnityHumanSkeletonBone(
        _required_scalar(entry, "name", where), _scalar(entry, "parentName", where),
        _vector(entry.get("position"), "position", False, where), _vector(entry.get("rotation"), "rotation", True, where),
        _vector(entry.get("scale"), "scale", False, where), _scalar(entry, "transformModified", where))
