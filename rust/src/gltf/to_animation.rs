use std::path::Path;

use crate::animations::{
    Animation, AnimationTrack, CurveTrack, Keyframe, KeyframeInterpolation, Tangents,
};
use crate::conversion::{ConversionLoss, LossLedger};
use crate::error::{invalid_argument, invalid_data, Result};
use crate::gltf::file::{optional_index, required_index, GltfFile};
use crate::gltf::to_mesh::target_names;
use crate::json::Json;
use crate::values::{Element, Float3, FloatQ};

pub const ROTATION_LINEAR_NLERP: &str = "rotation-linear-nlerp";
pub const ANIMATION_POINTER_CHANNELS: &str = "animation-pointer-channels";
pub const CHANNELS_WITHOUT_NODE: &str = "channels-without-node";
pub const LOSS_NAMES: [&str; 3] = [
    ANIMATION_POINTER_CHANNELS,
    CHANNELS_WITHOUT_NODE,
    ROTATION_LINEAR_NLERP,
];

pub const POSITION_PROPERTY: &str = "Position";
pub const ROTATION_PROPERTY: &str = "Rotation";
pub const SCALE_PROPERTY: &str = "Scale";
pub const BLEND_SHAPE_PROPERTY_PREFIX: &str = "BlendShape/";

/// Radians below which one segment's nlerp and slerp read the same in float32.
pub(crate) const NLERP_NOISE_RADIANS: f64 = 1e-6;
const NLERP_SAMPLES: u32 = 512;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GltfAnimationPath {
    Translation,
    Rotation,
    Scale,
    Weights,
}

