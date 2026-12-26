use std::collections::{BTreeMap, HashMap};

use crate::error::{invalid_data, not_supported, number_words, Result};
use crate::fbx::document::{FbxDocument, FbxNode, FbxProperty};
use crate::fbx::scene_file::{
    FbxAnimationStackInfo, FbxBindPose, FbxBindPoseEntry, FbxCluster, FbxGlobalSettings,
    FbxInheritType, FbxMaterial, FbxMeshGeometry, FbxModel, FbxPropertyValue, FbxRotationOrder,
    FbxSkin, FbxTexture, FbxTextureLink, FbxTransformProperties, SceneContents,
};
use crate::fbx::to_mesh::overflows_float32;
use crate::fbx::to_mesh::{
    as_integer, doubles, integer, integers, kind, object_name, text, text_of, Scene,
};
use crate::fbx::transforms::{self, Matrix};

pub(crate) const TICKS_PER_SECOND: f64 = 46186158000.0;

struct Connection {
    kind: String,
    child: i64,
    parent: i64,
    property: Option<String>,
}

pub(crate) fn read_contents(document: &FbxDocument) -> Result<SceneContents> {
    Reader {
        document,
        scene: Scene::new(document),
        connections: Vec::new(),
        model_index_by_id: HashMap::new(),
    }
    .read()
}

pub(crate) fn properties_of(owner: &FbxNode) -> BTreeMap<String, FbxPropertyValue> {
    let mut properties = BTreeMap::new();
    let entries = owner
        .child("Properties70")
        .map(|node| node.children.as_slice())
        .unwrap_or(&[]);
    for entry in entries {
        if entry.name != "P" || entry.properties.len() < 4 {
            continue;
        }
        let Some(name) = text_of(&entry.properties[0]) else {
            continue;
        };
        properties.insert(
            name.to_owned(),
            FbxPropertyValue {
                type_name: text_of(&entry.properties[1]).unwrap_or("").to_owned(),
                label: text_of(&entry.properties[2]).unwrap_or("").to_owned(),
                values: entry.properties[4..].to_vec(),
            },
        );
    }
    properties
}

pub(crate) fn node_id(node: &FbxNode) -> Result<i64> {
    node.properties
        .first()
        .and_then(as_integer)
        .ok_or_else(|| invalid_data(format!("A {} has no id.", node.name)))
}

fn vector_property(
    properties: &BTreeMap<String, FbxPropertyValue>,
    name: &str,
    fill: f64,
) -> Result<[f64; 3]> {
    let Some(value) = properties.get(name) else {
        return Ok([fill; 3]);
    };
    if value.values.len() < 3 {
        return Err(invalid_data(format!(
            "Property '{name}' is not three numbers."
        )));
    }
    Ok([value.number(0)?, value.number(1)?, value.number(2)?])
}

// A transform composes into a matrix, where one infinity or NaN spoils every part.
pub(crate) fn require_usable(values: &[f64], what: &str) -> Result<()> {
    match values
        .iter()
        .find(|value| !value.is_finite() || overflows_float32(**value))
    {
        None => Ok(()),
        Some(&value) => Err(invalid_data(format!(
            "{what} is {}, and a transform takes numbers that fit a 32-bit float.",
            number_words(value)
        ))),
    }
}

