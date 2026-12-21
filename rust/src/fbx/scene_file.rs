use std::collections::BTreeMap;
use std::path::Path;

use crate::error::{invalid_data, Result};
use crate::fbx::document::{FbxDocument, FbxProperty};
use crate::fbx::scene_reader;
use crate::fbx::to_animation::{self, FbxAnimationConversion, FbxAnimationOptions};
use crate::fbx::to_mesh::{self, FbxMeshConversion, FbxMeshOptions, Scene};
use crate::fbx::transforms::Matrix;
use crate::values::{Float3, FloatQ};

/// One Properties70 entry with its type, label and values after the flags.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxPropertyValue {
    pub type_name: String,
    pub label: String,
    pub values: Vec<FbxProperty>,
}

impl FbxPropertyValue {
    pub fn number(&self, index: usize) -> Result<f64> {
        let value = match self.values.get(index) {
            Some(FbxProperty::Bool(flag)) => Some(f64::from(u8::from(*flag))),
            Some(property) => to_mesh::as_number(property),
            None => None,
        };
        value.ok_or_else(|| invalid_data(format!("Property value {index} is not a number.")))
    }

    pub fn text(&self, index: usize) -> Result<&str> {
        self.values
            .get(index)
            .and_then(to_mesh::text_of)
            .ok_or_else(|| invalid_data(format!("Property value {index} is not text.")))
    }
}

/// The file's GlobalSettings: axes, unit scale and time mode, as written.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxGlobalSettings {
    pub up_axis: i32,
    pub up_axis_sign: i32,
    pub front_axis: i32,
    pub front_axis_sign: i32,
    pub coord_axis: i32,
    pub coord_axis_sign: i32,
    pub unit_scale_factor: f64,
    pub original_unit_scale_factor: f64,
    pub time_mode: i32,
    pub custom_frame_rate: f64,
}

/// FbxEuler::EOrder: the first axis named turns first.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FbxRotationOrder {
    Xyz,
    Xzy,
    Yzx,
    Yxz,
    Zxy,
    Zyx,
    SphericXyz,
}

impl FbxRotationOrder {
    pub fn from_index(index: i32) -> Option<Self> {
        Some(match index {
            0 => Self::Xyz,
            1 => Self::Xzy,
            2 => Self::Yzx,
            3 => Self::Yxz,
            4 => Self::Zxy,
            5 => Self::Zyx,
            6 => Self::SphericXyz,
            _ => return None,
        })
    }
}

/// FbxTransform::EInheritType.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FbxInheritType {
    /// Rotations compose first, then scales, so a rotated child is not sheared.
    RrSs,
    /// The parent transform as one matrix, as Assimp and the engine compose it, and the default.
    RSrs,
    /// The parent's scale is not inherited.
    Rrs,
}

/// The properties of a Model's local transform, with the SDK's defaults for what the file omits.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxTransformProperties {
    pub translation: [f64; 3],
    pub rotation_offset: [f64; 3],
    pub rotation_pivot: [f64; 3],
    pub pre_rotation: [f64; 3],
    pub rotation: [f64; 3],
    pub post_rotation: [f64; 3],
    pub scaling_offset: [f64; 3],
    pub scaling_pivot: [f64; 3],
    pub scaling: [f64; 3],
    pub geometric_translation: [f64; 3],
    pub geometric_rotation: [f64; 3],
    pub geometric_scaling: [f64; 3],
    pub rotation_order: FbxRotationOrder,
    pub rotation_active: bool,
    pub inherit_type: FbxInheritType,
}

/// A node's transform after the import's X mirror.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FbxEngineTransform {
    pub position: Float3,
    pub rotation: FloatQ,
    pub scale: Float3,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxMeshGeometry {
    pub id: i64,
    pub name: String,
    pub polygon_count: usize,
}

