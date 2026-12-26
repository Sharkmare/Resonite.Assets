use crate::animations::{
    Animation, AnimationTrack, CurveTrack, DiscreteTrack, KeyframeInterpolation, RawTrack,
    TrackKind,
};
use crate::binary::parse_enum_name;
use crate::error::{invalid_data, not_supported, Result};
use crate::json::Json;
use crate::values::{Element, ElementType};

// Elements.Assets.AnimJImporter reads the track properties in this fixed order.
const TRACK_PROPERTIES: [&str; 3] = ["trackType", "valueType", "data"];

pub fn parse(utf8_json: &[u8]) -> Result<Animation> {
    let root = Json::parse(utf8_json)?;
    require_object(&root)?;
    let mut animation = Animation {
        name: root
            .get("name")
            .and_then(Json::as_str)
            .unwrap_or_default()
            .to_owned(),
        global_duration: root
            .get("globalDuration")
            .map(f32::from_json)
            .transpose()
            .map_err(|error| error.within("globalDuration"))?
            .unwrap_or(0.0),
        tracks: Vec::new(),
    };

    let mut longest_track = 0f32;
    if let Some(Json::Array(tracks)) = root.get("tracks") {
        for track_json in tracks {
            let (kind, element_type, data) = read_track_envelope(track_json)?;
            let index = animation.tracks.len();
            let (track, track_duration) =
                crate::with_element_type!(element_type, T => read_track::<T>(index, kind, data))?;
            animation.tracks.push(track);
            longest_track = longest_track.max(track_duration);
        }
    }
    if animation.global_duration == 0.0 {
        animation.global_duration = longest_track;
    }
    Ok(animation)
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<Animation> {
    parse(&std::fs::read(path)?)
}

pub fn to_json(animation: &Animation) -> Result<Json> {
    let tracks = animation
        .tracks
        .iter()
        .enumerate()
        .map(|(index, track)| crate::with_element_type!(track.element_type(), T => write_track::<T>(index, track.as_ref())))
        .collect::<Result<Vec<_>>>()?;
    Ok(Json::Object(vec![
        ("name".into(), Json::string(animation.name.as_str())),
        (
            "globalDuration".into(),
            animation
                .global_duration
                .to_json()
                .map_err(|error| error.within("globalDuration"))?,
        ),
        ("tracks".into(), Json::Array(tracks)),
    ]))
}

pub fn write(animation: &Animation, indented: bool) -> Result<Vec<u8>> {
    Ok(to_json(animation)?.to_text(indented).into_bytes())
}

pub fn write_file(path: impl AsRef<std::path::Path>, animation: &Animation) -> Result<()> {
    std::fs::write(path, write(animation, true)?)?;
    Ok(())
}

fn require_object(json: &Json) -> Result<()> {
    match json {
        Json::Object(_) => Ok(()),
        other => Err(invalid_data(format!(
            "Expected a JSON object, found {}.",
            other.kind_name()
        ))),
    }
}

fn require_string<'a>(json: &'a Json, what: &str) -> Result<Option<&'a str>> {
    match json {
        Json::String(text) => Ok(Some(text)),
        Json::Null => Ok(None),
        other => Err(invalid_data(format!(
            "{what} must be a string, found {}.",
            other.kind_name()
        ))),
    }
}

fn read_track_envelope(track: &Json) -> Result<(TrackKind, ElementType, &Json)> {
    let Json::Object(properties) = track else {
        return Err(invalid_data(format!(
            "An AnimJ track is an object, found {}.",
            track.kind_name()
        )));
    };
    for (index, expected) in TRACK_PROPERTIES.iter().enumerate() {
        if properties
            .get(index)
            .is_none_or(|(name, _)| name != expected)
        {
            return Err(invalid_data(format!(
                "An AnimJ track must list trackType, valueType and data in that order; property {} is not '{expected}'.",
                index + 1
            )));
        }
    }
    if let Some((extra, _)) = properties.get(TRACK_PROPERTIES.len()) {
        return Err(invalid_data(format!(
            "An AnimJ track ends after data; found '{extra}'."
        )));
    }

    // Enum.Parse in AnimationTrackConverter is case sensitive and also takes the numeric value.
    let kind_name = require_string(&properties[0].1, "trackType")?.unwrap_or_default();
    let kind = parse_enum_name(kind_name, &TrackKind::NAMES, false)
        .and_then(TrackKind::from_index)
        .ok_or_else(|| invalid_data(format!("'{kind_name}' is not a track type.")))?;
    if kind == TrackKind::Bezier {
        return Err(not_supported("AnimJ has no Bezier track data."));
    }
    let element_type = ElementType::from_engine_name(
        require_string(&properties[1].1, "valueType")?.unwrap_or_default(),
    )?;
    Ok((kind, element_type, &properties[2].1))
}

