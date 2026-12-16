//! The humanDescription of a ModelImporter .meta as written, None where a setting is absent.

use std::path::Path;

use super::documents::UnityFile;
use super::yaml::YamlNode;
use crate::error::{invalid_data, Result};

pub const IMPORTER_NAME: &str = "ModelImporter";
pub const DESCRIPTION_NAME: &str = "humanDescription";

const SETTING_FIELDS: &[(&str, &str)] = &[
    ("arm_twist", "armTwist"),
    ("fore_arm_twist", "foreArmTwist"),
    ("upper_leg_twist", "upperLegTwist"),
    ("leg_twist", "legTwist"),
    ("arm_stretch", "armStretch"),
    ("leg_stretch", "legStretch"),
    ("feet_spacing", "feetSpacing"),
    ("global_scale", "globalScale"),
    ("root_motion_bone_name", "rootMotionBoneName"),
    ("has_translation_dof", "hasTranslationDoF"),
    ("has_extra_root", "hasExtraRoot"),
    ("skeleton_has_parents", "skeletonHasParents"),
];
const IMPORTER_FIELDS: &[(&str, &str)] = &[
    ("animation_type", "animationType"),
    ("avatar_setup", "avatarSetup"),
    ("copy_avatar", "copyAvatar"),
];

/// A vector as a file wrote it, with w only for a rotation.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityHumanVector {
    pub x: String,
    pub y: String,
    pub z: String,
    pub w: Option<String>,
}

/// The rotation limits of one humanoid bone, kept as written.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityHumanLimit {
    pub min: UnityHumanVector,
    pub max: UnityHumanVector,
    pub value: UnityHumanVector,
    pub length: Option<String>,
    pub modified: Option<String>,
}

/// One humanoid slot mapped onto the model's bone of that name.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityHumanBone {
    pub bone_name: String,
    pub human_name: String,
    pub limit: UnityHumanLimit,
}

/// One transform of the model's skeleton in its T-pose, with the parent when the file names it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityHumanSkeletonBone {
    pub name: String,
    pub parent_name: Option<String>,
    pub position: UnityHumanVector,
    pub rotation: UnityHumanVector,
    pub scale: UnityHumanVector,
    pub transform_modified: Option<String>,
}

/// Named settings in the schema's order, a name's value None where the file lacks the setting.
pub type UnityHumanFields = Vec<(String, Option<String>)>;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnityHumanDescription {
    pub guid: String,
    pub serialized_version: Option<String>,
    pub importer: UnityHumanFields,
    pub settings: UnityHumanFields,
    pub root_motion_bone_rotation: Option<UnityHumanVector>,
    pub human: Vec<UnityHumanBone>,
    pub skeleton: Vec<UnityHumanSkeletonBone>,
}

impl UnityHumanDescription {
    pub fn read_file(path: impl AsRef<Path>) -> Result<UnityHumanDescription> {
        let path = path.as_ref();
        let source = path
            .file_name()
            .map_or_else(String::new, |name| name.to_string_lossy().into_owned());
        let meta = UnityFile::read_meta(&std::fs::read(path)?, &source)?;
        UnityHumanDescription::read(&meta, &source)
    }

    /// The description of a .meta tree as `UnityFile::read_meta` returns it.
    pub fn read(meta: &YamlNode, source: &str) -> Result<UnityHumanDescription> {
        let Some(importer @ YamlNode::Mapping(_)) = meta.get(IMPORTER_NAME) else {
            return Err(invalid_data(format!(
                "{source}: holds no {IMPORTER_NAME} section."
            )));
        };
        let Some(description @ YamlNode::Mapping(_)) = importer.get(DESCRIPTION_NAME) else {
            return Err(invalid_data(format!(
                "{source}: {IMPORTER_NAME} holds no {DESCRIPTION_NAME}."
            )));
        };
        let guid = meta
            .get("guid")
            .and_then(YamlNode::text)
            .filter(|guid| !guid.is_empty())
            .ok_or_else(|| invalid_data(format!("{source}: holds no guid.")))?;
        let place = format!("{source}: {DESCRIPTION_NAME}");
        let importer_place = format!("{source}: {IMPORTER_NAME}");
        Ok(UnityHumanDescription {
            guid: guid.to_owned(),
            serialized_version: scalar(description, "serializedVersion", &place)?,
            importer: fields(importer, IMPORTER_FIELDS, &importer_place)?,
            settings: fields(description, SETTING_FIELDS, &place)?,
            root_motion_bone_rotation: description
                .get("rootMotionBoneRotation")
                .map(|rotation| vector(Some(rotation), "rootMotionBoneRotation", true, &place))
                .transpose()?,
            human: entries(description, "human", &place)?
                .iter()
                .enumerate()
                .map(|(index, entry)| human_bone(entry, &format!("{place}.human[{index}]")))
                .collect::<Result<_>>()?,
            skeleton: entries(description, "skeleton", &place)?
                .iter()
                .enumerate()
                .map(|(index, entry)| skeleton_bone(entry, &format!("{place}.skeleton[{index}]")))
                .collect::<Result<_>>()?,
        })
    }
}

