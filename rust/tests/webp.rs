mod common;

use resonite_assets::textures::animated_image::FrameDelay;
use resonite_assets::textures::animation_atlas::{AnimationAtlas, ENGINE_MAX_SIDE};
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::webp::{self, WebPCompression};
use resonite_assets::Error;

const SYNTHETIC_CHUNK_START: usize = 20;
const SYNTHETIC_LOSSY: &str = "synthetic_16x16_1_partitions_normal_filter.webp";

fn fixture_bytes(name: &str) -> Vec<u8> {
    common::read_fixture(&format!("webp/{name}"))
}

fn rgba(image: &PixelImage) -> Vec<u8> {
    if image.layout == PixelLayout::Rgba {
        return image.samples.clone();
    }
    let mut converted = vec![0u8; image.width * image.height * 4];
    for pixel in 0..image.width * image.height {
        converted[pixel * 4..pixel * 4 + 3]
            .copy_from_slice(&image.samples[pixel * 3..pixel * 3 + 3]);
        converted[pixel * 4 + 3] = 255;
    }
    converted
}

fn is_invalid_data(file: &[u8]) -> bool {
    matches!(webp::read(file), Err(Error::InvalidData(_)))
}

fn damaged_synthetic(edit: impl FnOnce(&mut Vec<u8>)) -> Vec<u8> {
    let mut file = fixture_bytes(SYNTHETIC_LOSSY);
    edit(&mut file);
    file
}

#[test]
fn every_fixture_decodes_to_its_expected_pixels_exactly() {
    let cases = common::fixture_cases("webp");
    assert!(cases.len() > 50);
    for case in &cases {
        let name = common::case_text(case, "file");
        let image = webp::read_file(common::fixture(&format!("webp/{name}"))).unwrap();
        let expected =
            common::read_fixture(&format!("webp/{}", common::case_text(case, "expected")));
        let (width, height) = (
            common::case_number(case, "width") as usize,
            common::case_number(case, "height") as usize,
        );
        let frames = common::case_number(case, "frames") as usize;
        let frame_bytes = width * height * 4;
        assert_eq!(frame_bytes * frames, expected.len(), "{name}");
        if frames == 1 && image.animation.is_none() {
            let still = image.still.as_ref().unwrap();
            assert_eq!((width, height), (still.width, still.height), "{name}");
            assert_eq!(
                common::case_flag(case, "alpha"),
                still.has_alpha(),
                "{name}"
            );
            assert!(
                expected == rgba(still),
                "{name} differs from its expected pixels"
            );
            continue;
        }
        let animation = image.animation.as_ref().unwrap();
        assert_eq!(
            (width, height, frames),
            (animation.width, animation.height, animation.frames.len()),
            "{name}"
        );
        assert_eq!(
            common::case_number(case, "loop_count") as u32,
            animation.loop_count,
            "{name}"
        );
        let delays: Vec<FrameDelay> = common::case_list(case, "delays")
            .iter()
            .map(|delay| FrameDelay::from_milliseconds(common::json_integer(delay)).unwrap())
            .collect();
        let actual: Vec<FrameDelay> = animation.frames.iter().map(|frame| frame.delay).collect();
        assert_eq!(delays, actual, "{name}");
        for (index, frame) in animation.frames.iter().enumerate() {
            assert!(
                expected[index * frame_bytes..(index + 1) * frame_bytes]
                    == frame.canvas.samples[..],
                "{name} frame {index} differs from its expected canvas"
            );
        }
    }
}

#[test]
fn a_still_reports_that_it_is_lossless_and_has_no_controls() {
    let image = webp::read(&fixture_bytes("gradient_method_6.webp")).unwrap();
    assert_eq!(Some(WebPCompression::Lossless), image.still_compression);
    assert!(image.controls.is_empty());
    assert!(!image.info.is_animated);
}

#[test]
fn metadata_chunks_are_kept_as_stored() {
    let info = webp::read(&fixture_bytes("metadata.webp")).unwrap().info;
    assert_eq!(Some(b"profile bytes".to_vec()), info.icc_profile);
    assert_eq!(Some(b"exif bytes".to_vec()), info.exif);
    assert_eq!(Some(b"<x:xmpmeta/>".to_vec()), info.xmp);
    assert_eq!((32, 32), (info.canvas_width, info.canvas_height));
}

