mod common;

use common::fixture;
use resonite_assets::animations::{CurveTrack, Keyframe, KeyframeInterpolation};
use resonite_assets::conversion::ConversionLoss;
use resonite_assets::error::Error;
use resonite_assets::fbx::to_animation::{BETWEEN_KEY_MOTION, CUBIC_TANGENTS};
use resonite_assets::fbx::{
    FbxAnimationConversion, FbxAnimationOptions, FbxAnimationProperty, FbxDocument, FbxMeshOptions,
    FbxModel, FbxSceneFile, FbxSkin, ANIMATION_LOSS_NAMES,
};
use resonite_assets::json::Json;
use resonite_assets::values::{Float3, FloatQ};

const DOUBLE_TOLERANCE: f64 = 1e-9;
const FLOAT_TOLERANCE: f64 = 1e-6;

const SCENE_FILES: [&str; 11] = [
    "scene_transforms",
    "scene_transform_parts",
    "scene_animation",
    "scene_blendshape",
    "scene_cubic_key",
    "scene_two_stacks",
    "scene_negative_time",
    "blender_skinned",
    "blender_polygons",
    "blender_shape_keys",
    "synthetic_mirrored_nodes",
];

fn read(name: &str) -> FbxSceneFile {
    FbxSceneFile::read_file(fixture(&format!("fbx/{name}.fbx"))).unwrap()
}

fn all_losses() -> FbxAnimationOptions {
    FbxAnimationOptions {
        allowed_losses: ANIMATION_LOSS_NAMES
            .iter()
            .map(|name| (*name).to_owned())
            .collect(),
        ..FbxAnimationOptions::default()
    }
}

fn converted(name: &str, options: &FbxAnimationOptions) -> Result<FbxAnimationConversion, Error> {
    read(name).convert_animation(options)
}

fn ascii(objects: &str, connections: &str) -> Result<FbxSceneFile, Error> {
    let text = format!("Objects:  {{\n{objects}}}\nConnections:  {{\n{connections}}}\n");
    FbxSceneFile::read(FbxDocument::read(text.as_bytes())?)
}

fn model_named<'file>(file: &'file FbxSceneFile, name: &str) -> &'file FbxModel {
    let mut matches = file.models.iter().filter(|model| model.name == name);
    let found = matches.next().unwrap();
    assert!(matches.next().is_none(), "two models are named {name}");
    found
}

fn vector_track<'conversion>(
    conversion: &'conversion FbxAnimationConversion,
    model_name: &str,
    file: &FbxSceneFile,
    property: FbxAnimationProperty,
) -> &'conversion CurveTrack<Float3> {
    let target = conversion
        .targets
        .iter()
        .find(|target| file.models[target.model].name == model_name && target.property == property)
        .unwrap();
    conversion.animation.tracks[target.track_index]
        .as_any()
        .downcast_ref::<CurveTrack<Float3>>()
        .unwrap()
}

#[test]
fn the_model_tree_keeps_its_parents_and_roots() {
    let file = read("scene_transforms");

    assert_eq!(8, file.models.len());
    assert_eq!(7, file.roots.len());
    let child_index = file
        .models
        .iter()
        .position(|model| model.name == "Child")
        .unwrap();
    let parent_index = file.models[child_index].parent.unwrap();
    assert_eq!("Parent", file.models[parent_index].name);
    assert_eq!(vec![child_index], file.models[parent_index].children);
}

#[test]
fn a_local_matrix_is_translation_then_rotation_then_scale() {
    let file = read("scene_transforms");
    let parent = model_named(&file, "Parent");
    let expected = [
        0.0, 0.0, 2.0, 3.0, 0.0, 2.0, 0.0, 0.0, -2.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];

    for (index, value) in expected.iter().enumerate() {
        assert!(
            (value - parent.local_matrix[index]).abs() < DOUBLE_TOLERANCE,
            "entry {index}: {}",
            parent.local_matrix[index]
        );
    }
    assert_eq!(
        Float3::new(-3.0, 0.0, 0.0),
        parent.engine_transform.position
    );
    assert_eq!(Float3::new(2.0, 2.0, 2.0), parent.engine_transform.scale);
    let half = 0.5f64.sqrt();
    assert!((f64::from(parent.engine_transform.rotation.y) + half).abs() < FLOAT_TOLERANCE);
    assert!((f64::from(parent.engine_transform.rotation.w) - half).abs() < FLOAT_TOLERANCE);
}

