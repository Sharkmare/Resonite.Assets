pub mod animj;
pub mod animx;

use std::any::Any;
use std::fmt::Debug;

use crate::binary::{ByteReader, ByteWriter};
use crate::error::{invalid_operation, not_supported, Result};
use crate::values::{Element, ElementType};

// The contents of an AnimX file: named tracks of engine values, each addressed by node and property.
#[derive(Debug)]
pub struct Animation {
    pub name: String,
    // AnimX defaults the global duration to float.MaxValue, which plays until the longest track ends.
    pub global_duration: f32,
    pub tracks: Vec<Box<dyn AnimationTrack>>,
}

impl Default for Animation {
    fn default() -> Self {
        Self {
            name: String::new(),
            global_duration: f32::MAX,
            tracks: Vec::new(),
        }
    }
}

impl Animation {
    pub fn max_track_duration(&self) -> f32 {
        self.tracks
            .iter()
            .map(|track| track.duration())
            .fold(None, |longest: Option<f32>, duration| {
                Some(longest.map_or(duration, |longest| longest.max(duration)))
            })
            .unwrap_or(0.0)
    }

    pub fn find_track(&self, node: &str, property: &str) -> Option<&dyn AnimationTrack> {
        self.tracks
            .iter()
            .find(|track| track.node() == node && track.property() == property)
            .map(|track| track.as_ref())
    }
}

// TrackType in Elements.Assets, where Bezier exists in the enum but AnimX.GetTrackType refuses it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum TrackKind {
    Raw = 0,
    Discrete = 1,
    Curve = 2,
    Bezier = 3,
}

impl TrackKind {
    pub const NAMES: [&'static str; 4] = ["Raw", "Discrete", "Curve", "Bezier"];

    pub fn name(self) -> &'static str {
        Self::NAMES[self as usize]
    }

    pub fn from_index(index: i64) -> Option<Self> {
        [Self::Raw, Self::Discrete, Self::Curve, Self::Bezier]
            .get(usize::try_from(index).ok()?)
            .copied()
    }
}

// The engine casts the stored byte to this enum, so an undefined value survives a round trip.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct KeyframeInterpolation(pub u8);