#[test]
fn an_animation_reports_each_frame_as_the_file_stores_it() {
    let image = webp::read(&fixture_bytes("animation_with_alpha.webp")).unwrap();
    assert!(image.info.is_animated);
    assert!(image.info.background_bgra.is_some());
    assert_eq!(
        image.animation.as_ref().unwrap().frames.len(),
        image.controls.len()
    );
    for control in &image.controls {
        assert_eq!(WebPCompression::Lossless, control.compression);
        assert!(control.x % 2 == 0 && control.y % 2 == 0);
    }
    let durations: Vec<usize> = image
        .controls
        .iter()
        .map(|control| control.duration_milliseconds)
        .collect();
    assert_eq!(vec![30, 30, 60, 90, 120], durations);
}

#[test]
fn a_file_that_is_not_riff_webp_is_refused() {
    assert!(!webp::is_webp(b"RIFF\0\0\0\0WAVE"));
    assert!(is_invalid_data(b"RIFF\0\0\0\0WAVEdata"));
}

#[test]
fn a_truncated_lossless_stream_is_refused_rather_than_padded() {
    let file = fixture_bytes("noise_rgb.webp");
    assert!(is_invalid_data(&file[..file.len() / 2]));
}

#[test]
fn a_wrong_lossless_signature_or_version_is_refused() {
    let file = fixture_bytes("one_by_one.webp");
    let start = 20;
    assert_eq!(0x2F, file[start]);
    let mut bad_signature = file.clone();
    bad_signature[start] = 0x2E;
    assert!(is_invalid_data(&bad_signature));
    let mut bad_version = file.clone();
    bad_version[start + 4] |= 0x20;
    assert!(is_invalid_data(&bad_version));
}

#[test]
fn a_lossy_still_reports_that_it_is_lossy_and_alpha_comes_from_its_chunk() {
    let gradient = webp::read(&fixture_bytes("lossy_gradient_quality_90.webp")).unwrap();
    assert_eq!(Some(WebPCompression::Lossy), gradient.still_compression);
    assert_eq!(PixelLayout::Rgb, gradient.still.unwrap().layout);
    let with_alpha = webp::read(&fixture_bytes("lossy_with_alpha.webp")).unwrap();
    assert_eq!(PixelLayout::Rgba, with_alpha.still.unwrap().layout);
    let animation = webp::read(&fixture_bytes("animation_lossy_with_alpha.webp")).unwrap();
    assert!(!animation.controls.is_empty());
    for control in &animation.controls {
        assert!(control.has_alpha_chunk && control.compression == WebPCompression::Lossy);
    }
}

#[test]
fn a_lossy_frame_that_is_not_a_key_frame_is_refused() {
    let damaged = damaged_synthetic(|file| file[SYNTHETIC_CHUNK_START] |= 1);
    assert!(is_invalid_data(&damaged));
}

#[test]
fn a_lossy_frame_without_its_start_code_is_refused() {
    let damaged = damaged_synthetic(|file| file[SYNTHETIC_CHUNK_START + 3] = 0x00);
    assert!(is_invalid_data(&damaged));
}

#[test]
fn a_lossy_frame_of_size_zero_is_refused() {
    let damaged = damaged_synthetic(|file| {
        file[SYNTHETIC_CHUNK_START + 6] = 0x00;
        file[SYNTHETIC_CHUNK_START + 7] = 0x00;
    });
    assert!(is_invalid_data(&damaged));
}

#[test]
fn a_first_partition_longer_than_the_chunk_is_refused() {
    let damaged = damaged_synthetic(|file| file[SYNTHETIC_CHUNK_START + 2] = 0xFF);
    assert!(is_invalid_data(&damaged));
}

#[test]
fn a_truncated_lossy_stream_is_refused() {
    let file = fixture_bytes("lossy_noise_quality_75.webp");
    assert!(is_invalid_data(&file[..file.len() / 2]));
}

#[test]
fn an_alpha_chunk_with_an_unknown_compression_or_too_few_bytes_is_refused() {
    let raw = fixture_bytes("synthetic_alpha_filter_0_raw.webp");
    let alpha_header = (12..raw.len() - 4)
        .find(|&index| &raw[index..index + 4] == b"ALPH")
        .expect("an ALPH chunk");
    let mut unknown = raw.clone();
    unknown[alpha_header + 8] = 0x02;
    assert!(is_invalid_data(&unknown));
    let mut shortened = raw.clone();
    shortened[alpha_header + 4] = 10;
    assert!(is_invalid_data(&shortened));
}

#[test]
fn an_animation_atlas_packs_from_the_decoded_frames() {
    let image = webp::read(&fixture_bytes("animation_opaque.webp")).unwrap();
    let atlas = AnimationAtlas::pack(image.animation.as_ref().unwrap(), ENGINE_MAX_SIDE).unwrap();
    assert_eq!(5, atlas.frame_count());
}