#[test]
fn a_pre_rotation_turns_before_the_rotation_and_the_mirror_flips_the_axis() {
    let file = read("scene_transforms");
    let child = model_named(&file, "Child");

    assert_eq!(Float3::new(-1.0, 2.0, 3.0), child.engine_transform.position);
    let eighth = std::f64::consts::PI / 8.0;
    assert!((f64::from(child.engine_transform.rotation.z) + eighth.sin()).abs() < FLOAT_TOLERANCE);
    assert!((f64::from(child.engine_transform.rotation.w) - eighth.cos()).abs() < FLOAT_TOLERANCE);
    assert!(!child.has_shear);
}

#[test]
fn a_spheric_rotation_order_is_refused_by_name() {
    let refused = ascii(
        "Model: 1, \"Model::Bone\", \"LimbNode\" {\n    Properties70:  {\n        P: \"RotationOrder\", \"enum\", \"\", \"\",6\n    }\n}\n",
        "",
    )
    .unwrap_err();

    assert!(matches!(&refused, Error::NotSupported(message) if message.contains("Spheric")));
}

#[test]
fn a_skin_names_each_cluster_joint_with_its_vertices_and_bind_matrices() {
    let file = read("blender_skinned");
    assert_eq!(1, file.skins.len());
    let skin: &FbxSkin = &file.skins[0];

    assert_eq!("Body", file.models[skin.mesh].name);
    let joints: Vec<&str> = skin
        .clusters
        .iter()
        .map(|cluster| file.models[cluster.joint].name.as_str())
        .collect();
    assert_eq!(vec!["Lower", "Upper"], joints);
    for cluster in &skin.clusters {
        assert_eq!(cluster.control_points.len(), cluster.weights.len());
        assert_eq!(16, cluster.transform_link.len());
    }
    assert_eq!(1, skin.bind_poses.len());
    assert!(skin.bind_poses[0]
        .entries
        .iter()
        .any(|entry| file.models[entry.model].name == "Lower"));
}

#[test]
fn a_material_keeps_its_properties_and_belongs_to_the_model_that_uses_it() {
    let file = read("blender_polygons");

    assert_eq!(1, file.models.len());
    let names: Vec<&str> = file.models[0]
        .materials
        .iter()
        .map(|index| file.materials[*index].name.as_str())
        .collect();
    assert_eq!(vec!["First", "Second"], names);
    assert!(file
        .materials
        .iter()
        .all(|material| material.shading_model == "Phong"));
    assert!(file.materials[0].properties.contains_key("DiffuseColor"));
}

#[test]
fn every_key_of_a_model_is_kept_at_its_time_in_the_mirrored_space() {
    let file = read("scene_animation");
    let conversion = file.convert_animation(&all_losses()).unwrap();

    assert_eq!("Wave", conversion.animation.name);
    assert_eq!(2.0f32, conversion.animation.global_duration);
    let scale = vector_track(&conversion, "Hand", &file, FbxAnimationProperty::Scale);
    assert_eq!(
        vec![
            Keyframe {
                time: 0.0,
                value: Float3::new(1.0, 1.0, 1.0)
            },
            Keyframe {
                time: 1.0,
                value: Float3::new(1.0, 2.0, 1.0)
            },
        ],
        scale.keyframes
    );
    let position = vector_track(
        &conversion,
        "Bone",
        &file,
        FbxAnimationProperty::Translation,
    );
    assert_eq!(
        Float3::new(-0.5, 3.0, -1.0),
        position.keyframes.last().unwrap().value
    );
}

#[test]
fn a_motion_the_keys_cannot_repeat_between_them_is_refused_unless_allowed() {
    let refused = converted("scene_animation", &FbxAnimationOptions::default()).unwrap_err();

    let Error::LossRefused(losses) = refused else {
        panic!("not a refused loss");
    };
    assert!(losses
        .iter()
        .any(|loss| loss.name == BETWEEN_KEY_MOTION && loss.count > 0));
    let allowed = converted("scene_animation", &all_losses()).unwrap();
    assert!(allowed
        .losses
        .iter()
        .any(|loss| loss.name == BETWEEN_KEY_MOTION));
}

