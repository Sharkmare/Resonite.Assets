mod common;

use resonite_assets::textures::animated_image::FrameDelay;
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::png::{self, PngWriteOptions};
use resonite_assets::Error;

const SIGNATURE_BYTES: usize = 8;

fn fixture_bytes(name: &str) -> Vec<u8> {
    common::read_fixture(&format!("apng/{name}"))
}

fn expected_sample(samples: &[u8], start: usize, sample: usize, bytes_per_sample: usize) -> i32 {
    if bytes_per_sample == 1 {
        samples[start + sample] as i32
    } else {
        (samples[start + sample * 2] as i32) << 8 | samples[start + sample * 2 + 1] as i32
    }
}

fn find_chunk(file: &[u8], name: &str, occurrence: usize) -> (usize, usize) {
    let mut position = SIGNATURE_BYTES;
    let mut seen = 0;
    while position < file.len() {
        let length = u32::from_be_bytes(file[position..position + 4].try_into().unwrap()) as usize;
        if &file[position + 4..position + 8] == name.as_bytes() {
            if seen == occurrence {
                return (position, length);
            }
            seen += 1;
        }
        position += 12 + length;
    }
    panic!("No {name} number {occurrence}.");
}

fn rewrite_chunk(file: &mut [u8], name: &str, occurrence: usize, edit: impl FnOnce(&mut [u8])) {
    let (start, length) = find_chunk(file, name, occurrence);
    edit(&mut file[start + 8..start + 8 + length]);
    let mut crc = flate2::Crc::new();
    crc.update(&file[start + 4..start + 8 + length]);
    file[start + 8 + length..start + 12 + length].copy_from_slice(&crc.sum().to_be_bytes());
}

fn refusal(file: &[u8]) -> String {
    match png::read_animated(file) {
        Err(Error::InvalidData(message)) => message,
        other => panic!("expected invalid data, got {other:?}"),
    }
}

#[test]
fn every_fixture_frame_matches_its_expected_composite() {
    let cases = common::fixture_cases("apng");
    assert!(cases.len() > 5);
    for case in &cases {
        let name = common::case_text(case, "file");
        let apng = png::read_animated_file(common::fixture(&format!("apng/{name}"))).unwrap();
        let animation = &apng.animation;
        let frames = common::case_number(case, "frames") as usize;
        let (width, height) = (
            common::case_number(case, "width") as usize,
            common::case_number(case, "height") as usize,
        );
        let bit_depth = common::case_number(case, "bit_depth") as usize;
        let tolerance = common::case_number(case, "tolerance") as i32;
        assert_eq!(frames, animation.frames.len(), "{name}");
        assert_eq!(
            common::case_number(case, "plays") as u32,
            animation.loop_count,
            "{name}"
        );
        assert_eq!(
            common::case_flag(case, "default_image_is_frame"),
            animation.still_fallback.is_none(),
            "{name}"
        );
        let delays: Vec<FrameDelay> = common::case_list(case, "delays")
            .iter()
            .map(|pair| {
                let pair = match pair {
                    resonite_assets::json::Json::Array(items) => items,
                    other => panic!("{other:?}"),
                };
                FrameDelay::new(
                    common::json_integer(&pair[0]),
                    common::json_integer(&pair[1]),
                )
                .unwrap()
            })
            .collect();
        let actual: Vec<FrameDelay> = animation.frames.iter().map(|frame| frame.delay).collect();
        assert_eq!(delays, actual, "{name}");
        let expected =
            common::read_fixture(&format!("apng/{}", common::case_text(case, "expected")));
        let bytes_per_sample = bit_depth / 8;
        let frame_bytes = width * height * 4 * bytes_per_sample;
        assert_eq!(expected.len(), frame_bytes * frames, "{name}");
        for (index, frame) in animation.frames.iter().enumerate() {
            let canvas = &frame.canvas;
            assert_eq!(
                (width, height, PixelLayout::Rgba, bit_depth),
                (canvas.width, canvas.height, canvas.layout, canvas.bit_depth),
                "{name} frame {index}"
            );
            let mut largest = 0;
            for sample in 0..frame_bytes / bytes_per_sample {
                let want =
                    expected_sample(&expected, index * frame_bytes, sample, bytes_per_sample);
                let got = expected_sample(&canvas.samples, 0, sample, bytes_per_sample);
                largest = largest.max((want - got).abs());
            }
            assert!(
                largest <= tolerance,
                "{name} frame {index} differs by up to {largest}; {} allows {tolerance}",
                common::case_text(case, "source")
            );
        }
    }
}

#[test]
fn the_still_reader_returns_the_default_image_and_names_the_animation_chunks() {
    let file = fixture_bytes("rgba8_every_operation_fallback.png");
    assert!(png::is_animated(&file).unwrap());
    let still = png::read(&file).unwrap();
    let animated = png::read_animated(&file).unwrap();
    assert!(still
        .pixels
        .same_samples(animated.animation.still_fallback.as_ref().unwrap()));
    assert!(still.info.skipped_chunks.contains(&"acTL".to_owned()));
    assert!(still.info.skipped_chunks.contains(&"fdAT".to_owned()));
}

#[test]
fn a_still_png_is_not_animated_and_the_animated_reader_says_so() {
    let image = PixelImage::new(2, 2, PixelLayout::Rgba, 8).unwrap();
    let file = png::write(&image, &PngWriteOptions::default()).unwrap();
    assert!(!png::is_animated(&file).unwrap());
    let message = refusal(&file);
    assert!(message.contains("still PNG"), "{message}");
}

#[test]
fn a_sequence_number_out_of_order_is_refused() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    rewrite_chunk(&mut file, "fdAT", 0, |data| {
        data[0..4].copy_from_slice(&99u32.to_be_bytes())
    });
    let message = refusal(&file);
    assert!(message.contains("sequence number 99"), "{message}");
}

#[test]
fn a_frame_outside_the_canvas_is_refused() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    rewrite_chunk(&mut file, "fcTL", 1, |data| {
        data[12..16].copy_from_slice(&6u32.to_be_bytes())
    });
    let message = refusal(&file);
    assert!(message.contains("outside the 12x10 image"), "{message}");
}

#[test]
fn a_frame_count_other_than_actl_declares_is_refused() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    rewrite_chunk(&mut file, "acTL", 0, |data| {
        data[0..4].copy_from_slice(&6u32.to_be_bytes())
    });
    let message = refusal(&file);
    assert!(
        message.contains("declares 6 frames; the file has 5"),
        "{message}"
    );
}

#[test]
fn a_default_image_frame_smaller_than_the_canvas_is_refused() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    rewrite_chunk(&mut file, "fcTL", 0, |data| {
        data[4..8].copy_from_slice(&11u32.to_be_bytes())
    });
    let message = refusal(&file);
    assert!(message.contains("whole 12x10 image"), "{message}");
}

#[test]
fn a_damaged_animation_chunk_refuses_the_animation_but_not_the_still_image() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    let (start, length) = find_chunk(&file, "fcTL", 2);
    file[start + 8 + length] ^= 0xFF;
    assert!(png::read(&file)
        .unwrap()
        .info
        .damaged_chunks
        .contains(&"fcTL".to_owned()));
    let message = refusal(&file);
    assert!(message.contains("fails its CRC"), "{message}");
}

#[test]
fn a_dispose_operation_past_previous_is_refused() {
    let mut file = fixture_bytes("rgba16_every_operation.png");
    rewrite_chunk(&mut file, "fcTL", 1, |data| data[24] = 3);
    let message = refusal(&file);
    assert!(message.contains("dispose operation 3"), "{message}");
}