fn fields(scope: &YamlNode, schema: &[(&str, &str)], place: &str) -> Result<UnityHumanFields> {
    schema
        .iter()
        .map(|(name, key)| Ok(((*name).to_owned(), scalar(scope, key, place)?)))
        .collect()
}

fn scalar(scope: &YamlNode, key: &str, place: &str) -> Result<Option<String>> {
    match scope.get(key) {
        None => Ok(None),
        Some(node) => node
            .text()
            .map(|text| Some(text.to_owned()))
            .ok_or_else(|| invalid_data(format!("{place}.{key} is not a scalar."))),
    }
}

fn required_scalar(scope: &YamlNode, key: &str, place: &str) -> Result<String> {
    scalar(scope, key, place)?.ok_or_else(|| invalid_data(format!("{place} has no {key}.")))
}

fn entries<'a>(description: &'a YamlNode, key: &str, place: &str) -> Result<&'a [YamlNode]> {
    match description.get(key) {
        None => Ok(&[]),
        Some(YamlNode::Sequence(items))
            if items
                .iter()
                .all(|item| matches!(item, YamlNode::Mapping(_))) =>
        {
            Ok(items)
        }
        Some(_) => Err(invalid_data(format!(
            "{place}.{key} is not a list of mappings."
        ))),
    }
}

fn vector(
    node: Option<&YamlNode>,
    key: &str,
    with_w: bool,
    place: &str,
) -> Result<UnityHumanVector> {
    let Some(node @ YamlNode::Mapping(_)) = node else {
        return Err(invalid_data(format!("{place}.{key} is not a mapping.")));
    };
    let inner = format!("{place}.{key}");
    let component = |name: &str| required_scalar(node, name, &inner);
    Ok(UnityHumanVector {
        x: component("x")?,
        y: component("y")?,
        z: component("z")?,
        w: with_w.then(|| component("w")).transpose()?,
    })
}

fn human_bone(entry: &YamlNode, place: &str) -> Result<UnityHumanBone> {
    let limit = entry
        .get("limit")
        .ok_or_else(|| invalid_data(format!("{place} has no limit.")))?;
    let limit_place = format!("{place}.limit");
    Ok(UnityHumanBone {
        bone_name: required_scalar(entry, "boneName", place)?,
        human_name: required_scalar(entry, "humanName", place)?,
        limit: UnityHumanLimit {
            min: vector(limit.get("min"), "min", false, &limit_place)?,
            max: vector(limit.get("max"), "max", false, &limit_place)?,
            value: vector(limit.get("value"), "value", false, &limit_place)?,
            length: scalar(limit, "length", &limit_place)?,
            modified: scalar(limit, "modified", &limit_place)?,
        },
    })
}

fn skeleton_bone(entry: &YamlNode, place: &str) -> Result<UnityHumanSkeletonBone> {
    Ok(UnityHumanSkeletonBone {
        name: required_scalar(entry, "name", place)?,
        parent_name: scalar(entry, "parentName", place)?,
        position: vector(entry.get("position"), "position", false, place)?,
        rotation: vector(entry.get("rotation"), "rotation", true, place)?,
        scale: vector(entry.get("scale"), "scale", false, place)?,
        transform_modified: scalar(entry, "transformModified", place)?,
    })
}