#[test]
fn a_cubic_key_is_refused_by_name_and_plays_linear_when_allowed() {
    let refused = converted("scene_cubic_key", &FbxAnimationOptions::default()).unwrap_err();
    let allowed = converted("scene_cubic_key", &all_losses()).unwrap();

    let Error::LossRefused(losses) = refused else {
        panic!("not a refused loss");
    };
    assert_eq!(vec![ConversionLoss::new(CUBIC_TANGENTS, 2)], losses);
    let track = allowed.animation.tracks[0]
        .as_any()
        .downcast_ref::<CurveTrack<Float3>>()
        .unwrap();
    assert_eq!(KeyframeInterpolation::LINEAR, track.shared_interpolation);
    assert!(!allowed.warnings.is_empty());
}

#[test]
fn a_key_before_time_zero_is_refused_unless_the_shift_is_allowed() {
    assert!(matches!(
        converted("scene_negative_time", &FbxAnimationOptions::default()),
        Err(Error::LossRefused(_))
    ));
    let shifted = converted("scene_negative_time", &all_losses()).unwrap();

    let track = shifted.animation.tracks[0]
        .as_any()
        .downcast_ref::<CurveTrack<Float3>>()
        .unwrap();
    let times: Vec<f32> = track.keyframes.iter().map(|key| key.time).collect();
    assert_eq!(vec![0.0, 1.5], times);
}

#[test]
fn several_stacks_need_a_choice() {
    let file = read("scene_two_stacks");

    assert!(matches!(
        file.convert_animation(&FbxAnimationOptions::default()),
        Err(Error::InvalidArgument(_))
    ));
    let options = FbxAnimationOptions {
        stack_name: Some("Second".to_owned()),
        ..FbxAnimationOptions::default()
    };
    let second = file.convert_animation(&options).unwrap();
    let track = second.animation.tracks[0]
        .as_any()
        .downcast_ref::<CurveTrack<Float3>>()
        .unwrap();
    assert_eq!(
        Float3::new(-2.0, 0.0, 0.0),
        track.keyframes.last().unwrap().value
    );
}

#[test]
fn an_inherit_type_other_than_the_default_is_refused_by_name() {
    let refused = ascii(
        "Model: 1, \"Model::Bone\", \"LimbNode\" {\n    Properties70:  {\n        P: \"InheritType\", \"enum\", \"\", \"\",0\n    }\n}\n",
        "",
    )
    .unwrap_err();

    assert!(
        matches!(&refused, Error::NotSupported(message) if message.contains("fbx-inherit-type"))
    );
}

#[test]
fn a_model_with_rotation_off_is_refused_by_name() {
    let refused = ascii(
        "Model: 1, \"Model::Bone\", \"LimbNode\" {\n    Properties70:  {\n        P: \"RotationActive\", \"bool\", \"\", \"\",0\n    }\n}\n",
        "",
    )
    .unwrap_err();

    assert!(
        matches!(&refused, Error::NotSupported(message) if message.contains("fbx-rotation-inactive"))
    );
}

#[test]
fn a_stack_with_two_layers_is_refused_by_name() {
    let file = ascii(
        "AnimationStack: 10, \"AnimStack::Both\", \"\" {\n}\nAnimationLayer: 11, \"AnimLayer::One\", \"\" {\n}\nAnimationLayer: 12, \"AnimLayer::Two\", \"\" {\n}\n",
        "C: \"OO\", 11, 10\nC: \"OO\", 12, 10\n",
    )
    .unwrap();

    let refused = file
        .convert_animation(&FbxAnimationOptions::default())
        .unwrap_err();

    assert!(
        matches!(&refused, Error::NotSupported(message) if message.contains("fbx-animation-layers"))
    );
}

#[test]
fn a_file_without_a_stack_is_invalid_data() {
    let file = read("blender_skinned");

    assert!(matches!(
        file.convert_animation(&all_losses()),
        Err(Error::InvalidData(_))
    ));
}

#[test]
fn a_model_converts_to_its_mesh_by_the_mesh_conversion() {
    let file = read("blender_skinned");
    let body = model_named(&file, "Body");

    let conversion = file.convert_mesh(body, &FbxMeshOptions::default()).unwrap();

    assert!(!conversion.mesh.positions.is_empty());
}

fn number(json: &Json) -> f64 {
    let Json::Number(digits) = json else {
        panic!("not a number: {json:?}");
    };
    digits.parse().unwrap()
}