impl KeyframeInterpolation {
    pub const HOLD: Self = Self(0);
    pub const LINEAR: Self = Self(1);
    pub const TANGENT: Self = Self(2);
    pub const CUBIC_BEZIER: Self = Self(3);
    pub const NAMES: [&'static str; 4] = ["Hold", "Linear", "Tangent", "CubicBezier"];

    pub fn requires_tangents(self) -> Result<bool> {
        match self {
            Self::HOLD | Self::LINEAR => Ok(false),
            Self::TANGENT | Self::CUBIC_BEZIER => Ok(true),
            Self(other) => Err(not_supported(format!("Unknown interpolation {other}."))),
        }
    }

    // Enum.ToString: the member name, or the number when there is none.
    pub fn name(self) -> String {
        Self::NAMES
            .get(usize::from(self.0))
            .map_or_else(|| self.0.to_string(), |name| (*name).to_owned())
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Keyframe<T> {
    pub time: f32,
    pub value: T,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Tangents<T> {
    pub left: T,
    pub right: T,
}

pub trait AnimationTrack: Debug + Any {
    fn node(&self) -> &str;
    fn property(&self) -> &str;
    fn set_address(&mut self, node: String, property: String);
    fn kind(&self) -> TrackKind;
    fn element_type(&self) -> ElementType;
    fn frame_count(&self) -> usize;
    fn duration(&self) -> f32;
    fn write_frames(&self, output: &mut Vec<u8>) -> Result<()>;
    fn read_frames(&mut self, reader: &mut ByteReader, count: usize) -> Result<()>;
    fn as_any(&self) -> &dyn Any;
}

pub fn create_track(kind: TrackKind, element_type: ElementType) -> Result<Box<dyn AnimationTrack>> {
    crate::with_element_type!(element_type, T => match kind {
        TrackKind::Raw => Ok(Box::new(RawTrack::<T>::default()) as Box<dyn AnimationTrack>),
        TrackKind::Discrete => Ok(Box::new(DiscreteTrack::<T>::default()) as Box<dyn AnimationTrack>),
        TrackKind::Curve => Ok(Box::new(CurveTrack::<T>::default()) as Box<dyn AnimationTrack>),
        TrackKind::Bezier => Err(not_supported(format!("Track kind {} has no AnimX implementation.", kind.name()))),
    })
}

// The engine's order: at or past the last time it appends, else it inserts before an equal time.
fn insertion_index<T>(keyframes: &[Keyframe<T>], time: f32) -> usize {
    match keyframes.last() {
        None => 0,
        Some(last) if time >= last.time => keyframes.len(),
        Some(_) => keyframes
            .iter()
            .take_while(|keyframe| keyframe.time < time)
            .count(),
    }
}

fn require_non_negative(time: f32) -> Result<()> {
    if time < 0.0 {
        return Err(not_supported(format!("Keyframe time {time} is negative.")));
    }
    Ok(())
}

fn last_time<T>(keyframes: &[Keyframe<T>]) -> f32 {
    keyframes.last().map_or(0.0, |keyframe| keyframe.time)
}

macro_rules! track_identity {
    ($kind:expr) => {
        fn node(&self) -> &str {
            &self.node
        }

        fn property(&self) -> &str {
            &self.property
        }

        fn set_address(&mut self, node: String, property: String) {
            self.node = node;
            self.property = property;
        }

        fn kind(&self) -> TrackKind {
            $kind
        }

        fn element_type(&self) -> ElementType {
            T::ELEMENT_TYPE
        }

        fn as_any(&self) -> &dyn Any {
            self
        }
    };
}

// Frames sampled at a fixed interval from time zero.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct RawTrack<T> {
    pub node: String,
    pub property: String,
    pub interval: f32,
    pub frames: Vec<T>,
}

impl<T: Element> AnimationTrack for RawTrack<T> {
    track_identity!(TrackKind::Raw);

    fn frame_count(&self) -> usize {
        self.frames.len()
    }

    fn duration(&self) -> f32 {
        self.frames.len() as f32 * self.interval
    }

    fn write_frames(&self, output: &mut Vec<u8>) -> Result<()> {
        output.write_f32(self.interval);
        self.frames
            .iter()
            .try_for_each(|frame| frame.write_nullable(output))
    }

    fn read_frames(&mut self, reader: &mut ByteReader, count: usize) -> Result<()> {
        self.interval = reader.read_f32()?;
        self.frames = (0..count)
            .map(|_| T::read_nullable(reader))
            .collect::<Result<_>>()?;
        Ok(())
    }
}

// Values that hold from their keyframe until the next one.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct DiscreteTrack<T> {
    pub node: String,
    pub property: String,
    pub keyframes: Vec<Keyframe<T>>,
}

impl<T: Element> DiscreteTrack<T> {
    pub fn insert(&mut self, time: f32, value: T) -> Result<usize> {
        require_non_negative(time)?;
        let index = insertion_index(&self.keyframes, time);
        self.keyframes.insert(index, Keyframe { time, value });
        Ok(index)
    }
}

impl<T: Element> AnimationTrack for DiscreteTrack<T> {
    track_identity!(TrackKind::Discrete);

    fn frame_count(&self) -> usize {
        self.keyframes.len()
    }

    fn duration(&self) -> f32 {
        last_time(&self.keyframes)
    }

    fn write_frames(&self, output: &mut Vec<u8>) -> Result<()> {
        for keyframe in &self.keyframes {
            output.write_f32(keyframe.time);
            keyframe.value.write_nullable(output)?;
        }
        Ok(())
    }

    fn read_frames(&mut self, reader: &mut ByteReader, count: usize) -> Result<()> {
        self.keyframes = (0..count)
            .map(|_| {
                Ok(Keyframe {
                    time: reader.read_f32()?,
                    value: T::read_nullable(reader)?,
                })
            })
            .collect::<Result<_>>()?;
        Ok(())
    }
}

// Keyframes with an interpolation each, or one shared by all, and optional tangents.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct CurveTrack<T> {
    pub node: String,
    pub property: String,
    pub keyframes: Vec<Keyframe<T>>,
    pub shared_interpolation: KeyframeInterpolation,
    pub interpolations: Option<Vec<KeyframeInterpolation>>,
    pub tangents: Option<Vec<Tangents<T>>>,
}

const PER_KEYFRAME_INTERPOLATION_FLAG: u8 = 1;
const TANGENTS_FLAG: u8 = 2;

impl<T: Element> CurveTrack<T> {
    pub fn interpolation_at(&self, index: usize) -> KeyframeInterpolation {
        self.interpolations
            .as_ref()
            .map_or(self.shared_interpolation, |interpolations| {
                interpolations[index]
            })
    }