/// An FBX Model, which other records name by its index in the file's model list.
#[derive(Clone, Debug)]
pub struct FbxModel {
    pub id: i64,
    pub name: String,
    /// The Model's subclass: Mesh, LimbNode, Null, Camera, Light.
    pub kind: String,
    pub parent: Option<usize>,
    pub children: Vec<usize>,
    pub transform: FbxTransformProperties,
    pub properties: BTreeMap<String, FbxPropertyValue>,
    /// The SDK's composition of every transform property, row-major, in the file's space.
    pub local_matrix: Matrix,
    /// The geometric translation, rotation and scale, which move the node's geometry and not its children.
    pub geometric_matrix: Matrix,
    /// The local matrix after the X mirror the import applies, as a slot takes it.
    pub engine_transform: FbxEngineTransform,
    /// True when the local matrix is no rotation and scale, so the engine transform is only the nearest.
    pub has_shear: bool,
    pub geometry: Option<FbxMeshGeometry>,
    /// Indices into the file's material list.
    pub materials: Vec<usize>,
    pub(crate) object_index: usize,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxTexture {
    pub id: i64,
    pub name: String,
    pub file_name: String,
    pub relative_file_name: String,
    /// The Video object the texture reads its image from, which may hold the file's bytes.
    pub video_name: Option<String>,
    pub embedded_content: Option<Vec<u8>>,
    /// The UV transform and wrap properties of the texture.
    pub properties: BTreeMap<String, FbxPropertyValue>,
}

/// A texture linked to a material property, such as DiffuseColor or NormalMap.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxTextureLink {
    pub slot: String,
    pub texture: FbxTexture,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxMaterial {
    pub id: i64,
    pub name: String,
    pub shading_model: String,
    pub properties: BTreeMap<String, FbxPropertyValue>,
    pub textures: Vec<FbxTextureLink>,
}

/// One skin cluster: its joint, its two bind matrices and the vertices it weights.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxCluster {
    pub joint: usize,
    pub transform: Matrix,
    pub transform_link: Matrix,
    pub control_points: Vec<i32>,
    pub weights: Vec<f64>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxBindPoseEntry {
    pub model: usize,
    pub matrix: Matrix,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxBindPose {
    pub name: String,
    pub is_bind_pose: bool,
    pub entries: Vec<FbxBindPoseEntry>,
}

/// The skin deformer of a mesh with its clusters, and the bind pose entries that name its joints.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxSkin {
    pub mesh: usize,
    pub clusters: Vec<FbxCluster>,
    pub bind_poses: Vec<FbxBindPose>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct FbxAnimationStackInfo {
    pub id: i64,
    pub name: String,
    pub layer_count: usize,
    pub curve_node_count: usize,
    pub local_start_seconds: f64,
    pub local_stop_seconds: f64,
}

/// The scene of an FBX file: models, meshes, materials, skins and animation stacks.
#[derive(Debug)]
pub struct FbxSceneFile {
    pub document: FbxDocument,
    pub settings: FbxGlobalSettings,
    pub models: Vec<FbxModel>,
    pub roots: Vec<usize>,
    pub materials: Vec<FbxMaterial>,
    pub skins: Vec<FbxSkin>,
    pub animation_stacks: Vec<FbxAnimationStackInfo>,
}

impl FbxSceneFile {
    pub fn read_file(path: impl AsRef<Path>) -> Result<FbxSceneFile> {
        FbxSceneFile::read(FbxDocument::read_file(path)?)
    }

    pub fn read(document: FbxDocument) -> Result<FbxSceneFile> {
        let contents = scene_reader::read_contents(&document)?;
        Ok(FbxSceneFile {
            document,
            settings: contents.settings,
            models: contents.models,
            roots: contents.roots,
            materials: contents.materials,
            skins: contents.skins,
            animation_stacks: contents.animation_stacks,
        })
    }

    /// The mesh of one model as a MeshX, by the same conversion the mesh read runs.
    pub fn convert_mesh(
        &self,
        model: &FbxModel,
        options: &FbxMeshOptions,
    ) -> Result<FbxMeshConversion> {
        let scene = Scene::new(&self.document);
        to_mesh::convert_model(&scene, &scene.objects[model.object_index], options)
    }

    /// One animation stack as AnimX tracks with every key kept, in the engine's mirrored space.
    pub fn convert_animation(
        &self,
        options: &FbxAnimationOptions,
    ) -> Result<FbxAnimationConversion> {
        to_animation::convert(self, options)
    }
}

pub(crate) struct SceneContents {
    pub settings: FbxGlobalSettings,
    pub models: Vec<FbxModel>,
    pub roots: Vec<usize>,
    pub materials: Vec<FbxMaterial>,
    pub skins: Vec<FbxSkin>,
    pub animation_stacks: Vec<FbxAnimationStackInfo>,
}