fn single_number(json: &Json) -> f64 {
    let Json::Number(digits) = json else {
        panic!("not a number: {json:?}");
    };
    f64::from(digits.parse::<f32>().unwrap())
}

fn numbers(json: &Json) -> Vec<f64> {
    let Json::Array(items) = json else {
        panic!("not an array: {json:?}");
    };
    items.iter().map(number).collect()
}

fn items(json: &Json) -> &[Json] {
    let Json::Array(items) = json else {
        panic!("not an array: {json:?}");
    };
    items
}

fn text(json: &Json) -> &str {
    json.as_str()
        .unwrap_or_else(|| panic!("not text: {json:?}"))
}

fn field<'json>(json: &'json Json, name: &str) -> &'json Json {
    json.get(name)
        .unwrap_or_else(|| panic!("no {name} in {json:?}"))
}

fn assert_close(actual: f64, expected: f64, tolerance: f64, what: &str) {
    assert!(
        (actual - expected).abs() <= tolerance,
        "{what}: {actual} against {expected}"
    );
}

fn assert_all_close(actual: &[f64], expected: &Json, tolerance: f64, what: &str) {
    let expected = if tolerance == FLOAT_TOLERANCE {
        match expected {
            Json::Array(items) => items.iter().map(single_number).collect(),
            other => vec![single_number(other)],
        }
    } else {
        numbers(expected)
    };
    assert_eq!(expected.len(), actual.len(), "{what} length");
    for (index, (actual, expected)) in actual.iter().zip(&expected).enumerate() {
        assert_close(*actual, *expected, tolerance, &format!("{what}[{index}]"));
    }
}

fn floats(values: &[f32]) -> Vec<f64> {
    values.iter().map(|value| f64::from(*value)).collect()
}

fn golden() -> Json {
    Json::parse(&std::fs::read(fixture("fbx/scene_reading.json")).unwrap()).unwrap()
}

fn assert_model(file: &FbxSceneFile, model: &FbxModel, expected: &Json) {
    let name = &model.name;
    assert_eq!(text(field(expected, "name")), name);
    assert_eq!(text(field(expected, "kind")), model.kind, "{name} kind");
    match field(expected, "parent") {
        Json::Null => assert!(model.parent.is_none(), "{name} parent"),
        parent => assert_eq!(text(parent), file.models[model.parent.unwrap()].name),
    }
    assert_all_close(
        &model.local_matrix,
        field(expected, "local"),
        DOUBLE_TOLERANCE,
        &format!("{name} local"),
    );
    assert_all_close(
        &model.geometric_matrix,
        field(expected, "geometric"),
        DOUBLE_TOLERANCE,
        &format!("{name} geometric"),
    );
    let engine = &model.engine_transform;
    let position = floats(&[engine.position.x, engine.position.y, engine.position.z]);
    assert_all_close(
        &position,
        field(expected, "position"),
        FLOAT_TOLERANCE,
        &format!("{name} position"),
    );
    let rotation = floats(&[
        engine.rotation.x,
        engine.rotation.y,
        engine.rotation.z,
        engine.rotation.w,
    ]);
    assert_all_close(
        &rotation,
        field(expected, "rotation"),
        FLOAT_TOLERANCE,
        &format!("{name} rotation"),
    );
    let scale = floats(&[engine.scale.x, engine.scale.y, engine.scale.z]);
    assert_all_close(
        &scale,
        field(expected, "scale"),
        FLOAT_TOLERANCE,
        &format!("{name} scale"),
    );
    assert_eq!(
        &Json::Bool(model.has_shear),
        field(expected, "hasShear"),
        "{name} shear"
    );
    match (field(expected, "geometry"), &model.geometry) {
        (Json::Null, None) => {}
        (geometry, Some(found)) => {
            assert_eq!(text(field(geometry, "name")), found.name);
            assert_eq!(
                number(field(geometry, "polygons")),
                found.polygon_count as f64
            );
        }
        _ => panic!("{name} geometry"),
    }
    let materials: Vec<&str> = model
        .materials
        .iter()
        .map(|index| file.materials[*index].name.as_str())
        .collect();
    let expected_materials: Vec<&str> = items(field(expected, "materials"))
        .iter()
        .map(text)
        .collect();
    assert_eq!(expected_materials, materials, "{name} materials");
}