impl GltfAnimationPath {
    pub fn name(self) -> &'static str {
        match self {
            Self::Translation => "translation",
            Self::Rotation => "rotation",
            Self::Scale => "scale",
            Self::Weights => "weights",
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct GltfAnimationOptions {
    pub animation_index: Option<usize>,
    pub animation_name: Option<String>,
    pub allowed_losses: Vec<String>,
    /// Adds slerp keys inside linear rotation segments so nlerp keeps the file's motion.
    pub subdivide_linear_rotations: bool,
}

/// What a track animates: the glTF node by index and name, and for morph weights the target it drives.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct GltfAnimationTarget {
    pub track_index: usize,
    pub node_index: usize,
    pub node_name: String,
    pub path: GltfAnimationPath,
    pub morph_target_index: Option<usize>,
    pub morph_target_name: Option<String>,
}

#[derive(Debug)]
pub struct GltfAnimationConversion {
    pub animation: Animation,
    pub targets: Vec<GltfAnimationTarget>,
    pub losses: Vec<ConversionLoss>,
    pub warnings: Vec<String>,
    /// The slerp keys `subdivide_linear_rotations` added inside linear rotation segments.
    pub added_rotation_keys: usize,
}

pub fn convert_file(
    path: impl AsRef<Path>,
    options: &GltfAnimationOptions,
) -> Result<GltfAnimationConversion> {
    convert(&GltfFile::read_file(path)?, options)
}

pub fn convert(file: &GltfFile, options: &GltfAnimationOptions) -> Result<GltfAnimationConversion> {
    let mut ledger = LossLedger::new(&LOSS_NAMES, &options.allowed_losses)?;
    let animation_index = select_animation(file, options)?;
    let description = file.item("animations", animation_index)?;
    let mut converter = Converter::new(file, options.subdivide_linear_rotations);
    converter.run(description, &mut ledger)?;
    let losses = ledger.require_allowed()?;
    if converter.tracks.is_empty() {
        return Err(invalid_data(format!(
            "Animation {animation_index} has no channel this conversion can hold."
        )));
    }
    let name = match name_of(description) {
        "" => format!("animations[{animation_index}]"),
        name => name.to_owned(),
    };
    let mut animation = Animation {
        name,
        ..Animation::default()
    };
    animation.tracks = std::mem::take(&mut converter.tracks);
    animation.global_duration = animation.max_track_duration();
    let warnings = warnings(file, animation_index, &converter);
    Ok(GltfAnimationConversion {
        animation,
        targets: converter.targets,
        losses,
        warnings,
        added_rotation_keys: converter.subdivision_keys,
    })
}

fn warnings(file: &GltfFile, animation_index: usize, converter: &Converter) -> Vec<String> {
    let mut warnings = Vec::new();
    if file.count("animations") > 1 {
        warnings.push(format!(
            "Animation {animation_index} is converted alone; the file has {}.",
            file.count("animations")
        ));
    }
    if converter.sign_flips > 0 {
        let subject = if converter.sign_flips == 1 {
            "rotation key has its sign flipped"
        } else {
            "rotation keys have their signs flipped"
        };
        warnings.push(format!(
            "{} {subject} to stay in the hemisphere of the key before, which is the same rotation and makes the engine's nlerp take the short way.",
            converter.sign_flips
        ));
    }
    if converter.equal_time_steps > 0 {
        let subject = if converter.equal_time_steps == 1 {
            "key shares its time"
        } else {
            "keys share their time"
        };
        warnings.push(format!(
            "{} {subject} with the key before; the file's order is kept.",
            converter.equal_time_steps
        ));
    }
    if converter.duplicate_tracks > 0 {
        let subject = if converter.duplicate_tracks == 1 {
            "track repeats a node and property"
        } else {
            "tracks repeat a node and property"
        };
        warnings.push(format!(
            "{} {subject} of an earlier track; both are kept, told apart by their node index.",
            converter.duplicate_tracks
        ));
    }
    if converter.subdivision_keys > 0 {
        let subject = if converter.subdivision_keys == 1 {
            "slerp key was"
        } else {
            "slerp keys were"
        };
        warnings.push(format!(
            "{} {subject} added inside linear rotation segments, so the engine's nlerp stays within a millionth of a radian of glTF's slerp.",
            converter.subdivision_keys
        ));
    }
    if converter.largest_nlerp_deviation_radians > 0.0 {
        warnings.push(format!(
            "Linear rotation keys play as nlerp in the engine and as slerp in glTF; the paths part by at most {} degrees.",
            format_degrees(converter.largest_nlerp_deviation_radians.to_degrees())
        ));
    }
    warnings
}

/// At most four decimals and no trailing zeros, as .NET's "0.####" writes them.
fn format_degrees(degrees: f64) -> String {
    let text = format!("{degrees:.4}");
    let trimmed = text.trim_end_matches('0').trim_end_matches('.');
    match trimmed {
        "" | "-0" => "0".to_owned(),
        other => other.to_owned(),
    }
}

fn name_of(element: &Json) -> &str {
    element.get("name").and_then(Json::as_str).unwrap_or("")
}

fn select_animation(file: &GltfFile, options: &GltfAnimationOptions) -> Result<usize> {
    let count = file.count("animations");
    if let Some(index) = options.animation_index {
        return if index < count {
            Ok(index)
        } else {
            Err(invalid_argument(format!(
                "Animation {index} does not exist; the file has {count}."
            )))
        };
    }
    let animations = file.items("animations");
    if let Some(name) = &options.animation_name {
        let matches: Vec<usize> = (0..count)
            .filter(|&candidate| name_of(&animations[candidate]) == name)
            .collect();
        return match matches.as_slice() {
            [only] => Ok(*only),
            _ => Err(invalid_argument(format!(
                "{} animations are named '{name}'.",
                matches.len()
            ))),
        };
    }
    match count {
        1 => Ok(0),
        0 => Err(invalid_data("The file has no animations.")),
        _ => {
            let listed = animations
                .iter()
                .enumerate()
                .map(|(candidate, animation)| format!("{candidate}: '{}'", name_of(animation)))
                .collect::<Vec<_>>()
                .join(", ");
            Err(invalid_argument(format!(
                "The file has {count} animations ({listed}); choose one by index or name."
            )))
        }
    }
}

fn dot(first: FloatQ, second: FloatQ) -> f32 {
    first.x * second.x + first.y * second.y + first.z * second.z + first.w * second.w
}

/// The most the nlerp path between two unit quaternions strays from slerp, as an angle.
pub fn nlerp_deviation_radians(start: FloatQ, end: FloatQ) -> f64 {
    nlerp_deviation_for_arc(half_arc(start, end))
}

/// The angle between two quaternions on the unit sphere, half the turn between the rotations they are.
fn half_arc(start: FloatQ, end: FloatQ) -> f64 {
    (f64::from(start.x) * f64::from(end.x)
        + f64::from(start.y) * f64::from(end.y)
        + f64::from(start.z) * f64::from(end.z)
        + f64::from(start.w) * f64::from(end.w))
    .abs()
    .min(1.0)
    .acos()
}

/// The fewest equal parts of a segment whose nlerp stays within the limit.
pub fn parts_within(arc: f64, limit_radians: f64) -> usize {
    let mut parts = 1usize;
    while nlerp_deviation_for_arc(arc / parts as f64) > limit_radians {
        parts += 1;
    }
    parts
}

/// glTF's spherical interpolation, in double, between keys already in one hemisphere.
pub fn slerp(start: FloatQ, end: FloatQ, arc: f64, along: f64) -> FloatQ {
    let sine = arc.sin();
    let start_weight = ((1.0 - along) * arc).sin() / sine;
    let end_weight = (along * arc).sin() / sine;
    let blend = |first: f32, second: f32| {
        (start_weight * f64::from(first) + end_weight * f64::from(second)) as f32
    };
    FloatQ::new(
        blend(start.x, end.x),
        blend(start.y, end.y),
        blend(start.z, end.z),
        blend(start.w, end.w),
    )
}

fn nlerp_deviation_for_arc(arc: f64) -> f64 {
    let mut largest = 0.0f64;
    for sample in 1..NLERP_SAMPLES {
        let fraction = f64::from(sample) / f64::from(NLERP_SAMPLES);
        let along = (fraction * arc.sin()).atan2((1.0 - fraction) + fraction * arc.cos());
        largest = largest.max((along - fraction * arc).abs());
    }
    2.0 * largest
}

/// A value an animation channel keys, with the step from a key to its Bezier control point.
trait Keyed: Element + Copy {
    fn control_point(value: Self, tangent: Self, scale: f32, sign: f32) -> Self;
}

impl Keyed for f32 {
    fn control_point(value: f32, tangent: f32, scale: f32, sign: f32) -> f32 {
        value + sign * tangent * scale
    }
}

impl Keyed for Float3 {
    fn control_point(value: Float3, tangent: Float3, scale: f32, sign: f32) -> Float3 {
        Float3::new(
            value.x + sign * tangent.x * scale,
            value.y + sign * tangent.y * scale,
            value.z + sign * tangent.z * scale,
        )
    }
}

impl Keyed for FloatQ {
    fn control_point(value: FloatQ, tangent: FloatQ, scale: f32, sign: f32) -> FloatQ {
        FloatQ::new(
            value.x + sign * tangent.x * scale,
            value.y + sign * tangent.y * scale,
            value.z + sign * tangent.z * scale,
            value.w + sign * tangent.w * scale,
        )
    }
}

struct Converter<'a> {
    file: &'a GltfFile,
    tracks: Vec<Box<dyn AnimationTrack>>,
    targets: Vec<GltfAnimationTarget>,
    sign_flips: usize,
    equal_time_steps: usize,
    duplicate_tracks: usize,
    largest_nlerp_deviation_radians: f64,
    subdivide_linear_rotations: bool,
    subdivision_keys: usize,
}