fn read_track<T: Element>(
    track_index: usize,
    kind: TrackKind,
    data: &Json,
) -> Result<(Box<dyn AnimationTrack>, f32)> {
    require_object(data)?;
    let text_member = |name: &str| -> Result<String> {
        Ok(data
            .get(name)
            .map(|json| require_string(json, name))
            .transpose()?
            .flatten()
            .unwrap_or_default()
            .to_owned())
    };
    let node = text_member("node")?;
    let property = text_member("property")?;
    let keyframes: &[Json] = match data.get("keyframes") {
        None => &[],
        Some(Json::Array(items)) => items,
        Some(other) => {
            return Err(invalid_data(format!(
                "keyframes must be an array, found {}.",
                other.kind_name()
            )))
        }
    };

    let here = format!("track {track_index} ({node}.{property})");
    match kind {
        TrackKind::Raw => {
            let interval = data
                .get("interval")
                .map(f32::from_json)
                .transpose()
                .map_err(|error| error.within(format!("{here}, interval")))?
                .unwrap_or(0.0);
            let frames = keyframes
                .iter()
                .enumerate()
                .map(|(index, frame)| {
                    T::from_json(frame)
                        .map_err(|error| error.within(format!("{here}, keyframe {index}, value")))
                })
                .collect::<Result<Vec<_>>>()?;
            // RawAnimationTrackData.AddTo reports its interval as the track's duration.
            Ok((
                Box::new(RawTrack {
                    node,
                    property,
                    interval,
                    frames,
                }),
                interval,
            ))
        }
        TrackKind::Discrete => {
            let mut track = DiscreteTrack::<T> {
                node,
                property,
                ..DiscreteTrack::default()
            };
            for (index, keyframe) in keyframes.iter().enumerate() {
                require_object(keyframe)?;
                let at = format!("{here}, keyframe {index}");
                let time = time_of(keyframe, &at)?;
                track
                    .insert(time, value_of(keyframe, &at, "value")?)
                    .map_err(|error| error.within(format!("{at}, time")))?;
            }
            let duration = track.duration();
            Ok((Box::new(track), duration))
        }
        _ => {
            let mut track = CurveTrack::<T> {
                node,
                property,
                ..CurveTrack::default()
            };
            for (index, keyframe) in keyframes.iter().enumerate() {
                require_object(keyframe)?;
                let at = format!("{here}, keyframe {index}");
                let time = time_of(keyframe, &at)?;
                let value = value_of(keyframe, &at, "value")?;
                let interpolation = interpolation_of(keyframe)
                    .map_err(|error| error.within(format!("{at}, interpolation")))?;
                track
                    .insert(
                        time,
                        value,
                        interpolation,
                        value_of(keyframe, &at, "leftTangent")?,
                        value_of(keyframe, &at, "rightTangent")?,
                    )
                    .map_err(|error| error.within(format!("{at}, time")))?;
            }
            let duration = track.duration();
            Ok((Box::new(track), duration))
        }
    }
}

fn time_of(keyframe: &Json, at: &str) -> Result<f32> {
    Ok(keyframe
        .get("time")
        .map(f32::from_json)
        .transpose()
        .map_err(|error| error.within(format!("{at}, time")))?
        .unwrap_or(0.0))
}

fn value_of<T: Element>(keyframe: &Json, at: &str, name: &str) -> Result<T> {
    match keyframe.get(name) {
        None | Some(Json::Null) => Ok(T::default()),
        Some(value) => T::from_json(value).map_err(|error| error.within(format!("{at}, {name}"))),
    }
}

// Read as JsonStringEnumConverter reads it: a name in any case, or the number.
fn interpolation_of(keyframe: &Json) -> Result<KeyframeInterpolation> {
    let Some(interpolation) = keyframe.get("interpolation") else {
        return Ok(KeyframeInterpolation::HOLD);
    };
    if let Json::Number(_) = interpolation {
        return Ok(KeyframeInterpolation(u8::from_json(interpolation)?));
    }
    let name = require_string(interpolation, "interpolation")?.unwrap_or_default();
    parse_enum_name(name, &KeyframeInterpolation::NAMES, true)
        .and_then(|value| u8::try_from(value).ok())
        .map(KeyframeInterpolation)
        .ok_or_else(|| invalid_data(format!("'{name}' is not a keyframe interpolation.")))
}

