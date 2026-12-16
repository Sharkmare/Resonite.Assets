//! Unity's exchange formats, with every rule the readers follow described in `docs/formats/unity.md`.

pub mod documents;
pub mod guid_map;
pub mod human_description;
pub mod json_form;
pub mod material;
pub mod mesh;
pub mod package;
pub mod project;
pub mod scene_graph;
mod tar;
pub mod texture_importer;
pub mod yaml;

pub use documents::{is_text_serialized, UnityDocument, UnityFile, UnityReference};
pub use guid_map::GuidMap;
pub use human_description::{
    UnityHumanBone, UnityHumanDescription, UnityHumanFields, UnityHumanLimit,
    UnityHumanSkeletonBone, UnityHumanVector,
};
pub use material::{
    UnityMaterial, UnityMaterialColor, UnityMaterialNumber, UnityMaterialTexture,
    UnityMaterialVector,
};
pub use mesh::{
    UnityMesh, UnityMeshBox, UnityMeshChannel, UnityMeshChannelLayout, UnityMeshRange,
    UnityMeshShape, UnityMeshShapeChannel, UnityMeshShapeVertex, UnityMeshSubMesh, UnityMeshVector,
};
pub use package::{AssetBytes, UnityPackage, UnityPackageEntry};
pub use project::UnityProject;
pub use scene_graph::{
    nested_address, UnityModelInstance, UnityModelObjectReference, UnityOrigin, UnityOverride,
    UnitySceneComponent, UnitySceneGraph, UnitySceneObject, UnityStaleOverride,
    UnityUnresolvedInstance,
};
pub use texture_importer::{UnityTextureFields, UnityTextureImporter};
pub use yaml::YamlNode;
