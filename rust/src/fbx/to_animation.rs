use std::collections::HashMap;

use crate::animations::{Animation, AnimationTrack, CurveTrack, Keyframe, KeyframeInterpolation};
use crate::conversion::{ConversionLoss, LossLedger};
use crate::error::{invalid_argument, invalid_data, invalid_operation, not_supported, Result};
use crate::fbx::document::{FbxNode, FbxProperty};
use crate::fbx::scene_file::{FbxEngineTransform, FbxModel, FbxSceneFile, FbxTransformProperties};
use crate::fbx::scene_reader::require_usable;
use crate::fbx::scene_reader::{node_id, properties_of, TICKS_PER_SECOND};
use crate::fbx::to_mesh::{as_integer, doubles, integers, kind, object_name, text_of, Scene};
use crate::fbx::transforms;
use crate::gltf::to_animation::{
    BLEND_SHAPE_PROPERTY_PREFIX, NLERP_NOISE_RADIANS, POSITION_PROPERTY, ROTATION_PROPERTY,
    SCALE_PROPERTY,
};
use crate::values::{Float3, FloatQ};

pub const CUBIC_TANGENTS: &str = "fbx-cubic-tangents";
pub const MIXED_INTERPOLATION: &str = "fbx-mixed-interpolation-in-one-track";
pub const BETWEEN_KEY_MOTION: &str = "fbx-between-key-motion-differs";
pub const SHEARED_KEYS: &str = "fbx-sheared-keys";
pub const NEGATIVE_KEY_TIMES: &str = "fbx-negative-key-times-shifted";
pub const UNSUPPORTED_CURVE_NODES: &str = "fbx-unsupported-animated-properties";

pub const ANIMATION_LOSS_NAMES: [&str; 6] = [
    BETWEEN_KEY_MOTION,
    CUBIC_TANGENTS,
    MIXED_INTERPOLATION,
    NEGATIVE_KEY_TIMES,
    SHEARED_KEYS,
    UNSUPPORTED_CURVE_NODES,
];

const CONSTANT_INTERPOLATION: i32 = 0x2;
const LINEAR_INTERPOLATION: i32 = 0x4;
const CUBIC_INTERPOLATION: i32 = 0x8;
const BETWEEN_KEY_SAMPLES: i64 = 16;
const VALUE_NOISE: f64 = 1e-5;
const BLEND_SHAPE_PERCENT_SCALE: f64 = 100.0;
const TRANSLATION_PROPERTY: &str = "Lcl Translation";
const ROTATION_CURVE_PROPERTY: &str = "Lcl Rotation";
const SCALING_PROPERTY: &str = "Lcl Scaling";
const BLEND_SHAPE_WEIGHT_PROPERTY: &str = "DeformPercent";

#[derive(Clone, Debug, Default)]
pub struct FbxAnimationOptions {
    pub stack_index: Option<usize>,
    pub stack_name: Option<String>,
    pub allowed_losses: Vec<String>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FbxAnimationProperty {
    Translation,
    Rotation,
    Scale,
    BlendShape,
}

impl FbxAnimationProperty {
    pub fn name(self) -> &'static str {
        match self {
            Self::Translation => "Translation",
            Self::Rotation => "Rotation",
            Self::Scale => "Scale",
            Self::BlendShape => "BlendShape",
        }
    }
}

/// What a track animates: a part of a model's local transform or a blendshape channel.
#[derive(Clone, Debug, PartialEq)]
pub struct FbxAnimationTarget {
    pub track_index: usize,
    /// Index into the file's model list.
    pub model: usize,
    pub property: FbxAnimationProperty,
    pub blend_shape_index: Option<i64>,
    pub blend_shape_name: Option<String>,
}

#[derive(Debug)]
pub struct FbxAnimationConversion {
    pub animation: Animation,
    pub targets: Vec<FbxAnimationTarget>,
    pub losses: Vec<ConversionLoss>,
    pub warnings: Vec<String>,
}

