use std::collections::HashSet;
use std::path::Path;

use super::*;
use crate::engine_import::unique_name;
use crate::error::Result;
use crate::fbx::to_mesh::{
    self as fbx_to_mesh, as_integer, connections, integers, kind, number_property, object_name,
    per_shape_name, text_of, vector3_property, Scene,
};
use crate::fbx::FbxDocument;
use crate::fbx::{FbxBlendShapeLayout, FbxMeshOptions, FbxNode, FbxProperty};

// Texture connections the import carries to a material map, by slot.
const FBX_SLOT_OF_PROPERTY: [(&str, &str); 22] = [
    ("DiffuseColor", "baseColor"),
    ("Maya|TEX_color_map", "baseColor"),
    ("Maya|baseColor", "baseColor"),
    ("3dsMax|Parameters|base_color_map", "baseColor"),
    ("Maya|TEX_roughness_map", "metallicRoughness"),
    ("Maya|diffuseRoughness", "metallicRoughness"),
    ("3dsMax|Parameters|roughness_map", "metallicRoughness"),
    ("NormalMap", "normal"),
    ("Bump", "normal"),
    ("Maya|TEX_normal_map", "normal"),
    ("Maya|normalCamera", "normal"),
    ("3dsMax|Parameters|bump_map", "normal"),
    ("AmbientColor", "occlusion"),
    ("Maya|TEX_ao_map", "occlusion"),
    ("EmissiveColor", "emissive"),
    ("EmissiveFactor", "emissive"),
    ("Maya|TEX_emissive_map", "emissive"),
    ("Maya|emissionColor", "emissive"),
    ("ReflectionFactor", "metallicRoughness"),
    ("Maya|TEX_metallic_map", "metallicRoughness"),
    ("Maya|metalness", "metallicRoughness"),
    ("3dsMax|Parameters|metalness_map", "metallicRoughness"),
];

const FBX_METALLIC_PROPERTIES: [&str; 4] = [
    "ReflectionFactor",
    "Maya|TEX_metallic_map",
    "Maya|metalness",
    "3dsMax|Parameters|metalness_map",
];

// The import makes a material only for a mesh part, so one that no polygon uses never arrives.
fn fbx_drawn_materials<'document>(scene: &Scene<'document>) -> Result<Vec<&'document FbxNode>> {
    let mut drawn: Vec<&FbxNode> = Vec::new();
    for model in imported_models(scene) {
        let geometries = scene.children_of_kind(model, "Geometry", "Mesh");
        let Some(layer) = geometries
            .first()
            .and_then(|geometry| geometry.child("LayerElementMaterial"))
        else {
            continue;
        };
        let mut indices = integers(layer.child("Materials"), "Materials")?.unwrap_or_default();
        if fbx_to_mesh::text(layer.child("MappingInformationType")) == Some("AllSame") {
            indices.truncate(1);
        } else {
            indices.sort_unstable();
            indices.dedup();
        }
        let materials: Vec<&FbxNode> = scene
            .children(model)
            .into_iter()
            .filter(|child| child.name == "Material")
            .collect();
        for index in indices {
            let found = usize::try_from(index)
                .ok()
                .and_then(|index| materials.get(index));
            if let Some(material) = found {
                if !drawn.iter().any(|seen| std::ptr::eq(*seen, *material)) {
                    drawn.push(material);
                }
            }
        }
    }
    Ok(drawn)
}

fn fbx_texture_properties<'document>(
    scene: &Scene<'document>,
    material: &FbxNode,
) -> Vec<&'document str> {
    scene
        .property_children(material)
        .into_iter()
        .filter(|(child, _)| child.name == "Texture")
        .map(|(_, property)| property)
        .collect()
}