fn transform_of(
    properties: &BTreeMap<String, FbxPropertyValue>,
    model: &str,
) -> Result<FbxTransformProperties> {
    let order = match properties.get("RotationOrder") {
        Some(value) => value.number(0)? as i32,
        None => 0,
    };
    let rotation_order = FbxRotationOrder::from_index(order).ok_or_else(|| {
        invalid_data(format!("Rotation order {order} is not an FBX Euler order."))
    })?;
    let inherit = match properties.get("InheritType") {
        Some(value) => value.number(0)? as i32,
        None => 1,
    };
    if inherit != 1 {
        return Err(not_supported(format!(
            "fbx-inherit-type: inherit type {inherit} composes a child with its parent differently from the plain matrix product this reader applies."
        )));
    }
    if let Some(active) = properties.get("RotationActive") {
        if active.number(0)? == 0.0 {
            return Err(not_supported(
                "fbx-rotation-inactive: a model with RotationActive off takes its pre and post rotation differently from the composition this reader applies.",
            ));
        }
    }
    for name in [
        "Lcl Translation",
        "RotationOffset",
        "RotationPivot",
        "PreRotation",
        "Lcl Rotation",
        "PostRotation",
        "ScalingOffset",
        "ScalingPivot",
        "Lcl Scaling",
        "GeometricTranslation",
        "GeometricRotation",
        "GeometricScaling",
    ] {
        require_usable(
            &vector_property(properties, name, 0.0)?,
            &format!("Model '{model}' property '{name}'"),
        )?;
    }
    Ok(FbxTransformProperties {
        translation: vector_property(properties, "Lcl Translation", 0.0)?,
        rotation_offset: vector_property(properties, "RotationOffset", 0.0)?,
        rotation_pivot: vector_property(properties, "RotationPivot", 0.0)?,
        pre_rotation: vector_property(properties, "PreRotation", 0.0)?,
        rotation: vector_property(properties, "Lcl Rotation", 0.0)?,
        post_rotation: vector_property(properties, "PostRotation", 0.0)?,
        scaling_offset: vector_property(properties, "ScalingOffset", 0.0)?,
        scaling_pivot: vector_property(properties, "ScalingPivot", 0.0)?,
        scaling: vector_property(properties, "Lcl Scaling", 1.0)?,
        geometric_translation: vector_property(properties, "GeometricTranslation", 0.0)?,
        geometric_rotation: vector_property(properties, "GeometricRotation", 0.0)?,
        geometric_scaling: vector_property(properties, "GeometricScaling", 1.0)?,
        rotation_order,
        rotation_active: true,
        inherit_type: FbxInheritType::RSrs,
    })
}

fn matrix_of(owner: &FbxNode, name: &str) -> Result<Matrix> {
    match doubles(owner.child(name), name)? {
        Some(values) if values.len() == 16 => Ok(transforms::from_file_order(&values)),
        _ => Err(invalid_data(format!(
            "'{}' has no 4x4 {name}.",
            object_name(owner)
        ))),
    }
}

struct Reader<'document> {
    document: &'document FbxDocument,
    scene: Scene<'document>,
    connections: Vec<Connection>,
    model_index_by_id: HashMap<i64, usize>,
}

impl<'document> Reader<'document> {
    fn read(mut self) -> Result<SceneContents> {
        self.read_connections();
        let settings = self.read_settings()?;
        let mut models = self.read_models()?;
        let roots = self.link_tree(&mut models)?;
        let mut materials = Vec::new();
        let mut material_index_by_id = HashMap::new();
        for model in &mut models {
            self.attach_geometry(model, &mut materials, &mut material_index_by_id)?;
        }
        let mut skins = Vec::new();
        for (index, model) in models.iter().enumerate() {
            if model.geometry.is_some() {
                if let Some(skin) = self.read_skin(index, model)? {
                    skins.push(skin);
                }
            }
        }
        let mut animation_stacks = Vec::new();
        for node in self.scene.objects {
            if node.name == "AnimationStack" {
                animation_stacks.push(self.read_stack(node)?);
            }
        }
        Ok(SceneContents {
            settings,
            models,
            roots,
            materials,
            skins,
            animation_stacks,
        })
    }

    fn read_connections(&mut self) {
        let entries = self
            .document
            .node("Connections")
            .map(|node| node.children.as_slice())
            .unwrap_or(&[]);
        for connection in entries {
            if connection.name != "C" || connection.properties.len() < 3 {
                continue;
            }
            let (Some(kind), Some(child), Some(parent)) = (
                text_of(&connection.properties[0]),
                as_integer(&connection.properties[1]),
                as_integer(&connection.properties[2]),
            ) else {
                continue;
            };
            self.connections.push(Connection {
                kind: kind.to_owned(),
                child,
                parent,
                property: connection
                    .properties
                    .get(3)
                    .and_then(text_of)
                    .map(str::to_owned),
            });
        }
    }

    fn read_settings(&self) -> Result<FbxGlobalSettings> {
        let settings = self
            .document
            .node("GlobalSettings")
            .map(properties_of)
            .unwrap_or_default();
        let integer_of = |name: &str, fallback: i32| -> Result<i32> {
            match settings.get(name) {
                Some(value) => Ok(value.number(0)? as i32),
                None => Ok(fallback),
            }
        };
        let number_of = |name: &str, fallback: f64| -> Result<f64> {
            match settings.get(name) {
                Some(value) => value.number(0),
                None => Ok(fallback),
            }
        };
        Ok(FbxGlobalSettings {
            up_axis: integer_of("UpAxis", 1)?,
            up_axis_sign: integer_of("UpAxisSign", 1)?,
            front_axis: integer_of("FrontAxis", 2)?,
            front_axis_sign: integer_of("FrontAxisSign", 1)?,
            coord_axis: integer_of("CoordAxis", 0)?,
            coord_axis_sign: integer_of("CoordAxisSign", 1)?,
            unit_scale_factor: number_of("UnitScaleFactor", 1.0)?,
            original_unit_scale_factor: number_of("OriginalUnitScaleFactor", 1.0)?,
            time_mode: integer_of("TimeMode", 0)?,
            custom_frame_rate: number_of("CustomFrameRate", -1.0)?,
        })
    }