struct ChannelKeys<'a> {
    node: usize,
    node_name: &'a str,
    times: &'a [f32],
    output: &'a [f32],
    interpolation: KeyframeInterpolation,
    outputs_per_key: usize,
    channel_index: usize,
}

impl<'a> Converter<'a> {
    fn new(file: &'a GltfFile, subdivide_linear_rotations: bool) -> Self {
        Self {
            file,
            tracks: Vec::new(),
            targets: Vec::new(),
            sign_flips: 0,
            equal_time_steps: 0,
            duplicate_tracks: 0,
            largest_nlerp_deviation_radians: 0.0,
            subdivide_linear_rotations,
            subdivision_keys: 0,
        }
    }

    fn run(&mut self, animation: &Json, ledger: &mut LossLedger) -> Result<()> {
        let Some(Json::Array(channels)) = animation.get("channels") else {
            return Err(invalid_data("The animation has no channels."));
        };
        let Some(Json::Array(samplers)) = animation.get("samplers") else {
            return Err(invalid_data("The animation has no samplers."));
        };
        for (channel_index, channel) in channels.iter().enumerate() {
            self.add_channel(channel, samplers, channel_index, ledger)?;
        }
        Ok(())
    }

    fn add_channel(
        &mut self,
        channel: &Json,
        samplers: &[Json],
        channel_index: usize,
        ledger: &mut LossLedger,
    ) -> Result<()> {
        let target = channel
            .get("target")
            .ok_or_else(|| invalid_data(format!("Channel {channel_index} has no target.")))?;
        let path = target
            .get("path")
            .and_then(Json::as_str)
            .ok_or_else(|| invalid_data(format!("Channel {channel_index} has no path.")))?;
        if path == "pointer" {
            return ledger.add(ANIMATION_POINTER_CHANNELS, 1);
        }
        let Some(node) = optional_index(target, "node")? else {
            return ledger.add(CHANNELS_WITHOUT_NODE, 1);
        };
        let sampler = required_index(channel, "sampler")?;
        let Some(sampler_description) = samplers.get(sampler) else {
            return Err(invalid_data(format!(
                "Channel {channel_index} names sampler {sampler}; the animation has {}.",
                samplers.len()
            )));
        };
        let node_description = self.file.item("nodes", node)?;
        // Assimp names an unnamed node after its place in the file.
        let node_name = match name_of(node_description) {
            "" => format!("nodes[{node}]"),
            name => name.to_owned(),
        };
        let interpolation_name = sampler_description
            .get("interpolation")
            .and_then(Json::as_str)
            .unwrap_or("LINEAR");
        let interpolation = match interpolation_name {
            "LINEAR" => KeyframeInterpolation::LINEAR,
            "STEP" => KeyframeInterpolation::HOLD,
            "CUBICSPLINE" => KeyframeInterpolation::CUBIC_BEZIER,
            other => {
                return Err(invalid_data(format!(
                    "Channel {channel_index} has the interpolation '{other}'."
                )))
            }
        };
        let times = self
            .file
            .read_floats(required_index(sampler_description, "input")?)?;
        let output = self
            .file
            .read_floats(required_index(sampler_description, "output")?)?;
        self.check_times(&times, channel_index)?;
        let outputs_per_key = if interpolation == KeyframeInterpolation::CUBIC_BEZIER {
            3
        } else {
            1
        };
        if times.is_empty() {
            return Err(invalid_data(format!(
                "Channel {channel_index} has no keys."
            )));
        }
        if interpolation == KeyframeInterpolation::CUBIC_BEZIER && times.len() < 2 {
            return Err(invalid_data(format!(
                "Channel {channel_index} is a cubic spline of {} key; glTF needs at least two.",
                times.len()
            )));
        }
        let keys = ChannelKeys {
            node,
            node_name: &node_name,
            times: &times,
            output: &output,
            interpolation,
            outputs_per_key,
            channel_index,
        };
        match path {
            "translation" => self.add_vector(
                &keys,
                GltfAnimationPath::Translation,
                POSITION_PROPERTY,
                true,
            ),
            "scale" => self.add_vector(&keys, GltfAnimationPath::Scale, SCALE_PROPERTY, false),
            "rotation" => self.add_rotation(&keys, ledger),
            "weights" => self.add_weights(&keys, node_description),
            other => Err(invalid_data(format!(
                "Channel {channel_index} animates '{other}'."
            ))),
        }
    }