fn check_fbx_material(scene: &Scene, material: &FbxNode, tally: &mut Tally) {
    let label = object_name(material);
    for property in fbx_texture_properties(scene, material) {
        let item = format!("{label}/{property}");
        if FBX_METALLIC_PROPERTIES.contains(&property) {
            tally.name(FBX_METALLIC_TEXTURE_IGNORED, item);
        } else if !FBX_SLOT_OF_PROPERTY
            .iter()
            .any(|(known, _)| *known == property)
        {
            tally.name(FBX_TEXTURE_IGNORED, item);
        }
    }
    if number_property(material, "Opacity").is_some_and(|opacity| opacity < 1.0) {
        tally.name(FBX_OPACITY_IGNORED, label);
    }
}

fn check_fbx_expected_materials(
    scene: &Scene,
    options: &ImportCheckOptions,
    tally: &mut Tally,
) -> Result<()> {
    let drawn = fbx_drawn_materials(scene)?;
    for (expected, slots) in &options.expected_materials {
        let found = drawn.iter().find(|node| object_name(node) == *expected);
        let Some(material) = found else {
            tally.name(EXPECTED_MATERIAL_MISSING, expected.clone());
            continue;
        };
        let connected = fbx_texture_properties(scene, material);
        for slot in TEXTURE_SLOTS {
            let filled = FBX_SLOT_OF_PROPERTY
                .iter()
                .any(|(property, filled)| *filled == slot && connected.contains(property));
            if slots.iter().any(|wanted| wanted == slot) && !filled {
                tally.name(EXPECTED_TEXTURE_MISSING, format!("{expected}/{slot}"));
            }
        }
    }
    Ok(())
}

pub const FBX_IN_BETWEEN_SHAPES_SPLIT: &str = "fbx-in-between-shapes-split";
pub const FBX_SHAPE_WITHOUT_NORMALS_DROPPED: &str = "fbx-shape-without-normals-dropped";
pub const FBX_BLENDSHAPE_RENAMED: &str = "fbx-blendshape-renamed";
pub const FBX_UNNAMED_BLENDSHAPE: &str = "fbx-unnamed-blendshape";
pub const FBX_ANIMATION_TIME_SCALED: &str = "fbx-animation-time-scaled";
pub const FBX_TEXTURE_IGNORED: &str = "fbx-texture-ignored";
pub const FBX_METALLIC_TEXTURE_IGNORED: &str = "fbx-metallic-texture-ignored";
pub const FBX_OPACITY_IGNORED: &str = "fbx-opacity-ignored";
pub const FBX_FINDING_IDS: [&str; 8] = [
    FBX_IN_BETWEEN_SHAPES_SPLIT,
    FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
    FBX_BLENDSHAPE_RENAMED,
    FBX_UNNAMED_BLENDSHAPE,
    FBX_TEXTURE_IGNORED,
    FBX_METALLIC_TEXTURE_IGNORED,
    FBX_OPACITY_IGNORED,
    FBX_ANIMATION_TIME_SCALED,
];

/// Every finding the FBX check reports, the glTF ones it shares included, in the catalog's order.
pub const FBX_CHECK_FINDING_IDS: [&str; 14] = [
    BONE_INFLUENCES_OVER_4,
    EMPTY_BLENDSHAPE_STRIPPED,
    DUPLICATE_BLENDSHAPE_NAME,
    FBX_IN_BETWEEN_SHAPES_SPLIT,
    FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
    FBX_BLENDSHAPE_RENAMED,
    FBX_UNNAMED_BLENDSHAPE,
    FBX_TEXTURE_IGNORED,
    FBX_METALLIC_TEXTURE_IGNORED,
    FBX_OPACITY_IGNORED,
    FBX_ANIMATION_TIME_SCALED,
    NEGATIVE_SCALE_NODE,
    EXPECTED_MATERIAL_MISSING,
    EXPECTED_TEXTURE_MISSING,
];

// What the model import does to the blendshapes, skins and node transforms of an FBX file.
pub fn check_fbx_file(
    path: impl AsRef<Path>,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    check_fbx(&FbxDocument::read_file(path)?, options)
}