fn assert_scene(name: &str, expected: &Json) {
    let file = read(name);
    let settings = field(expected, "settings");
    assert_eq!(
        number(field(settings, "upAxis")),
        f64::from(file.settings.up_axis)
    );
    assert_eq!(
        number(field(settings, "frontAxis")),
        f64::from(file.settings.front_axis)
    );
    assert_eq!(
        number(field(settings, "coordAxis")),
        f64::from(file.settings.coord_axis)
    );
    assert_eq!(
        number(field(settings, "unitScaleFactor")),
        file.settings.unit_scale_factor
    );
    assert_eq!(
        number(field(settings, "timeMode")),
        f64::from(file.settings.time_mode)
    );

    let models = items(field(expected, "models"));
    assert_eq!(models.len(), file.models.len(), "{name} model count");
    for (model, expected_model) in file.models.iter().zip(models) {
        assert_model(&file, model, expected_model);
    }
    let roots: Vec<&str> = file
        .roots
        .iter()
        .map(|index| file.models[*index].name.as_str())
        .collect();
    let expected_roots: Vec<&str> = items(field(expected, "roots")).iter().map(text).collect();
    assert_eq!(expected_roots, roots, "{name} roots");

    let materials = items(field(expected, "materials"));
    assert_eq!(
        materials.len(),
        file.materials.len(),
        "{name} material count"
    );
    for (material, expected_material) in file.materials.iter().zip(materials) {
        assert_eq!(text(field(expected_material, "name")), material.name);
        assert_eq!(
            text(field(expected_material, "shadingModel")),
            material.shading_model
        );
        let property_names: Vec<&str> = material.properties.keys().map(String::as_str).collect();
        let expected_names: Vec<&str> = items(field(expected_material, "propertyNames"))
            .iter()
            .map(text)
            .collect();
        assert_eq!(
            expected_names, property_names,
            "{} properties",
            material.name
        );
        let textures = items(field(expected_material, "textures"));
        assert_eq!(
            textures.len(),
            material.textures.len(),
            "{} textures",
            material.name
        );
        for (link, expected_link) in material.textures.iter().zip(textures) {
            assert_eq!(text(field(expected_link, "slot")), link.slot);
            assert_eq!(text(field(expected_link, "name")), link.texture.name);
            assert_eq!(
                text(field(expected_link, "fileName")),
                link.texture.file_name
            );
            assert_eq!(
                text(field(expected_link, "relativeFileName")),
                link.texture.relative_file_name
            );
        }
    }

    let skins = items(field(expected, "skins"));
    assert_eq!(skins.len(), file.skins.len(), "{name} skin count");
    for (skin, expected_skin) in file.skins.iter().zip(skins) {
        assert_eq!(
            text(field(expected_skin, "mesh")),
            file.models[skin.mesh].name
        );
        let clusters = items(field(expected_skin, "clusters"));
        assert_eq!(clusters.len(), skin.clusters.len());
        for (cluster, expected_cluster) in skin.clusters.iter().zip(clusters) {
            assert_eq!(
                text(field(expected_cluster, "joint")),
                file.models[cluster.joint].name
            );
            assert_all_close(
                &cluster.transform,
                field(expected_cluster, "transform"),
                DOUBLE_TOLERANCE,
                "cluster transform",
            );
            assert_all_close(
                &cluster.transform_link,
                field(expected_cluster, "transformLink"),
                DOUBLE_TOLERANCE,
                "cluster link",
            );
            let control_points: Vec<f64> = cluster
                .control_points
                .iter()
                .map(|point| f64::from(*point))
                .collect();
            assert_eq!(
                numbers(field(expected_cluster, "controlPoints")),
                control_points
            );
            assert_all_close(
                &cluster.weights,
                field(expected_cluster, "weights"),
                DOUBLE_TOLERANCE,
                "weights",
            );
        }
        let poses = items(field(expected_skin, "bindPoses"));
        assert_eq!(poses.len(), skin.bind_poses.len());
        for (pose, expected_pose) in skin.bind_poses.iter().zip(poses) {
            assert_eq!(text(field(expected_pose, "name")), pose.name);
            let entries = items(field(expected_pose, "entries"));
            assert_eq!(entries.len(), pose.entries.len());
            for (entry, expected_entry) in pose.entries.iter().zip(entries) {
                assert_eq!(
                    text(field(expected_entry, "model")),
                    file.models[entry.model].name
                );
                assert_all_close(
                    &entry.matrix,
                    field(expected_entry, "matrix"),
                    DOUBLE_TOLERANCE,
                    "pose matrix",
                );
            }
        }
    }

    let stacks = items(field(expected, "stacks"));
    assert_eq!(
        stacks.len(),
        file.animation_stacks.len(),
        "{name} stack count"
    );
    for (stack, expected_stack) in file.animation_stacks.iter().zip(stacks) {
        assert_eq!(text(field(expected_stack, "name")), stack.name);
        assert_eq!(
            number(field(expected_stack, "layers")),
            stack.layer_count as f64
        );
        assert_eq!(
            number(field(expected_stack, "curveNodes")),
            stack.curve_node_count as f64
        );
        assert_close(
            stack.local_start_seconds,
            number(field(expected_stack, "start")),
            DOUBLE_TOLERANCE,
            "stack start",
        );
        assert_close(
            stack.local_stop_seconds,
            number(field(expected_stack, "stop")),
            DOUBLE_TOLERANCE,
            "stack stop",
        );
    }
}

