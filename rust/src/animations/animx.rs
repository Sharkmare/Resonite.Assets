use crate::animations::{create_track, Animation, TrackKind};
use crate::binary::{ByteReader, ByteWriter};
use crate::compression::{self, AssetEncoding};
use crate::error::{invalid_data, invalid_operation, not_supported, Result};
use crate::values::ElementType;

pub const MAGIC: &str = "AnimX";
pub const VERSION: i32 = 1;

pub fn read(input: &[u8]) -> Result<Animation> {
    let mut header = ByteReader::new(input);
    if header.read_string()? != MAGIC {
        return Err(invalid_data("Invalid AnimX header."));
    }
    let version = header.read_i32()?;
    if version > VERSION {
        return Err(invalid_data(format!(
            "AnimX version {version} is newer than the supported {VERSION}."
        )));
    }
    let track_count = header.read_var_count()?;
    let global_duration = header.read_f32()?;
    let name = header.read_string()?;
    let encoding = AssetEncoding::from_stored(u64::from(header.read_u8()?))?;

    let body = compression::read_payload(header.remaining(), encoding)?;
    let mut reader = ByteReader::new(&body);
    let mut animation = Animation {
        name,
        global_duration,
        tracks: Vec::with_capacity(track_count.min(body.len())),
    };
    for _ in 0..track_count {
        let (kind, element_type) = read_track_type(&mut reader, version)?;
        let mut track = create_track(kind, element_type)?;
        let node = reader.read_string()?;
        let property = reader.read_string()?;
        let frame_count = reader.read_var_count()?;
        track.read_frames(&mut reader, frame_count)?;
        track.set_address(node, property);
        animation.tracks.push(track);
    }
    Ok(animation)
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<Animation> {
    read(&std::fs::read(path)?)
}

pub fn write(animation: &Animation, encoding: AssetEncoding) -> Result<Vec<u8>> {
    if animation.global_duration < 0.0 {
        return Err(invalid_operation("Global duration cannot be negative."));
    }
    let mut output = Vec::new();
    output.write_string(MAGIC);
    output.write_i32(VERSION);
    output.write_var_uint(animation.tracks.len() as u64);
    output.write_f32(animation.global_duration);
    output.write_string(&animation.name);
    output.write_u8(encoding as u8);

    let mut body = Vec::new();
    for track in &animation.tracks {
        if track.kind() == TrackKind::Bezier {
            return Err(not_supported("AnimX has no Bezier track implementation."));
        }
        body.write_u8(track.kind() as u8);
        body.write_u8(track.element_type() as u8);
        body.write_string(track.node());
        body.write_string(track.property());
        body.write_var_uint(track.frame_count() as u64);
        track.write_frames(&mut body)?;
    }
    compression::write_payload(&mut output, &body, encoding)?;
    Ok(output)
}

pub fn write_file(
    path: impl AsRef<std::path::Path>,
    animation: &Animation,
    encoding: AssetEncoding,
) -> Result<()> {
    std::fs::write(path, write(animation, encoding)?)?;
    Ok(())
}

// Version 0 packed the kind into bit 0 (raw or curve) and the element type above it.
fn read_track_type(reader: &mut ByteReader, version: i32) -> Result<(TrackKind, ElementType)> {
    if version == 0 {
        let packed = reader.read_u8()?;
        let kind = if packed & 1 == 0 {
            TrackKind::Raw
        } else {
            TrackKind::Curve
        };
        return Ok((kind, ElementType::from_index(usize::from(packed >> 1))?));
    }
    let kind_value = reader.read_u8()?;
    let element_type = ElementType::from_index(usize::from(reader.read_u8()?))?;
    let kind = TrackKind::from_index(i64::from(kind_value)).ok_or_else(|| {
        not_supported(format!(
            "Track kind {kind_value} has no AnimX implementation."
        ))
    })?;
    Ok((kind, element_type))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::animations::{AnimationTrack, CurveTrack, RawTrack};
    use crate::error::Error;
    use crate::values::{Color, Element, Float3};

    #[test]
    fn version_zero_packs_kind_and_element_type_into_one_byte() {
        let mut file = Vec::new();
        file.write_string(MAGIC);
        file.write_i32(0);
        file.write_var_uint(1);
        file.write_f32(2.0);
        file.write_string("old");
        file.write_u8(0);
        file.write_u8(((ElementType::Float3 as u8) << 1) | 1);
        file.write_string("Root");
        file.write_string("Position");
        file.write_var_uint(1);
        file.write_u8(0);
        file.write_u8(1);
        Float3::new(1.0, 2.0, 3.0).write(&mut file).unwrap();
        file.write_f32(0.5);

        let animation = read(&file).unwrap();
        let track = animation.tracks[0]
            .as_any()
            .downcast_ref::<CurveTrack<Float3>>()
            .unwrap();
        assert_eq!("Root", track.node());
        assert_eq!(0.5, track.keyframes[0].time);
    }

    #[test]
    fn refuses_bezier_tracks() {
        let mut file = Vec::new();
        file.write_string(MAGIC);
        file.write_i32(1);
        file.write_var_uint(1);
        file.write_f32(1.0);
        file.write_string("");
        file.write_u8(0);
        file.write_u8(TrackKind::Bezier as u8);
        file.write_u8(ElementType::Float as u8);
        assert!(matches!(read(&file), Err(Error::NotSupported(_))));
    }

    #[test]
    fn raw_string_frames_may_be_null_and_round_trip() {
        let mut animation = Animation::default();
        let track = RawTrack::<Option<String>> {
            node: "Text".into(),
            property: "Content".into(),
            interval: 0.25,
            frames: vec![Some("a".into()), None],
        };
        animation.tracks.push(Box::new(track.clone()));
        animation.tracks.push(Box::new(RawTrack::<Color> {
            interval: 1.0,
            ..RawTrack::default()
        }));
        for encoding in [
            AssetEncoding::Plain,
            AssetEncoding::Lz4,
            AssetEncoding::Lzma,
        ] {
            let read_back = read(&write(&animation, encoding).unwrap()).unwrap();
            assert_eq!(
                Some(&track),
                read_back.tracks[0]
                    .as_any()
                    .downcast_ref::<RawTrack<Option<String>>>()
            );
            assert_eq!(f32::MAX, read_back.global_duration);
        }
    }

    #[test]
    fn refuses_a_negative_global_duration() {
        let animation = Animation {
            global_duration: -1.0,
            ..Animation::default()
        };
        assert!(matches!(
            write(&animation, AssetEncoding::Plain),
            Err(Error::InvalidOperation(_))
        ));
    }
}