pub fn check_fbx(
    document: &FbxDocument,
    options: &ImportCheckOptions,
) -> Result<ImportCheckReport> {
    validate_fbx(options)?;
    let scene = Scene::new(document);
    let mut tally = Tally::new(&FBX_CHECK_FINDING_IDS);
    for model in scene
        .objects
        .iter()
        .filter(|node| node.name == "Model" && kind(node) == "Mesh")
    {
        if let Some(&geometry) = scene.children_of_kind(model, "Geometry", "Mesh").first() {
            check_fbx_geometry(&scene, model, geometry, options, &mut tally)?;
        }
    }
    for stack in scene.objects.iter().filter(|node| {
        node.name == "AnimationStack" && fbx_stack_holds_transform_keys(document, &scene, node)
    }) {
        tally.name(FBX_ANIMATION_TIME_SCALED, object_name(stack));
    }
    for model in imported_models(&scene) {
        if fbx_mirrors(model)? {
            tally.name(NEGATIVE_SCALE_NODE, object_name(model));
        }
    }
    for material in fbx_drawn_materials(&scene)? {
        check_fbx_material(&scene, material, &mut tally);
    }
    check_fbx_expected_materials(&scene, options, &mut tally)?;
    Ok(tally.report(&options.fixed_findings))
}

fn validate_fbx(options: &ImportCheckOptions) -> Result<()> {
    let known = all_finding_ids();
    let mut unknown = unknown_findings(&options.fixed_findings, &known);
    unknown.sort_unstable();
    unknown.dedup();
    refuse_unknown_findings(&unknown)?;
    validate_materials_and_strips(options)
}

struct ImportedShape<'document> {
    channel: &'document FbxNode,
    shape: &'document FbxNode,
    shapes_in_channel: usize,
}

fn check_fbx_geometry(
    scene: &Scene,
    model: &FbxNode,
    geometry: &FbxNode,
    options: &ImportCheckOptions,
    tally: &mut Tally,
) -> Result<()> {
    let geometry_label = object_name(geometry);
    let mut shapes = Vec::new();
    for deformer in scene.children_of_kind(geometry, "Deformer", "BlendShape") {
        for channel in scene.children_of_kind(deformer, "Deformer", "BlendShapeChannel") {
            let in_channel = scene.children_of_kind(channel, "Geometry", "Shape");
            if in_channel.len() > 1 {
                tally.name(
                    FBX_IN_BETWEEN_SHAPES_SPLIT,
                    format!("{geometry_label}/{}", object_name(channel)),
                );
            }
            let shapes_in_channel = in_channel.len();
            shapes.extend(in_channel.into_iter().map(|shape| ImportedShape {
                channel,
                shape,
                shapes_in_channel,
            }));
        }
    }
    for imported in shapes
        .iter()
        .filter(|imported| !fbx_shape_arrives(imported.shape))
    {
        tally.name(
            FBX_SHAPE_WITHOUT_NORMALS_DROPPED,
            format!(
                "{geometry_label}/{}.{}",
                object_name(imported.channel),
                object_name(imported.shape)
            ),
        );
    }

    let conversion = fbx_to_mesh::convert_model(
        scene,
        model,
        &FbxMeshOptions {
            allowed_losses: fbx_to_mesh::LOSS_NAMES
                .iter()
                .map(|name| (*name).to_owned())
                .collect(),
            blend_shape_layout: FbxBlendShapeLayout::PerShapeAsImported,
            ..FbxMeshOptions::default()
        },
    )?;
    let trimmed = conversion
        .losses
        .iter()
        .find(|loss| loss.name == fbx_to_mesh::BONE_INFLUENCES_OVER_4)
        .map_or(0, |loss| loss.count);
    tally.add(BONE_INFLUENCES_OVER_4, trimmed);

    // The import drops a shape without normals before renaming duplicates.
    let mut taken = HashSet::new();
    for (index, imported) in shapes.iter().enumerate() {
        if !fbx_shape_arrives(imported.shape) {
            continue;
        }
        let written = per_shape_name(imported.channel, imported.shape);
        let imported_name = unique_name(written.clone(), &mut taken);
        if imported_name != written {
            tally.add(DUPLICATE_BLENDSHAPE_NAME, 1);
        }
        if object_name(imported.channel).is_empty() || object_name(imported.shape).is_empty() {
            tally.name(
                FBX_UNNAMED_BLENDSHAPE,
                format!("{geometry_label}/{imported_name}"),
            );
        }
        if imported.shapes_in_channel == 1 {
            tally.name(
                FBX_BLENDSHAPE_RENAMED,
                format!("{geometry_label}/{}", object_name(imported.channel)),
            );
        }
        let largest = largest_delta(&conversion.mesh, &conversion.mesh.blend_shapes[index]);
        let in_geometry = format!("{geometry_label}/{imported_name}");
        if strips_unaccepted(options, largest, &imported_name, &in_geometry) {
            tally.name(EMPTY_BLENDSHAPE_STRIPPED, in_geometry);
        }
    }
    Ok(())
}