    // CurveAnimationTrack.InsertKeyFrame with its EnsureArrays (docs/formats/animx.md).
    pub fn insert(
        &mut self,
        time: f32,
        value: T,
        interpolation: KeyframeInterpolation,
        left_tangent: T,
        right_tangent: T,
    ) -> Result<usize> {
        require_non_negative(time)?;
        // An interpolation the enum does not name is kept, as AnimX stores the byte.
        let needs_tangents = matches!(
            interpolation,
            KeyframeInterpolation::TANGENT | KeyframeInterpolation::CUBIC_BEZIER
        );
        if needs_tangents && self.tangents.is_none() {
            self.tangents = Some(vec![Tangents::default(); self.keyframes.len()]);
        }
        if self.interpolations.is_none() && interpolation != self.shared_interpolation {
            if self.keyframes.is_empty() {
                self.shared_interpolation = interpolation;
            } else {
                self.interpolations = Some(vec![self.shared_interpolation; self.keyframes.len()]);
            }
        }

        let index = insertion_index(&self.keyframes, time);
        if let Some(interpolations) = &mut self.interpolations {
            interpolations.insert(index, interpolation);
        }
        if let Some(tangents) = &mut self.tangents {
            tangents.insert(
                index,
                Tangents {
                    left: left_tangent,
                    right: right_tangent,
                },
            );
        }
        self.keyframes.insert(index, Keyframe { time, value });
        Ok(index)
    }

    fn validate(&self) -> Result<()> {
        let keyframe_count = self.keyframes.len();
        if let Some(interpolations) = self
            .interpolations
            .as_ref()
            .filter(|list| list.len() != keyframe_count)
        {
            return Err(invalid_operation(format!(
                "Track {}.{} has {} interpolations for {keyframe_count} keyframes.",
                self.node,
                self.property,
                interpolations.len()
            )));
        }
        if let Some(tangents) = self
            .tangents
            .as_ref()
            .filter(|list| list.len() != keyframe_count)
        {
            return Err(invalid_operation(format!(
                "Track {}.{} has {} tangent pairs for {keyframe_count} keyframes.",
                self.node,
                self.property,
                tangents.len()
            )));
        }
        Ok(())
    }
}

impl<T: Element> AnimationTrack for CurveTrack<T> {
    track_identity!(TrackKind::Curve);

    fn frame_count(&self) -> usize {
        self.keyframes.len()
    }

    fn duration(&self) -> f32 {
        last_time(&self.keyframes)
    }

    fn write_frames(&self, output: &mut Vec<u8>) -> Result<()> {
        self.validate()?;
        let mut flags = 0;
        if self.interpolations.is_some() {
            flags |= PER_KEYFRAME_INTERPOLATION_FLAG;
        }
        if self.tangents.is_some() {
            flags |= TANGENTS_FLAG;
        }
        output.write_u8(flags);
        match &self.interpolations {
            None => output.write_u8(self.shared_interpolation.0),
            Some(interpolations) => interpolations
                .iter()
                .for_each(|interpolation| output.write_u8(interpolation.0)),
        }
        for keyframe in &self.keyframes {
            keyframe.value.write(output)?;
            output.write_f32(keyframe.time);
        }
        for tangents in self.tangents.iter().flatten() {
            tangents.left.write(output)?;
            tangents.right.write(output)?;
        }
        Ok(())
    }