fn write_track<T: Element>(track_index: usize, track: &dyn AnimationTrack) -> Result<Json> {
    if !T::HAS_JSON_FORM {
        return Err(not_supported(format!(
            "Track {}.{} holds {}, which AnimJ cannot carry.",
            track.node(),
            track.property(),
            track.element_type().engine_name()
        )));
    }
    let mut data = vec![
        ("node".to_owned(), Json::string(track.node())),
        ("property".to_owned(), Json::string(track.property())),
    ];
    let here = format!(
        "track {track_index} ({}.{})",
        track.node(),
        track.property()
    );
    let any = track.as_any();
    let keyframes = if let Some(raw) = any.downcast_ref::<RawTrack<T>>() {
        data.push((
            "interval".into(),
            raw.interval
                .to_json()
                .map_err(|error| error.within(format!("{here}, interval")))?,
        ));
        raw.frames
            .iter()
            .enumerate()
            .map(|(index, frame)| {
                frame
                    .to_json()
                    .map_err(|error| error.within(format!("{here}, keyframe {index}, value")))
            })
            .collect::<Result<Vec<_>>>()?
    } else if let Some(discrete) = any.downcast_ref::<DiscreteTrack<T>>() {
        let keyframe_json = |(index, keyframe): (usize, &crate::animations::Keyframe<T>)| {
            let at = format!("{here}, keyframe {index}");
            Ok(Json::Object(vec![
                (
                    "time".into(),
                    keyframe
                        .time
                        .to_json()
                        .map_err(|error| error.within(format!("{at}, time")))?,
                ),
                (
                    "value".into(),
                    keyframe
                        .value
                        .to_json()
                        .map_err(|error| error.within(format!("{at}, value")))?,
                ),
            ]))
        };
        discrete
            .keyframes
            .iter()
            .enumerate()
            .map(keyframe_json)
            .collect::<Result<Vec<_>>>()?
    } else if let Some(curve) = any.downcast_ref::<CurveTrack<T>>() {
        (0..curve.keyframes.len())
            .map(|index| curve_keyframe_json(curve, index, &format!("{here}, keyframe {index}")))
            .collect::<Result<Vec<_>>>()?
    } else {
        return Err(not_supported(format!(
            "Track {}.{} is not a track AnimJ can write.",
            track.node(),
            track.property()
        )));
    };
    data.push(("keyframes".into(), Json::Array(keyframes)));

    Ok(Json::Object(vec![
        ("trackType".into(), Json::string(track.kind().name())),
        (
            "valueType".into(),
            Json::string(track.element_type().engine_name()),
        ),
        ("data".into(), Json::Object(data)),
    ]))
}

fn curve_keyframe_json<T: Element>(curve: &CurveTrack<T>, index: usize, at: &str) -> Result<Json> {
    let keyframe = &curve.keyframes[index];
    let member = |name: &str, value: Result<Json>| {
        value.map_err(|error| error.within(format!("{at}, {name}")))
    };
    let mut properties = vec![
        ("time".to_owned(), member("time", keyframe.time.to_json())?),
        (
            "value".to_owned(),
            member("value", keyframe.value.to_json())?,
        ),
        (
            "interpolation".to_owned(),
            Json::string(curve.interpolation_at(index).name()),
        ),
    ];
    if let Some(tangents) = &curve.tangents {
        let left = member("leftTangent", tangents[index].left.to_json())?;
        let right = member("rightTangent", tangents[index].right.to_json())?;
        properties.push(("leftTangent".into(), left));
        properties.push(("rightTangent".into(), right));
    }
    Ok(Json::Object(properties))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::Error;
    use crate::values::{Color, Float4x4};

    #[test]
    fn refuses_a_track_whose_properties_are_out_of_order() {
        let json = br#"{"tracks":[{"valueType":"float","trackType":"Raw","data":{}}]}"#;
        assert!(
            matches!(parse(json), Err(Error::InvalidData(message)) if message.contains("in that order"))
        );
    }

    #[test]
    fn importer_defaults_alpha_and_takes_a_raw_interval_as_duration() {
        let json = br#"{"tracks":[
            {"trackType":"Discrete","valueType":"color","data":{"keyframes":[{"time":0.5,"value":{"r":1}}]}},
            {"trackType":"Raw","valueType":"float","data":{"interval":4,"keyframes":[1,2,3]}}]}"#;
        let animation = parse(json).unwrap();
        let color = animation.tracks[0]
            .as_any()
            .downcast_ref::<DiscreteTrack<Color>>()
            .unwrap();
        assert_eq!(Color::new(1.0, 0.0, 0.0, 1.0), color.keyframes[0].value);
        assert_eq!(4.0, animation.global_duration);
    }

    #[test]
    fn a_matrix_track_cannot_be_written() {
        let mut animation = Animation::default();
        animation
            .tracks
            .push(Box::new(RawTrack::<Float4x4>::default()));
        assert!(matches!(
            write(&animation, true),
            Err(Error::NotSupported(_))
        ));
    }

    #[test]
    fn bezier_and_unknown_track_types_are_refused() {
        let bezier = br#"{"tracks":[{"trackType":"Bezier","valueType":"float","data":{}}]}"#;
        assert!(matches!(parse(bezier), Err(Error::NotSupported(_))));
        let lower = br#"{"tracks":[{"trackType":"raw","valueType":"float","data":{}}]}"#;
        assert!(matches!(parse(lower), Err(Error::InvalidData(_))));
        let numeric = br#"{"tracks":[{"trackType":"2","valueType":"float","data":{}}]}"#;
        assert_eq!(TrackKind::Curve, parse(numeric).unwrap().tracks[0].kind());
    }
}