// Assimp's ShapeGeometry skips a shape that lacks Indexes, Vertices or Normals.
fn fbx_shape_arrives(shape: &FbxNode) -> bool {
    shape.child("Normals").is_some()
}

const FBX_TRANSFORM_PROPERTIES: [&str; 3] = ["Lcl Translation", "Lcl Rotation", "Lcl Scaling"];

fn fbx_stack_holds_transform_keys(document: &FbxDocument, scene: &Scene, stack: &FbxNode) -> bool {
    let transform_curve_nodes: HashSet<i64> = connections(document)
        .iter()
        .filter(|connection| {
            connection.name == "C"
                && connection.properties.len() >= 4
                && text_of(&connection.properties[0]) == Some("OP")
                && text_of(&connection.properties[3])
                    .is_some_and(|property| FBX_TRANSFORM_PROPERTIES.contains(&property))
        })
        .filter_map(|connection| as_integer(&connection.properties[1]))
        .collect();
    scene
        .children(stack)
        .into_iter()
        .filter(|layer| layer.name == "AnimationLayer")
        .any(|layer| {
            scene.children(layer).into_iter().any(|curve_node| {
                curve_node.name == "AnimationCurveNode"
                    && curve_node
                        .properties
                        .first()
                        .and_then(as_integer)
                        .is_some_and(|id| transform_curve_nodes.contains(&id))
                    && scene.children(curve_node).into_iter().any(|curve| {
                        curve.name == "AnimationCurve"
                            && match curve
                                .child("KeyTime")
                                .and_then(|child| child.properties.first())
                            {
                                Some(FbxProperty::LongArray(listed)) => !listed.is_empty(),
                                Some(FbxProperty::IntArray(listed)) => !listed.is_empty(),
                                _ => false,
                            }
                    })
            })
        })
}

fn imported_models<'document>(scene: &Scene<'document>) -> Vec<&'document FbxNode> {
    let mut seen = HashSet::new();
    let mut models = Vec::new();
    let mut pending: Vec<&FbxNode> = scene
        .root_children()
        .into_iter()
        .filter(|node| node.name == "Model")
        .rev()
        .collect();
    while let Some(model) = pending.pop() {
        if !seen.insert(std::ptr::from_ref(model)) {
            continue;
        }
        models.push(model);
        pending.extend(
            scene
                .children(model)
                .into_iter()
                .filter(|node| node.name == "Model")
                .rev(),
        );
    }
    models
}

// Only Lcl Scaling can mirror a node: rotations keep the handedness.
fn fbx_mirrors(model: &FbxNode) -> Result<bool> {
    Ok(vector3_property(model, "Lcl Scaling")?
        .is_some_and(|scale| scale[0] * scale[1] * scale[2] < 0.0))
}
