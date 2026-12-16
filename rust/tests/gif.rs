mod common;

use resonite_assets::textures::animated_image::FrameDelay;
use resonite_assets::textures::animation_atlas::{AnimationAtlas, ENGINE_MAX_SIDE};
use resonite_assets::textures::gif::{self, GifDispose};
use resonite_assets::textures::pixel_image::PixelLayout;
use resonite_assets::Error;

fn fixture_bytes(name: &str) -> Vec<u8> {
    common::read_fixture(&format!("gif/{name}"))
}

fn invalid_data_message(result: Result<gif::GifImage, Error>) -> String {
    match result {
        Err(Error::InvalidData(message)) => message,
        other => panic!("expected invalid data, got {other:?}"),
    }
}

#[test]
fn every_fixture_frame_matches_its_expected_canvas_exactly() {
    let cases = common::fixture_cases("gif");
    assert!(cases.len() > 10);
    for case in &cases {
        let name = common::case_text(case, "file");
        let image = gif::read_file(common::fixture(&format!("gif/{name}"))).unwrap();
        let animation = &image.animation;
        let frames = common::case_number(case, "frames") as usize;
        let (width, height) = (
            common::case_number(case, "width") as usize,
            common::case_number(case, "height") as usize,
        );
        assert_eq!(
            (width, height, frames),
            (animation.width, animation.height, animation.frames.len()),
            "{name}"
        );
        assert_eq!(
            common::case_number(case, "plays") as u32,
            animation.loop_count,
            "{name}"
        );
        assert_eq!(
            common::case_text(case, "version"),
            image.info.version,
            "{name}"
        );
        let delays: Vec<FrameDelay> = common::case_list(case, "delays")
            .iter()
            .map(|delay| FrameDelay::from_centiseconds(common::json_integer(delay)).unwrap())
            .collect();
        let actual: Vec<FrameDelay> = animation.frames.iter().map(|frame| frame.delay).collect();
        assert_eq!(delays, actual, "{name}");
        let expected =
            common::read_fixture(&format!("gif/{}", common::case_text(case, "expected")));
        let frame_bytes = width * height * 4;
        assert_eq!(frame_bytes * frames, expected.len(), "{name}");
        for (index, frame) in animation.frames.iter().enumerate() {
            let canvas = &frame.canvas;
            assert_eq!((PixelLayout::Rgba, 8), (canvas.layout, canvas.bit_depth));
            assert!(
                expected[index * frame_bytes..(index + 1) * frame_bytes] == canvas.samples[..],
                "{name} frame {index} differs from its expected canvas"
            );
        }
    }
}

#[test]
fn controls_report_each_frame_as_the_file_stores_it() {
    let image = gif::read(&fixture_bytes("all_dispose_and_transparency.gif")).unwrap();
    let disposals: Vec<GifDispose> = image
        .controls
        .iter()
        .map(|control| control.dispose())
        .collect();
    assert_eq!(
        vec![
            GifDispose::Unspecified,
            GifDispose::RestoreToPrevious,
            GifDispose::RestoreToBackground,
            GifDispose::DoNotDispose,
            GifDispose::Unspecified
        ],
        disposals
    );
    assert_eq!(5, image.controls[4].dispose_value);
    let transparent: Vec<Option<u8>> = image
        .controls
        .iter()
        .map(|control| control.transparent_index)
        .collect();
    assert_eq!(vec![None, Some(3), Some(0), Some(7), Some(1)], transparent);
    let second = &image.controls[1];
    assert_eq!(
        (3, 2, 9, 7),
        (second.x, second.y, second.width, second.height)
    );
    assert_eq!(Some(3), image.info.netscape_loop_count);
    assert_eq!(65535, image.controls[3].delay_centiseconds);
    assert!(
        gif::read(&fixture_bytes("interlaced_thirteen_rows.gif"))
            .unwrap()
            .controls[0]
            .interlaced
    );
    assert!(
        gif::read(&fixture_bytes("local_palettes.gif"))
            .unwrap()
            .controls[1]
            .local_palette
    );
}