    fn check_times(&mut self, times: &[f32], channel_index: usize) -> Result<()> {
        for (index, &time) in times.iter().enumerate() {
            if !time.is_finite() || time < 0.0 {
                return Err(invalid_data(format!(
                    "Channel {channel_index} key {index} is at time {time}; glTF times are finite and not negative."
                )));
            }
            if index > 0 && time < times[index - 1] {
                return Err(invalid_data(format!(
                    "Channel {channel_index} key {index} is at time {time}, before the key ahead of it at {}.",
                    times[index - 1]
                )));
            }
            if index > 0 && time == times[index - 1] {
                self.equal_time_steps += 1;
            }
        }
        Ok(())
    }

    fn register(
        &mut self,
        mut track: Box<dyn AnimationTrack>,
        keys: &ChannelKeys,
        property: String,
        path: GltfAnimationPath,
        morph: Option<(usize, Option<String>)>,
    ) {
        if self
            .tracks
            .iter()
            .any(|existing| existing.node() == keys.node_name && existing.property() == property)
        {
            self.duplicate_tracks += 1;
        }
        track.set_address(keys.node_name.to_owned(), property);
        self.targets.push(GltfAnimationTarget {
            track_index: self.tracks.len(),
            node_index: keys.node,
            node_name: keys.node_name.to_owned(),
            path,
            morph_target_index: morph.as_ref().map(|(index, _)| *index),
            morph_target_name: morph.and_then(|(_, name)| name),
        });
        self.tracks.push(track);
    }