pub fn convert(
    file: &FbxSceneFile,
    options: &FbxAnimationOptions,
) -> Result<FbxAnimationConversion> {
    let ledger = LossLedger::new(&ANIMATION_LOSS_NAMES, &options.allowed_losses)?;
    Converter {
        file,
        scene: Scene::new(&file.document),
        ledger,
        tracks: Vec::new(),
        targets: Vec::new(),
        cubic_keys: 0,
    }
    .run(options)
}

struct Curve {
    ticks: Vec<i64>,
    values: Vec<f64>,
    interpolations: Vec<KeyframeInterpolation>,
}

type Components = [Option<Curve>; 3];

struct CurveNodeEntry<'document> {
    node: &'document FbxNode,
    id: i64,
    model: Option<usize>,
    property: String,
    channel: Option<&'document FbxNode>,
}

struct PropertyCurves<'curves> {
    property: String,
    defaults: [f64; 3],
    components: &'curves Components,
}

struct Converter<'file> {
    file: &'file FbxSceneFile,
    scene: Scene<'file>,
    ledger: LossLedger,
    tracks: Vec<Box<dyn AnimationTrack>>,
    targets: Vec<FbxAnimationTarget>,
    cubic_keys: usize,
}

impl<'file> Converter<'file> {
    fn connections(&self) -> &'file [FbxNode] {
        self.file
            .document
            .node("Connections")
            .map(|node| node.children.as_slice())
            .unwrap_or(&[])
    }

    fn run(mut self, options: &FbxAnimationOptions) -> Result<FbxAnimationConversion> {
        let stack = self.select_stack(options)?;
        let layers: Vec<&FbxNode> = self
            .scene
            .children(stack)
            .into_iter()
            .filter(|child| child.name == "AnimationLayer")
            .collect();
        if layers.len() != 1 {
            return Err(not_supported(format!(
                "fbx-animation-layers: stack '{}' has {} layers, and only one layer plays without a blend this format cannot hold.",
                object_name(stack),
                layers.len()
            )));
        }
        let mut entries = Vec::new();
        let mut unsupported = 0;
        for node in self
            .scene
            .children(layers[0])
            .into_iter()
            .filter(|child| child.name == "AnimationCurveNode")
        {
            let id = node_id(node)?;
            let (owner, property) = self.owner_of(id)?;
            let model = owner.and_then(|owner| {
                self.file
                    .models
                    .iter()
                    .position(|model| std::ptr::eq(&self.scene.objects[model.object_index], owner))
            });
            match (model, owner, property) {
                (
                    Some(model),
                    _,
                    Some(
                        property @ (TRANSLATION_PROPERTY
                        | ROTATION_CURVE_PROPERTY
                        | SCALING_PROPERTY),
                    ),
                ) => entries.push(CurveNodeEntry {
                    node,
                    id,
                    model: Some(model),
                    property: property.to_owned(),
                    channel: None,
                }),
                (_, Some(owner), Some(BLEND_SHAPE_WEIGHT_PROPERTY)) if owner.name == "Deformer" => {
                    entries.push(CurveNodeEntry {
                        node,
                        id,
                        model: None,
                        property: BLEND_SHAPE_WEIGHT_PROPERTY.to_owned(),
                        channel: Some(owner),
                    });
                }
                _ => unsupported += 1,
            }
        }
        self.ledger.add(UNSUPPORTED_CURVE_NODES, unsupported)?;

        let mut earliest = 0.0f64;
        let mut curves: HashMap<i64, Components> = HashMap::new();
        for entry in &entries {
            let components = if entry.property == BLEND_SHAPE_WEIGHT_PROPERTY {
                [
                    self.component(entry.id, "d|DeformPercent", false)?,
                    None,
                    None,
                ]
            } else {
                [
                    self.component(entry.id, "d|X", true)?,
                    self.component(entry.id, "d|Y", true)?,
                    self.component(entry.id, "d|Z", true)?,
                ]
            };
            for curve in components.iter().flatten() {
                if let Some(first) = curve.ticks.first() {
                    earliest = earliest.min(*first as f64 / TICKS_PER_SECOND);
                }
            }
            curves.insert(entry.id, components);
        }
        let mut shift = 0.0;
        if earliest < 0.0 {
            self.ledger.add(NEGATIVE_KEY_TIMES, 1)?;
            shift = -earliest;
        }

        let mut per_model: Vec<(usize, Vec<&CurveNodeEntry>)> = Vec::new();
        for entry in &entries {
            let Some(model) = entry.model else {
                let channel = entry.channel.expect("a blendshape entry has its channel");
                self.add_blend_shape(channel, &curves[&entry.id], shift)?;
                continue;
            };
            let position = match per_model.iter().position(|(known, _)| *known == model) {
                Some(position) => position,
                None => {
                    per_model.push((model, Vec::new()));
                    per_model.len() - 1
                }
            };
            let properties = &mut per_model[position].1;
            match properties
                .iter()
                .position(|known| known.property == entry.property)
            {
                Some(replaced) => properties[replaced] = entry,
                None => properties.push(entry),
            }
        }
        for (model, properties) in &per_model {
            self.add_model(*model, properties, &curves, shift)?;
        }
        if self.cubic_keys > 0 {
            self.ledger.add(CUBIC_TANGENTS, self.cubic_keys)?;
        }
        let losses = self.ledger.require_allowed()?;
        if self.tracks.is_empty() {
            return Err(invalid_data(format!(
                "Animation stack '{}' has no curve this conversion can hold.",
                object_name(stack)
            )));
        }
        let mut animation = Animation {
            name: object_name(stack),
            ..Animation::default()
        };
        animation.tracks = std::mem::take(&mut self.tracks);
        animation.global_duration = animation.max_track_duration();
        let mut warnings = Vec::new();
        if shift > 0.0 {
            warnings.push(format!(
                "Keys start at {} seconds; every time is moved later by {} so the first is 0, as the engine's import does.",
                format_seconds(-shift),
                format_seconds(shift)
            ));
        }
        if self.cubic_keys > 0 {
            let plural = if self.cubic_keys == 1 { "" } else { "s" };
            warnings.push(format!(
                "{} cubic key{plural} play as linear: the FBX tangent modes are not evaluated here.",
                self.cubic_keys
            ));
        }
        Ok(FbxAnimationConversion {
            animation,
            targets: self.targets,
            losses,
            warnings,
        })
    }

    fn select_stack(&self, options: &FbxAnimationOptions) -> Result<&'file FbxNode> {
        let stacks: Vec<&FbxNode> = self
            .scene
            .objects
            .iter()
            .filter(|node| node.name == "AnimationStack")
            .collect();
        if stacks.is_empty() {
            return Err(invalid_data("The file has no animation stack."));
        }
        if let Some(index) = options.stack_index {
            return stacks.get(index).copied().ok_or_else(|| {
                invalid_argument(format!(
                    "Stack {index} does not exist; the file has {}.",
                    stacks.len()
                ))
            });
        }
        if let Some(name) = &options.stack_name {
            let matches: Vec<&FbxNode> = stacks
                .iter()
                .copied()
                .filter(|stack| object_name(stack) == *name)
                .collect();
            return match matches.as_slice() {
                [only] => Ok(*only),
                _ => Err(invalid_argument(format!(
                    "{} animation stacks are named '{name}'.",
                    matches.len()
                ))),
            };
        }
        match stacks.as_slice() {
            [only] => Ok(*only),
            _ => Err(invalid_argument(format!(
                "The file has {} animation stacks ({}); choose one by index or name.",
                stacks.len(),
                stacks
                    .iter()
                    .map(|stack| format!("'{}'", object_name(stack)))
                    .collect::<Vec<_>>()
                    .join(", ")
            ))),
        }
    }

    // The object a curve node animates and the property of it, from the node's own OP connection.
    fn owner_of(&self, curve_node_id: i64) -> Result<(Option<&'file FbxNode>, Option<&'file str>)> {
        for connection in self.connections() {
            if connection.name != "C"
                || connection.properties.len() < 4
                || text_of(&connection.properties[0]) != Some("OP")
                || as_integer(&connection.properties[1]) != Some(curve_node_id)
            {
                continue;
            }
            let owner = as_integer(&connection.properties[2])
                .ok_or_else(|| invalid_data("A connection names no owner."))?;
            return Ok((self.scene.find(owner), text_of(&connection.properties[3])));
        }
        Ok((None, None))
    }

    fn component(
        &mut self,
        curve_node_id: i64,
        component: &str,
        transform: bool,
    ) -> Result<Option<Curve>> {
        for connection in self.connections() {
            if connection.name != "C"
                || connection.properties.len() < 4
                || text_of(&connection.properties[0]) != Some("OP")
                || as_integer(&connection.properties[2]) != Some(curve_node_id)
                || text_of(&connection.properties[3]) != Some(component)
            {
                continue;
            }
            let child = as_integer(&connection.properties[1])
                .ok_or_else(|| invalid_data("A connection names no curve."))?;
            if let Some(node) = self.scene.find(child) {
                if node.name == "AnimationCurve" {
                    return self.read_curve(node, transform).map(Some);
                }
            }
        }
        Ok(None)
    }

    fn read_curve(&mut self, node: &FbxNode, transform: bool) -> Result<Curve> {
        let ticks: Vec<i64> = match node
            .child("KeyTime")
            .and_then(|child| child.properties.first())
        {
            Some(FbxProperty::LongArray(listed)) => listed.clone(),
            Some(FbxProperty::IntArray(listed)) => {
                listed.iter().map(|tick| i64::from(*tick)).collect()
            }
            None => Vec::new(),
            Some(_) => return Err(invalid_data("KeyTime is not an integer array.")),
        };
        let values = doubles(node.child("KeyValueFloat"), "KeyValueFloat")?.unwrap_or_default();
        if ticks.len() != values.len() {
            return Err(invalid_data(format!(
                "Curve '{}' has {} times and {} values.",
                object_name(node),
                ticks.len(),
                values.len()
            )));
        }
        for (index, &value) in values.iter().enumerate().filter(|_| transform) {
            require_usable(
                &[value],
                &format!("Curve '{}' key {index}", object_name(node)),
            )?;
        }
        if ticks.windows(2).any(|pair| pair[1] < pair[0]) {
            return Err(invalid_data(format!(
                "Curve '{}' has key times that go backwards.",
                object_name(node)
            )));
        }
        let flags = integers(node.child("KeyAttrFlags"), "KeyAttrFlags")?.unwrap_or_default();
        let reference_counts =
            integers(node.child("KeyAttrRefCount"), "KeyAttrRefCount")?.unwrap_or_default();
        let mut interpolations = vec![KeyframeInterpolation::HOLD; ticks.len()];
        let mut key = 0;
        for (group, reference_count) in reference_counts.iter().enumerate() {
            if key >= ticks.len() {
                break;
            }
            let flag = flags.get(group).copied().unwrap_or(LINEAR_INTERPOLATION);
            let mut shared = 0;
            while shared < *reference_count && key < ticks.len() {
                interpolations[key] = self.interpolation_of(flag)?;
                shared += 1;
                key += 1;
            }
        }
        if key < ticks.len() {
            return Err(invalid_data(format!(
                "Curve '{}' describes the interpolation of {key} of its {} keys.",
                object_name(node),
                ticks.len()
            )));
        }
        Ok(Curve {
            ticks,
            values,
            interpolations,
        })
    }

    fn interpolation_of(&mut self, flag: i32) -> Result<KeyframeInterpolation> {
        if flag & CONSTANT_INTERPOLATION != 0 {
            return Ok(KeyframeInterpolation::HOLD);
        }
        if flag & LINEAR_INTERPOLATION != 0 {
            return Ok(KeyframeInterpolation::LINEAR);
        }
        if flag & CUBIC_INTERPOLATION != 0 {
            self.cubic_keys += 1;
            return Ok(KeyframeInterpolation::LINEAR);
        }
        Err(invalid_data(format!(
            "Key attribute flags 0x{flag:x} name no interpolation."
        )))
    }

    // Each key is the model's whole local transform at a key time of any of its curves.
    fn add_model(
        &mut self,
        model_index: usize,
        entries: &[&CurveNodeEntry],
        curves: &HashMap<i64, Components>,
        shift: f64,
    ) -> Result<()> {
        let file = self.file;
        let model = &file.models[model_index];
        let all: Vec<&Curve> = entries
            .iter()
            .flat_map(|entry| curves[&entry.id].iter().flatten())
            .collect();
        if all.iter().all(|curve| curve.ticks.is_empty()) {
            return Ok(());
        }
        let mut properties = Vec::new();
        for entry in entries {
            properties.push(PropertyCurves {
                property: entry.property.clone(),
                defaults: defaults_of(entry.node, model, &entry.property)?,
                components: &curves[&entry.id],
            });
        }
        let (ticks, interpolations, mixed) = union_of(&all);
        self.ledger.add(MIXED_INTERPOLATION, mixed)?;
        let mut keys = Vec::with_capacity(ticks.len());
        let mut sheared = 0;
        for tick in &ticks {
            let sampled = with_curves(
                &model.transform,
                sample(model, &properties, TRANSLATION_PROPERTY, *tick),
                sample(model, &properties, ROTATION_CURVE_PROPERTY, *tick),
                sample(model, &properties, SCALING_PROPERTY, *tick),
            );
            let (key, key_sheared) = engine_local(&sampled)?;
            if key_sheared {
                sheared += 1;
            }
            keys.push(key);
        }
        self.ledger.add(SHEARED_KEYS, sheared)?;
        continue_hemisphere(&mut keys);
        let times: Vec<f32> = ticks
            .iter()
            .map(|tick| (*tick as f64 / TICKS_PER_SECOND + shift) as f32)
            .collect();
        let rest = &model.transform;
        let coupled = [
            rest.rotation_offset,
            rest.rotation_pivot,
            rest.scaling_offset,
            rest.scaling_pivot,
        ]
        .iter()
        .any(|vector| vector.iter().any(|value| *value != 0.0));
        let has = |name: &str| properties.iter().any(|entry| entry.property == name);
        let rotation_animated = has(ROTATION_CURVE_PROPERTY);
        let scale_animated = has(SCALING_PROPERTY);
        if has(TRANSLATION_PROPERTY) || (coupled && (rotation_animated || scale_animated)) {
            let mut track = CurveTrack::<Float3> {
                node: model.name.clone(),
                property: POSITION_PROPERTY.to_owned(),
                ..CurveTrack::default()
            };
            for (time, key) in times.iter().zip(&keys) {
                track.keyframes.push(Keyframe {
                    time: *time,
                    value: key.position,
                });
            }
            share(&mut track, &interpolations);
            self.add_track(track, model_index, FbxAnimationProperty::Translation);
        }
        if rotation_animated {
            let mut track = CurveTrack::<FloatQ> {
                node: model.name.clone(),
                property: ROTATION_PROPERTY.to_owned(),
                ..CurveTrack::default()
            };
            for (time, key) in times.iter().zip(&keys) {
                track.keyframes.push(Keyframe {
                    time: *time,
                    value: key.rotation,
                });
            }
            share(&mut track, &interpolations);
            self.add_track(track, model_index, FbxAnimationProperty::Rotation);
        }
        if scale_animated {
            let mut track = CurveTrack::<Float3> {
                node: model.name.clone(),
                property: SCALE_PROPERTY.to_owned(),
                ..CurveTrack::default()
            };
            for (time, key) in times.iter().zip(&keys) {
                track.keyframes.push(Keyframe {
                    time: *time,
                    value: key.scale,
                });
            }
            share(&mut track, &interpolations);
            self.add_track(track, model_index, FbxAnimationProperty::Scale);
        }
        self.count_between_key_motion(model, &properties, &ticks, &interpolations, &keys)
    }

    fn add_track(
        &mut self,
        track: impl AnimationTrack,
        model: usize,
        property: FbxAnimationProperty,
    ) {
        self.targets.push(FbxAnimationTarget {
            track_index: self.tracks.len(),
            model,
            property,
            blend_shape_index: None,
            blend_shape_name: None,
        });
        self.tracks.push(Box::new(track));
    }

    // Euler and pivot curves can part from the engine's lerp and nlerp between two keys.
    fn count_between_key_motion(
        &mut self,
        model: &FbxModel,
        properties: &[PropertyCurves],
        ticks: &[i64],
        interpolations: &[KeyframeInterpolation],
        keys: &[FbxEngineTransform],
    ) -> Result<()> {
        let mut segments = 0;
        for index in 0..keys.len().saturating_sub(1) {
            if interpolations[index] != KeyframeInterpolation::LINEAR {
                continue;
            }
            let mut differs = false;
            let mut step = 1;
            while step < BETWEEN_KEY_SAMPLES && !differs {
                let along = step as f64 / BETWEEN_KEY_SAMPLES as f64;
                let blend = |property: &str| {
                    let from = sample(model, properties, property, ticks[index]);
                    let to = sample(model, properties, property, ticks[index + 1]);
                    [0, 1, 2].map(|axis| from[axis] + (to[axis] - from[axis]) * along)
                };
                let (truth, _) = engine_local(&with_curves(
                    &model.transform,
                    blend(TRANSLATION_PROPERTY),
                    blend(ROTATION_CURVE_PROPERTY),
                    blend(SCALING_PROPERTY),
                ))?;
                differs = plays_differently(keys[index], keys[index + 1], along, truth);
                step += 1;
            }
            if differs {
                segments += 1;
            }
        }
        self.ledger.add(BETWEEN_KEY_MOTION, segments)
    }

    fn add_blend_shape(
        &mut self,
        channel: &FbxNode,
        components: &Components,
        shift: f64,
    ) -> Result<()> {
        let Some(curve) = components[0]
            .as_ref()
            .filter(|curve| !curve.ticks.is_empty())
        else {
            return Ok(());
        };
        let same = |first: &FbxNode, second: &FbxNode| std::ptr::eq(first, second);
        let deformer = self.scene.objects.iter().find(|node| {
            node.name == "Deformer"
                && kind(node) == "BlendShape"
                && self
                    .scene
                    .children(node)
                    .into_iter()
                    .any(|child| same(child, channel))
        });
        let geometry = deformer.and_then(|deformer| {
            self.scene.objects.iter().find(|node| {
                node.name == "Geometry"
                    && self
                        .scene
                        .children(node)
                        .into_iter()
                        .any(|child| same(child, deformer))
            })
        });
        let (Some(deformer), Some(geometry)) = (deformer, geometry) else {
            return Err(invalid_data(format!(
                "Blendshape channel '{}' belongs to no mesh.",
                object_name(channel)
            )));
        };
        let geometry_id = node_id(geometry)?;
        let model_index = self
            .file
            .models
            .iter()
            .position(|candidate| {
                candidate
                    .geometry
                    .as_ref()
                    .is_some_and(|found| found.id == geometry_id)
            })
            .ok_or_else(|| invalid_operation("Sequence contains no matching element"))?;
        let index = self
            .scene
            .children_of_kind(deformer, "Deformer", "BlendShapeChannel")
            .iter()
            .position(|child| same(child, channel))
            .map_or(-1, |found| found as i64);
        let mut track = CurveTrack::<f32> {
            node: self.file.models[model_index].name.clone(),
            property: format!("{BLEND_SHAPE_PROPERTY_PREFIX}{index}"),
            ..CurveTrack::default()
        };
        for (tick, value) in curve.ticks.iter().zip(&curve.values) {
            track.keyframes.push(Keyframe {
                time: (*tick as f64 / TICKS_PER_SECOND + shift) as f32,
                value: (*value / BLEND_SHAPE_PERCENT_SCALE) as f32,
            });
        }
        share(&mut track, &curve.interpolations);
        self.targets.push(FbxAnimationTarget {
            track_index: self.tracks.len(),
            model: model_index,
            property: FbxAnimationProperty::BlendShape,
            blend_shape_index: Some(index),
            blend_shape_name: Some(object_name(channel)),
        });
        self.tracks.push(Box::new(track));
        Ok(())
    }
}