    fn read_models(&mut self) -> Result<Vec<FbxModel>> {
        let mut models = Vec::new();
        for (object_index, node) in self.scene.objects.iter().enumerate() {
            if node.name != "Model" {
                continue;
            }
            let id = node_id(node)?;
            let properties = properties_of(node);
            let transform = transform_of(&properties, &object_name(node))?;
            let local_matrix = transforms::local(&transform)?;
            let geometric_matrix = transforms::geometric(&transform)?;
            let (engine_transform, has_shear) = transforms::narrowed_to_engine(&local_matrix)?;
            self.model_index_by_id.insert(id, models.len());
            models.push(FbxModel {
                id,
                name: object_name(node),
                kind: kind(node).to_owned(),
                parent: None,
                children: Vec::new(),
                transform,
                properties,
                local_matrix,
                geometric_matrix,
                engine_transform,
                has_shear,
                geometry: None,
                materials: Vec::new(),
                object_index,
            });
        }
        Ok(models)
    }

    fn model_of(&self, node: &FbxNode) -> Result<usize> {
        let id = node_id(node)?;
        self.model_index_by_id
            .get(&id)
            .copied()
            .ok_or_else(|| invalid_data(format!("Object {id} is not a model.")))
    }

    fn link_tree(&self, models: &mut [FbxModel]) -> Result<Vec<usize>> {
        for parent in 0..models.len() {
            let node = &self.scene.objects[models[parent].object_index];
            for child in self.scene.children(node) {
                if child.name != "Model" {
                    continue;
                }
                let child_index = self.model_of(child)?;
                models[child_index].parent = Some(parent);
                models[parent].children.push(child_index);
            }
        }
        self.scene
            .root_children()
            .into_iter()
            .filter(|node| node.name == "Model")
            .map(|node| self.model_of(node))
            .collect()
    }

    fn attach_geometry(
        &self,
        model: &mut FbxModel,
        materials: &mut Vec<FbxMaterial>,
        material_index_by_id: &mut HashMap<i64, usize>,
    ) -> Result<()> {
        let node = &self.scene.objects[model.object_index];
        for child in self.scene.children(node) {
            if child.name == "Geometry" && kind(child) == "Mesh" {
                let polygon_count =
                    integers(child.child("PolygonVertexIndex"), "PolygonVertexIndex")?
                        .map_or(0, |indices| {
                            indices.iter().filter(|index| **index < 0).count()
                        });
                model.geometry = Some(FbxMeshGeometry {
                    id: node_id(child)?,
                    name: object_name(child),
                    polygon_count,
                });
            } else if child.name == "Material" {
                let id = node_id(child)?;
                let index = match material_index_by_id.get(&id) {
                    Some(index) => *index,
                    None => {
                        materials.push(self.read_material(child, id));
                        material_index_by_id.insert(id, materials.len() - 1);
                        materials.len() - 1
                    }
                };
                model.materials.push(index);
            }
        }
        Ok(())
    }

    fn read_material(&self, node: &FbxNode, id: i64) -> FbxMaterial {
        let mut material = FbxMaterial {
            id,
            name: object_name(node),
            shading_model: text(node.child("ShadingModel")).unwrap_or("").to_owned(),
            properties: properties_of(node),
            textures: Vec::new(),
        };
        for connection in &self.connections {
            let Some(slot) = &connection.property else {
                continue;
            };
            if connection.kind != "OP" || connection.parent != id {
                continue;
            }
            if let Some(texture) = self.scene.find(connection.child) {
                if texture.name == "Texture" {
                    material.textures.push(FbxTextureLink {
                        slot: slot.clone(),
                        texture: self.read_texture(texture, connection.child),
                    });
                }
            }
        }
        material
    }