    fn read_frames(&mut self, reader: &mut ByteReader, count: usize) -> Result<()> {
        let flags = reader.read_u8()?;
        if flags & PER_KEYFRAME_INTERPOLATION_FLAG != 0 {
            let interpolations = (0..count)
                .map(|_| Ok(KeyframeInterpolation(reader.read_u8()?)))
                .collect::<Result<_>>()?;
            self.interpolations = Some(interpolations);
        } else {
            self.shared_interpolation = KeyframeInterpolation(reader.read_u8()?);
        }
        self.keyframes = (0..count)
            .map(|_| {
                let value = T::read(reader)?;
                Ok(Keyframe {
                    time: reader.read_f32()?,
                    value,
                })
            })
            .collect::<Result<_>>()?;
        if flags & TANGENTS_FLAG != 0 {
            let tangents = (0..count)
                .map(|_| {
                    Ok(Tangents {
                        left: T::read(reader)?,
                        right: T::read(reader)?,
                    })
                })
                .collect::<Result<_>>()?;
            self.tangents = Some(tangents);
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::compression::AssetEncoding;
    use crate::values::Float3;

    #[test]
    fn nan_times_and_values_keep_their_bits() {
        let single = f32::from_bits;
        let raw = RawTrack::<f32> {
            node: "n".into(),
            property: "raw".into(),
            interval: single(0x7FC00001),
            frames: vec![0.5, single(0x7F800001), single(0xFFC00000)],
        };
        let mut discrete = DiscreteTrack::<Float3> {
            node: "n".into(),
            property: "discrete".into(),
            ..Default::default()
        };
        let first = Float3::new(single(0x7FA00000), -0.0, f32::INFINITY);
        discrete.insert(1.0, first).unwrap();
        discrete
            .insert(single(0x7FC00002), Float3::new(1.0, 2.0, 3.0))
            .unwrap();
        let mut curve = CurveTrack::<f64> {
            node: "n".into(),
            property: "curve".into(),
            ..Default::default()
        };
        let linear = KeyframeInterpolation::LINEAR;
        let signalling = f64::from_bits(0x7FF0000000000001);
        for (time, value) in [(1.0, signalling), (single(0x7FC00004), 2.0), (2.0, 3.0)] {
            curve.insert(time, value, linear, 0.0, 0.0).unwrap();
        }
        let built = Animation {
            name: "nan".into(),
            global_duration: single(0x7FC00003),
            tracks: vec![Box::new(raw), Box::new(discrete), Box::new(curve)],
        };
        let expected: &[u8] = include_bytes!("../../../fixtures/number_edges/containers/nan.animx");

        let written = animx::write(&built, AssetEncoding::Plain).unwrap();
        assert_eq!(expected, written);
        let read = animx::read(expected).unwrap();
        assert_eq!(expected, animx::write(&read, AssetEncoding::Plain).unwrap());
        assert_eq!(2.0, built.max_track_duration());
    }

    #[test]
    fn keyframes_insert_after_equal_times() {
        let mut track = DiscreteTrack::<i32>::default();
        track.insert(1.0, 10).unwrap();
        track.insert(1.0, 11).unwrap();
        assert_eq!(0, track.insert(0.5, 5).unwrap());
        assert_eq!(
            2,
            track
                .insert(0.75 + 0.25, 12)
                .map(|index| index - 1)
                .unwrap()
        );
        assert!(track.insert(-1.0, 0).is_err());
    }

    #[test]
    fn a_different_interpolation_switches_to_per_keyframe_lists() {
        let mut track = CurveTrack::<Float3>::default();
        let zero = Float3::default;
        track
            .insert(0.0, zero(), KeyframeInterpolation::LINEAR, zero(), zero())
            .unwrap();
        assert_eq!(KeyframeInterpolation::LINEAR, track.shared_interpolation);
        assert!(track.interpolations.is_none());
        track
            .insert(
                1.0,
                zero(),
                KeyframeInterpolation::TANGENT,
                zero(),
                Float3::new(1.0, 0.0, 0.0),
            )
            .unwrap();
        assert_eq!(
            Some(vec![
                KeyframeInterpolation::LINEAR,
                KeyframeInterpolation::TANGENT
            ]),
            track.interpolations
        );
        assert_eq!(2, track.tangents.as_ref().unwrap().len());
        track
            .insert(2.0, zero(), KeyframeInterpolation(9), zero(), zero())
            .unwrap();
        assert_eq!(KeyframeInterpolation(9), track.interpolation_at(2));
    }
}