fn evaluate(curve: Option<&Curve>, tick: i64, fallback: f64) -> f64 {
    let Some(curve) = curve.filter(|curve| !curve.ticks.is_empty()) else {
        return fallback;
    };
    let lower_bound = curve.ticks.partition_point(|candidate| *candidate < tick);
    if curve.ticks.get(lower_bound) == Some(&tick) {
        let last_equal = curve.ticks.partition_point(|candidate| *candidate <= tick) - 1;
        return curve.values[last_equal];
    }
    let upper = lower_bound;
    if upper == 0 {
        return curve.values[0];
    }
    if upper == curve.ticks.len() {
        return curve.values[upper - 1];
    }
    let lower = upper - 1;
    if curve.interpolations[lower] == KeyframeInterpolation::HOLD {
        return curve.values[lower];
    }
    let along =
        (tick - curve.ticks[lower]) as f64 / (curve.ticks[upper] - curve.ticks[lower]) as f64;
    curve.values[lower] + (curve.values[upper] - curve.values[lower]) * along
}

fn interpolation_after(curve: &Curve, tick: i64) -> KeyframeInterpolation {
    let lower_bound = curve.ticks.partition_point(|candidate| *candidate < tick);
    let position = if curve.ticks.get(lower_bound) == Some(&tick) {
        curve.ticks.partition_point(|candidate| *candidate <= tick) - 1
    } else {
        lower_bound.saturating_sub(1)
    };
    curve.interpolations[position]
}