#[test]
fn comments_and_the_screen_descriptor_are_kept_as_metadata() {
    let info = gif::read(&fixture_bytes("extensions_are_skipped.gif"))
        .unwrap()
        .info;
    assert_eq!(vec!["hello".to_owned()], info.comments);
    assert_eq!(Some(1), info.netscape_loop_count);
    assert_eq!((8, 8), (info.width, info.height));
    assert_eq!(
        None,
        gif::read(&fixture_bytes("no_global_table.gif"))
            .unwrap()
            .info
            .global_palette
    );
}

#[test]
fn a_file_without_a_trailer_still_reads_when_it_ends_between_blocks() {
    let file = fixture_bytes("single_global_palette.gif");
    assert_eq!(0x3B, file[file.len() - 1]);
    let image = gif::read(&file[..file.len() - 1]).unwrap();
    assert_eq!(1, image.animation.frames.len());
}

#[test]
fn a_wrong_signature_is_refused() {
    let mut file = fixture_bytes("single_global_palette.gif");
    file[..6].copy_from_slice(b"GIF89b");
    let message = invalid_data_message(gif::read(&file));
    assert!(message.contains("does not start with"), "{message}");
}

#[test]
fn a_file_cut_inside_its_image_data_is_refused() {
    let file = fixture_bytes("noise_fills_the_code_table.gif");
    let message = invalid_data_message(gif::read(&file[..file.len() / 2]));
    assert!(message.contains("ends inside"), "{message}");
}

#[test]
fn image_data_that_stops_early_is_refused_with_its_pixel_counts() {
    let mut file = fixture_bytes("runs_use_the_repeat_code.gif");
    let end_of_data = file.iter().rposition(|&byte| byte == 0x3B).unwrap() - 1;
    file[end_of_data - 2] = 0x01;
    let message = invalid_data_message(gif::read(&file));
    assert!(message.contains("of its 4096 pixels"), "{message}");
}

#[test]
fn a_frame_outside_the_logical_screen_is_refused() {
    for shifted_left in [1u8, 15] {
        let mut file = fixture_bytes("all_dispose_and_transparency.gif");
        let search_from = 6 + 7 + 24;
        let descriptor = search_from
            + file[search_from..]
                .iter()
                .position(|&byte| byte == 0x2C)
                .unwrap();
        file[descriptor + 1] = shifted_left;
        let message = invalid_data_message(gif::read(&file));
        assert!(
            message.contains("outside the 20x14 logical screen"),
            "{message}"
        );
    }
}

#[test]
fn a_colour_past_the_table_is_refused() {
    let mut file = b"GIF89a".to_vec();
    file.extend_from_slice(&[
        2, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x2C, 0, 0, 0, 0, 2, 0, 1, 0, 0, 3, 2,
        0x58, 0x90, 0, 0x3B,
    ]);
    let message = invalid_data_message(gif::read(&file));
    assert!(
        message.contains("uses colour 5, and its table holds 2"),
        "{message}"
    );
}

#[test]
fn a_file_with_no_image_is_refused() {
    let mut file = fixture_bytes("single_global_palette.gif")[..6 + 7 + 3 * 16].to_vec();
    file.push(0x3B);
    let message = invalid_data_message(gif::read(&file));
    assert!(message.contains("holds no image"), "{message}");
}

#[test]
fn a_byte_that_starts_no_block_is_refused() {
    let mut file = fixture_bytes("single_global_palette.gif")[..6 + 7 + 3 * 16].to_vec();
    file.push(0x55);
    let message = invalid_data_message(gif::read(&file));
    assert!(message.contains("not a block introducer"), "{message}");
}

#[test]
fn a_decoded_gif_packs_into_an_atlas_with_its_own_delays() {
    let image = gif::read(&fixture_bytes("pillow_four_frames.gif")).unwrap();
    let atlas = AnimationAtlas::pack(&image.animation, ENGINE_MAX_SIDE).unwrap();
    assert_eq!(
        FrameDelay::from_centiseconds(24).unwrap(),
        atlas.timing.total
    );
    assert_eq!(4, atlas.frame_count());
}