#[test]
fn the_scene_reading_matches_the_golden_file_every_language_is_held_to() {
    let golden = golden();
    let scenes = field(&golden, "scenes");
    for name in SCENE_FILES {
        assert_scene(name, field(scenes, name));
    }
}

fn assert_losses(actual: &[ConversionLoss], expected: &Json, what: &str) {
    let expected = items(expected);
    assert_eq!(expected.len(), actual.len(), "{what} loss count");
    for (loss, expected_loss) in actual.iter().zip(expected) {
        assert_eq!(text(field(expected_loss, "name")), loss.name, "{what}");
        assert_eq!(
            number(field(expected_loss, "count")),
            loss.count as f64,
            "{what} {}",
            loss.name
        );
    }
}

fn assert_track(
    conversion: &FbxAnimationConversion,
    file: &FbxSceneFile,
    track_index: usize,
    expected: &Json,
    what: &str,
) {
    let target = &conversion.targets[track_index];
    let track = conversion.animation.tracks[target.track_index].as_ref();
    assert_eq!(text(field(expected, "node")), track.node(), "{what} node");
    assert_eq!(
        text(field(expected, "property")),
        track.property(),
        "{what} property"
    );
    assert_eq!(
        text(field(expected, "target")),
        target.property.name(),
        "{what} target"
    );
    assert_eq!(
        text(field(expected, "model")),
        file.models[target.model].name,
        "{what} model"
    );
    let keys = items(field(expected, "keys"));
    let any = track.as_any();
    let (times, values, interpolations): (Vec<f32>, Vec<Vec<f64>>, Vec<String>) =
        if let Some(vectors) = any.downcast_ref::<CurveTrack<Float3>>() {
            (
                vectors.keyframes.iter().map(|key| key.time).collect(),
                vectors
                    .keyframes
                    .iter()
                    .map(|key| floats(&[key.value.x, key.value.y, key.value.z]))
                    .collect(),
                (0..vectors.keyframes.len())
                    .map(|index| vectors.interpolation_at(index).name())
                    .collect(),
            )
        } else if let Some(rotations) = any.downcast_ref::<CurveTrack<FloatQ>>() {
            (
                rotations.keyframes.iter().map(|key| key.time).collect(),
                rotations
                    .keyframes
                    .iter()
                    .map(|key| floats(&[key.value.x, key.value.y, key.value.z, key.value.w]))
                    .collect(),
                (0..rotations.keyframes.len())
                    .map(|index| rotations.interpolation_at(index).name())
                    .collect(),
            )
        } else {
            let scalars = any.downcast_ref::<CurveTrack<f32>>().unwrap();
            (
                scalars.keyframes.iter().map(|key| key.time).collect(),
                scalars
                    .keyframes
                    .iter()
                    .map(|key| vec![f64::from(key.value)])
                    .collect(),
                (0..scalars.keyframes.len())
                    .map(|index| scalars.interpolation_at(index).name())
                    .collect(),
            )
        };
    assert_eq!(keys.len(), times.len(), "{what} key count");
    let expected_interpolations: Vec<&str> = items(field(expected, "interpolations"))
        .iter()
        .map(text)
        .collect();
    assert_eq!(
        expected_interpolations, interpolations,
        "{what} interpolations"
    );
    for (index, expected_key) in keys.iter().enumerate() {
        assert_close(
            f64::from(times[index]),
            single_number(field(expected_key, "time")),
            FLOAT_TOLERANCE,
            &format!("{what} time {index}"),
        );
        assert_all_close(
            &values[index],
            field(expected_key, "value"),
            FLOAT_TOLERANCE,
            &format!("{what} value {index}"),
        );
    }
}