fn union_of(curves: &[&Curve]) -> (Vec<i64>, Vec<KeyframeInterpolation>, usize) {
    let mut ticks: Vec<i64> = curves
        .iter()
        .flat_map(|curve| curve.ticks.iter().copied())
        .collect();
    ticks.sort_unstable();
    ticks.dedup();
    let mut interpolations = Vec::with_capacity(ticks.len());
    let mut mixed = 0;
    for (index, tick) in ticks.iter().enumerate() {
        let used: Vec<KeyframeInterpolation> = curves
            .iter()
            .filter(|curve| !curve.ticks.is_empty())
            .map(|curve| interpolation_after(curve, *tick))
            .collect();
        interpolations.push(
            used.first()
                .copied()
                .unwrap_or(KeyframeInterpolation::LINEAR),
        );
        if index + 1 < ticks.len() && used.iter().any(|candidate| *candidate != used[0]) {
            mixed += 1;
        }
    }
    (ticks, interpolations, mixed)
}

fn static_value(model: &FbxModel, property: &str) -> [f64; 3] {
    match property {
        TRANSLATION_PROPERTY => model.transform.translation,
        ROTATION_CURVE_PROPERTY => model.transform.rotation,
        _ => model.transform.scaling,
    }
}

fn defaults_of(curve_node: &FbxNode, model: &FbxModel, property: &str) -> Result<[f64; 3]> {
    let own = properties_of(curve_node);
    let fallback = static_value(model, property);
    let mut defaults = fallback;
    for (axis, name) in ["d|X", "d|Y", "d|Z"].iter().enumerate() {
        if let Some(value) = own.get(*name) {
            defaults[axis] = value.number(0)?;
        }
    }
    require_usable(
        &defaults,
        &format!("The '{property}' default of model '{}'", model.name),
    )?;
    Ok(defaults)
}