    fn read_texture(&self, node: &FbxNode, id: i64) -> FbxTexture {
        let video = self
            .connections
            .iter()
            .filter(|link| link.kind == "OO" && link.parent == id)
            .filter_map(|link| self.scene.find(link.child))
            .find(|found| found.name == "Video");
        let content = video
            .and_then(|video| video.child("Content"))
            .and_then(|content| content.properties.first())
            .and_then(|property| match property {
                FbxProperty::Raw(bytes) if !bytes.is_empty() => Some(bytes.clone()),
                _ => None,
            });
        FbxTexture {
            id,
            name: object_name(node),
            file_name: text(node.child("FileName")).unwrap_or("").to_owned(),
            relative_file_name: text(node.child("RelativeFilename"))
                .unwrap_or("")
                .to_owned(),
            video_name: video.map(object_name),
            embedded_content: content,
            properties: properties_of(node),
        }
    }

    fn read_skin(&self, model_index: usize, model: &FbxModel) -> Result<Option<FbxSkin>> {
        let model_node = &self.scene.objects[model.object_index];
        let Some(geometry) = self
            .scene
            .children_of_kind(model_node, "Geometry", "Mesh")
            .into_iter()
            .next()
        else {
            return Ok(None);
        };
        let Some(skin) = self
            .scene
            .children_of_kind(geometry, "Deformer", "Skin")
            .into_iter()
            .next()
        else {
            return Ok(None);
        };
        let mut clusters = Vec::new();
        for cluster in self.scene.children_of_kind(skin, "Deformer", "Cluster") {
            let joint_node = self
                .scene
                .children(cluster)
                .into_iter()
                .find(|child| child.name == "Model")
                .ok_or_else(|| {
                    invalid_data(format!(
                        "Cluster '{}' names no joint.",
                        object_name(cluster)
                    ))
                })?;
            let control_points = integers(cluster.child("Indexes"), "Indexes")?.unwrap_or_default();
            let weights = doubles(cluster.child("Weights"), "Weights")?.unwrap_or_default();
            if control_points.len() != weights.len() {
                return Err(invalid_data(format!(
                    "Cluster '{}' has {} indices and {} weights.",
                    object_name(cluster),
                    control_points.len(),
                    weights.len()
                )));
            }
            clusters.push(FbxCluster {
                joint: self.model_of(joint_node)?,
                transform: matrix_of(cluster, "Transform")?,
                transform_link: matrix_of(cluster, "TransformLink")?,
                control_points,
                weights,
            });
        }
        let mut bind_poses = Vec::new();
        for pose in self.scene.objects {
            if pose.name != "Pose" || kind(pose) != "BindPose" {
                continue;
            }
            let bind_pose = self.read_pose(pose)?;
            let names_skin = bind_pose.entries.iter().any(|entry| {
                entry.model == model_index
                    || clusters.iter().any(|cluster| cluster.joint == entry.model)
            });
            if names_skin {
                bind_poses.push(bind_pose);
            }
        }
        Ok(Some(FbxSkin {
            mesh: model_index,
            clusters,
            bind_poses,
        }))
    }

    fn read_pose(&self, pose: &FbxNode) -> Result<FbxBindPose> {
        let mut entries = Vec::new();
        for pose_node in pose
            .children
            .iter()
            .filter(|child| child.name == "PoseNode")
        {
            let id = integer(pose_node.child("Node"))
                .ok_or_else(|| invalid_data("A PoseNode names no node."))?;
            if let Some(model) = self.model_index_by_id.get(&id) {
                entries.push(FbxBindPoseEntry {
                    model: *model,
                    matrix: matrix_of(pose_node, "Matrix")?,
                });
            }
        }
        Ok(FbxBindPose {
            name: object_name(pose),
            is_bind_pose: true,
            entries,
        })
    }

    fn read_stack(&self, stack: &FbxNode) -> Result<FbxAnimationStackInfo> {
        let properties = properties_of(stack);
        let seconds_of = |name: &str| -> Result<f64> {
            match properties.get(name) {
                Some(value) => Ok(value.number(0)? / TICKS_PER_SECOND),
                None => Ok(0.0),
            }
        };
        let layers: Vec<&FbxNode> = self
            .scene
            .children(stack)
            .into_iter()
            .filter(|child| child.name == "AnimationLayer")
            .collect();
        let curve_node_count = layers
            .iter()
            .map(|layer| {
                self.scene
                    .children(layer)
                    .into_iter()
                    .filter(|child| child.name == "AnimationCurveNode")
                    .count()
            })
            .sum();
        Ok(FbxAnimationStackInfo {
            id: node_id(stack)?,
            name: object_name(stack),
            layer_count: layers.len(),
            curve_node_count,
            local_start_seconds: seconds_of("LocalStart")?,
            local_stop_seconds: seconds_of("LocalStop")?,
        })
    }
}