fn assert_animation_case(expected: &Json) {
    let name = text(field(expected, "file"));
    let label = text(field(expected, "case"));
    let what = format!("{name} {label}");
    let options = match label {
        "allowed" | "no stack" => all_losses(),
        "second" => FbxAnimationOptions {
            stack_name: Some("Second".to_owned()),
            ..FbxAnimationOptions::default()
        },
        "first by index" => FbxAnimationOptions {
            stack_index: Some(0),
            ..FbxAnimationOptions::default()
        },
        _ => FbxAnimationOptions::default(),
    };
    let file = read(name);
    let outcome = file.convert_animation(&options);
    if let Some(refusal) = expected.get("refused") {
        let error = outcome.unwrap_err();
        let category = match &error {
            Error::LossRefused(_) => "loss",
            Error::InvalidArgument(_) => "argument",
            Error::NotSupported(_) => "not-supported",
            Error::InvalidData(_) => "invalid-data",
            other => panic!("{what}: unexpected error {other}"),
        };
        assert_eq!(text(refusal), category, "{what}");
        if let Error::LossRefused(losses) = &error {
            assert_losses(losses, field(expected, "losses"), &what);
        }
        return;
    }
    let conversion = outcome.unwrap();
    assert_eq!(
        text(field(expected, "name")),
        conversion.animation.name,
        "{what} name"
    );
    assert_close(
        f64::from(conversion.animation.global_duration),
        single_number(field(expected, "duration")),
        FLOAT_TOLERANCE,
        &what,
    );
    let tracks = items(field(expected, "tracks"));
    assert_eq!(tracks.len(), conversion.targets.len(), "{what} track count");
    for (index, expected_track) in tracks.iter().enumerate() {
        assert_track(
            &conversion,
            &file,
            index,
            expected_track,
            &format!("{what} track {index}"),
        );
    }
    assert_losses(&conversion.losses, field(expected, "losses"), &what);
    assert_eq!(
        number(field(expected, "warningCount")),
        conversion.warnings.len() as f64,
        "{what} warnings"
    );
}

#[test]
fn the_animation_conversions_match_the_golden_file() {
    let golden = golden();
    let cases = items(field(&golden, "animations"));
    assert_eq!(11, cases.len());
    for case in cases {
        assert_animation_case(case);
    }
}

fn number_edge(operation: &str, path: &std::path::Path) -> Result<(), Error> {
    use resonite_assets::fbx::{to_animation, to_mesh};
    use resonite_assets::gltf::from_mesh;
    match operation {
        "gltf-export" => {
            let mesh = resonite_assets::meshes::meshx::read_file(path)?;
            let options = from_mesh::MeshGltfOptions {
                allowed_losses: from_mesh::LOSS_NAMES.map(String::from).into(),
                ..Default::default()
            };
            from_mesh::convert(&mesh, &options).map(drop)
        }
        "fbx-mesh" => {
            let options = FbxMeshOptions {
                allowed_losses: to_mesh::LOSS_NAMES.map(String::from).into(),
                ..Default::default()
            };
            to_mesh::convert_file(path, &options).map(drop)
        }
        _ => {
            let options = FbxAnimationOptions {
                allowed_losses: ANIMATION_LOSS_NAMES.map(String::from).into(),
                ..Default::default()
            };
            to_animation::convert(&FbxSceneFile::read_file(path)?, &options).map(drop)
        }
    }
}

#[test]
fn number_edges_that_no_command_reaches_are_refused() {
    let manifest = common::read_fixture("number_edges/geometry/library_cases.json");
    for case in items(Json::parse(&manifest).unwrap().get("cases").unwrap()) {
        let text = |value: &Json| value.as_str().unwrap().to_owned();
        let path = fixture("number_edges/geometry").join(text(case.get("input").unwrap()));
        let operation = text(case.get("operation").unwrap());
        let refusal = number_edge(&operation, &path)
            .expect_err(&operation)
            .to_string();
        for part in items(case.get("stderr").unwrap()) {
            assert!(refusal.contains(part.as_str().unwrap()), "{refusal}");
        }
    }
}