fn sample(model: &FbxModel, properties: &[PropertyCurves], property: &str, tick: i64) -> [f64; 3] {
    match properties.iter().find(|entry| entry.property == property) {
        None => static_value(model, property),
        Some(entry) => [0, 1, 2]
            .map(|axis| evaluate(entry.components[axis].as_ref(), tick, entry.defaults[axis])),
    }
}

fn with_curves(
    transform: &FbxTransformProperties,
    translation: [f64; 3],
    rotation: [f64; 3],
    scaling: [f64; 3],
) -> FbxTransformProperties {
    FbxTransformProperties {
        translation,
        rotation,
        scaling,
        ..transform.clone()
    }
}

fn engine_local(transform: &FbxTransformProperties) -> Result<(FbxEngineTransform, bool)> {
    transforms::narrowed_to_engine(&transforms::local(transform)?)
}

fn share<T>(track: &mut CurveTrack<T>, interpolations: &[KeyframeInterpolation]) {
    let Some(first) = interpolations.first() else {
        return;
    };
    track.shared_interpolation = *first;
    if interpolations.iter().any(|candidate| candidate != first) {
        track.interpolations = Some(interpolations.to_vec());
    }
}

fn continue_hemisphere(keys: &mut [FbxEngineTransform]) {
    for index in 1..keys.len() {
        let (before, now) = (keys[index - 1].rotation, keys[index].rotation);
        if before.x * now.x + before.y * now.y + before.z * now.z + before.w * now.w < 0.0 {
            keys[index].rotation = FloatQ::new(-now.x, -now.y, -now.z, -now.w);
        }
    }
}