    fn add_vector(
        &mut self,
        keys: &ChannelKeys,
        path: GltfAnimationPath,
        property: &str,
        mirror: bool,
    ) -> Result<()> {
        require_output(keys, 3, "vec3")?;
        let track = build_track(keys, |slot| {
            let x = keys.output[slot * 3];
            Float3::new(
                if mirror { -x } else { x },
                keys.output[slot * 3 + 1],
                keys.output[slot * 3 + 2],
            )
        });
        self.register(Box::new(track), keys, property.to_owned(), path, None);
        Ok(())
    }

    fn add_rotation(&mut self, keys: &ChannelKeys, ledger: &mut LossLedger) -> Result<()> {
        require_output(keys, 4, "vec4")?;
        let mut track = build_track(keys, |slot| {
            FloatQ::new(
                keys.output[slot * 4],
                -keys.output[slot * 4 + 1],
                -keys.output[slot * 4 + 2],
                keys.output[slot * 4 + 3],
            )
        });
        if keys.interpolation == KeyframeInterpolation::LINEAR {
            self.continue_hemisphere(&mut track, ledger)?;
        }
        self.register(
            Box::new(track),
            keys,
            ROTATION_PROPERTY.to_owned(),
            GltfAnimationPath::Rotation,
            None,
        );
        Ok(())
    }

    /// A negative dot with the key before is the same rotation one sign over, so it is flipped.
    fn continue_hemisphere(
        &mut self,
        track: &mut CurveTrack<FloatQ>,
        ledger: &mut LossLedger,
    ) -> Result<()> {
        for index in 1..track.keyframes.len() {
            let previous = track.keyframes[index - 1].value;
            let current = track.keyframes[index].value;
            if dot(previous, current) < 0.0 {
                track.keyframes[index].value =
                    FloatQ::new(-current.x, -current.y, -current.z, -current.w);
                self.sign_flips += 1;
            }
        }
        if self.subdivide_linear_rotations {
            self.subdivide(track);
        }
        for index in 0..track.keyframes.len().saturating_sub(1) {
            let deviation = nlerp_deviation_radians(
                track.keyframes[index].value,
                track.keyframes[index + 1].value,
            );
            if deviation > NLERP_NOISE_RADIANS {
                ledger.add(ROTATION_LINEAR_NLERP, 1)?;
                self.largest_nlerp_deviation_radians =
                    self.largest_nlerp_deviation_radians.max(deviation);
            }
        }
        Ok(())
    }

    /// Each part gets half the noise limit, leaving room for float32 rounding of the written keys.
    fn subdivide(&mut self, track: &mut CurveTrack<FloatQ>) {
        let mut keys: Vec<Keyframe<FloatQ>> = Vec::with_capacity(track.keyframes.len());
        for index in 0..track.keyframes.len() {
            let (start, end) = match &track.keyframes[index..] {
                [start, end, ..] => (
                    Keyframe {
                        time: start.time,
                        value: start.value,
                    },
                    Keyframe {
                        time: end.time,
                        value: end.value,
                    },
                ),
                [last] => {
                    keys.push(Keyframe {
                        time: last.time,
                        value: last.value,
                    });
                    break;
                }
                [] => break,
            };
            keys.push(Keyframe {
                time: start.time,
                value: start.value,
            });
            let arc = half_arc(start.value, end.value);
            let parts = parts_within(arc, NLERP_NOISE_RADIANS / 2.0);
            // A segment of no duration has no in-between to play.
            if parts == 1 || end.time <= start.time {
                continue;
            }
            for part in 1..parts {
                let along = part as f64 / parts as f64;
                let time =
                    (f64::from(start.time) + f64::from(end.time - start.time) * along) as f32;
                if time <= keys[keys.len() - 1].time || time >= end.time {
                    continue;
                }
                keys.push(Keyframe {
                    time,
                    value: slerp(start.value, end.value, arc, along),
                });
                self.subdivision_keys += 1;
            }
        }
        track.keyframes = keys;
    }