fn blend_float(from: f32, to: f32, along: f64) -> f64 {
    f64::from(from) + f64::from(to - from) * along
}

fn plays_differently(
    from: FbxEngineTransform,
    to: FbxEngineTransform,
    along: f64,
    truth: FbxEngineTransform,
) -> bool {
    let differs = |played: f64, expected: f32| {
        let expected = f64::from(expected);
        (played - expected).abs() > VALUE_NOISE * (1.0 + expected.abs())
    };
    let position_differs = differs(
        blend_float(from.position.x, to.position.x, along),
        truth.position.x,
    ) || differs(
        blend_float(from.position.y, to.position.y, along),
        truth.position.y,
    ) || differs(
        blend_float(from.position.z, to.position.z, along),
        truth.position.z,
    );
    let scale_differs = differs(blend_float(from.scale.x, to.scale.x, along), truth.scale.x)
        || differs(blend_float(from.scale.y, to.scale.y, along), truth.scale.y)
        || differs(blend_float(from.scale.z, to.scale.z, along), truth.scale.z);
    if position_differs || scale_differs {
        return true;
    }
    let (start, end) = (from.rotation, to.rotation);
    let sign = if start.x * end.x + start.y * end.y + start.z * end.z + start.w * end.w < 0.0 {
        -1.0
    } else {
        1.0
    };
    let signed = |component: f32| (sign * f64::from(component)) as f32;
    let blend_x = blend_float(start.x, signed(end.x), along);
    let blend_y = blend_float(start.y, signed(end.y), along);
    let blend_z = blend_float(start.z, signed(end.z), along);
    let blend_w = blend_float(start.w, signed(end.w), along);
    let norm =
        (blend_x * blend_x + blend_y * blend_y + blend_z * blend_z + blend_w * blend_w).sqrt();
    let expected = truth.rotation;
    let cosine = ((blend_x * f64::from(expected.x)
        + blend_y * f64::from(expected.y)
        + blend_z * f64::from(expected.z)
        + blend_w * f64::from(expected.w))
        / norm)
        .abs()
        .min(1.0);
    2.0 * cosine.acos() > NLERP_NOISE_RADIANS * 10.0
}

/// At most six decimals and no trailing zeros, as .NET's "0.######" writes them.
fn format_seconds(seconds: f64) -> String {
    let text = format!("{seconds:.6}");
    let trimmed = text.trim_end_matches('0').trim_end_matches('.');
    match trimmed {
        "" | "-0" => "0".to_owned(),
        other => other.to_owned(),
    }
}