    fn add_weights(&mut self, keys: &ChannelKeys, node_description: &Json) -> Result<()> {
        let per_key = keys.times.len() * keys.outputs_per_key;
        if keys.output.is_empty() || !keys.output.len().is_multiple_of(per_key) {
            return Err(invalid_data(format!(
                "Channel {} has {} weights for {} keys.",
                keys.channel_index,
                keys.output.len(),
                keys.times.len()
            )));
        }
        let target_count = keys.output.len() / per_key;
        let names = self.target_names(node_description, target_count, keys.channel_index)?;
        for target in 0..target_count {
            let track = build_track(keys, |slot| keys.output[slot * target_count + target]);
            let name = Some(names[target].clone()).filter(|name| !name.is_empty());
            self.register(
                Box::new(track),
                keys,
                format!("{BLEND_SHAPE_PROPERTY_PREFIX}{target}"),
                GltfAnimationPath::Weights,
                Some((target, name)),
            );
        }
        Ok(())
    }

    fn target_names(
        &self,
        node_description: &Json,
        target_count: usize,
        channel_index: usize,
    ) -> Result<Vec<String>> {
        let Some(mesh_index) = optional_index(node_description, "mesh")? else {
            return Err(invalid_data(format!(
                "Channel {channel_index} animates weights on a node without a mesh."
            )));
        };
        let mesh = self.file.item("meshes", mesh_index)?;
        let mesh_targets = match mesh.get("primitives") {
            Some(Json::Array(primitives)) => {
                match primitives.first().and_then(|first| first.get("targets")) {
                    Some(Json::Array(targets)) => targets.len(),
                    _ => 0,
                }
            }
            _ => 0,
        };
        if mesh_targets != target_count {
            return Err(invalid_data(format!(
                "Channel {channel_index} has {target_count} weights per key; the node's mesh has {mesh_targets} morph targets."
            )));
        }
        let declared = target_names(mesh);
        Ok((0..target_count)
            .map(|index| declared.get(index).cloned().unwrap_or_default())
            .collect())
    }
}

fn require_output(keys: &ChannelKeys, width: usize, kind: &str) -> Result<()> {
    let expected = keys.times.len() * keys.outputs_per_key * width;
    if keys.output.len() != expected {
        return Err(invalid_data(format!(
            "Channel {} has {} {kind} values for its keys and interpolation; it needs {}.",
            keys.channel_index,
            keys.output.len() / width,
            expected / width
        )));
    }
    Ok(())
}

/// Cubic keys hold in-tangent, value and out-tangent, which become the engine's Bezier control points.
fn build_track<T: Keyed + Default>(
    keys: &ChannelKeys,
    element: impl Fn(usize) -> T,
) -> CurveTrack<T> {
    let count = keys.times.len();
    let value_of =
        |key: usize| element(key * keys.outputs_per_key + usize::from(keys.outputs_per_key == 3));
    let mut track = CurveTrack::<T> {
        shared_interpolation: keys.interpolation,
        ..CurveTrack::default()
    };
    for (key, &time) in keys.times.iter().enumerate() {
        track.keyframes.push(Keyframe {
            time,
            value: value_of(key),
        });
    }
    if keys.interpolation != KeyframeInterpolation::CUBIC_BEZIER {
        return track;
    }
    let mut tangents = Vec::with_capacity(count);
    for key in 0..count {
        let value = value_of(key);
        let mut left = value;
        let mut right = value;
        if key > 0 {
            let scale = (keys.times[key] - keys.times[key - 1]) / 3.0;
            left = T::control_point(value, element(key * 3), scale, -1.0);
        }
        if key + 1 < count {
            let scale = (keys.times[key + 1] - keys.times[key]) / 3.0;
            right = T::control_point(value, element(key * 3 + 2), scale, 1.0);
        }
        tangents.push(Tangents { left, right });
    }
    track.tangents = Some(tangents);
    track
}
