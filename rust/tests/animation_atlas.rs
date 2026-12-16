mod common;

use resonite_assets::animations::{animx, DiscreteTrack, Keyframe};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::textures::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use resonite_assets::textures::animation_atlas::{
    AnimationAtlas, AtlasError, AtlasStep, ENGINE_MAX_SIDE,
};
use resonite_assets::textures::image_file::ImageFileFormat;
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::png;

fn numbered(
    frames: usize,
    width: usize,
    height: usize,
    bit_depth: usize,
    delays: &[FrameDelay],
) -> AnimatedImage {
    let mut list = Vec::new();
    for index in 0..frames {
        let mut canvas = PixelImage::new(width, height, PixelLayout::Rgba, bit_depth).unwrap();
        for (sample, slot) in canvas.samples.iter_mut().enumerate() {
            *slot = (index * 31 + sample + 1) as u8;
        }
        let delay = if delays.is_empty() {
            FrameDelay::from_centiseconds(10).unwrap()
        } else {
            delays[index]
        };
        list.push(AnimationFrame { canvas, delay });
    }
    AnimatedImage::new(list, 0, ImageFileFormat::Png, None).unwrap()
}

fn pack(animation: &AnimatedImage, max_side: usize) -> AnimationAtlas {
    AnimationAtlas::pack(animation, max_side).unwrap()
}

fn too_large(
    animation: &AnimatedImage,
    max_side: usize,
) -> resonite_assets::textures::animation_atlas::AtlasTooLarge {
    match AnimationAtlas::pack(animation, max_side) {
        Err(AtlasError::TooLarge(refusal)) => refusal,
        other => panic!("expected a refusal, got {other:?}"),
    }
}

#[test]
fn each_frame_lands_whole_in_its_row_major_cell_from_the_top_left() {
    let animation = numbered(5, 3, 2, 16, &[]);
    let atlas = pack(&animation, ENGINE_MAX_SIDE);
    assert_eq!((2, 3), (atlas.columns, atlas.rows));
    assert_eq!((6, 6), (atlas.image.width, atlas.image.height));
    assert_eq!(
        (PixelLayout::Rgba, 16),
        (atlas.image.layout, atlas.image.bit_depth)
    );
    for (index, frame) in animation.frames.iter().enumerate() {
        let (cell_x, cell_y) = (index % 2 * 3, index / 2 * 2);
        for y in 0..2 {
            for x in 0..3 {
                for channel in 0..4 {
                    assert_eq!(
                        frame.canvas.sample(x, y, channel),
                        atlas.image.sample(cell_x + x, cell_y + y, channel),
                        "frame {index} at {x},{y} channel {channel}"
                    );
                }
            }
        }
    }
    for y in 4..6 {
        for x in 3..6 {
            for channel in 0..4 {
                assert_eq!(0, atlas.image.sample(x, y, channel));
            }
        }
    }
}

#[test]
fn the_grid_keeps_the_longer_side_shortest() {
    for (frames, width, height, columns, rows) in [
        (1, 10, 10, 1, 1),
        (4, 10, 10, 2, 2),
        (6, 10, 10, 2, 3),
        (12, 40, 10, 2, 6),
    ] {
        let atlas = pack(&numbered(frames, width, height, 8, &[]), ENGINE_MAX_SIDE);
        assert_eq!(
            (columns, rows),
            (atlas.columns, atlas.rows),
            "{frames} frames"
        );
    }
}

#[test]
fn an_atlas_past_the_limit_is_refused_with_its_numbers() {
    let animation = numbered(5, 10, 10, 8, &[]);
    let refusal = too_large(&animation, 29);
    assert_eq!(
        (2, 3, 29),
        (refusal.columns, refusal.rows, refusal.max_side)
    );
    let message = refusal.to_string();
    assert!(
        message.contains("5 frames of 10x10 need at least a 2x3 grid, 20x30 pixels"),
        "{message}"
    );
    assert!(message.contains("limit is 29"), "{message}");
    assert_eq!(30, pack(&animation, 30).image.height);
}

#[test]
fn the_engine_limit_is_the_default() {
    let refusal = too_large(&numbered(2, 16385, 1, 8, &[]), ENGINE_MAX_SIDE);
    assert_eq!(16384, refusal.max_side);
}

#[test]
fn timing_is_exact_and_steps_skip_only_zero_delay_frames() {
    let delays = [
        FrameDelay::new(1, 3).unwrap(),
        FrameDelay::ZERO,
        FrameDelay::new(1, 7).unwrap(),
        FrameDelay::from_milliseconds(250).unwrap(),
    ];
    let atlas = pack(&numbered(4, 2, 2, 8, &delays), ENGINE_MAX_SIDE);
    let expected_total = delays[0]
        .plus(delays[2])
        .unwrap()
        .plus(FrameDelay::new(1, 4).unwrap())
        .unwrap();
    assert_eq!(expected_total, atlas.timing.total);
    assert_eq!(
        FrameDelay::new(10, 21).unwrap(),
        atlas.timing.frames[3].start
    );
    assert_eq!(
        vec![
            AtlasStep {
                position: 0.0,
                frame: 0
            },
            AtlasStep {
                position: (1.0 / 3.0) as f32,
                frame: 2
            },
            AtlasStep {
                position: (10.0 / 21.0) as f32,
                frame: 3
            },
        ],
        atlas.gradient_steps()
    );
}

#[test]
fn the_clip_keys_each_shown_frame_and_survives_an_animx_round_trip() {
    let delays = [
        FrameDelay::new(1, 10).unwrap(),
        FrameDelay::ZERO,
        FrameDelay::new(3, 10).unwrap(),
    ];
    let atlas = pack(&numbered(3, 2, 2, 8, &delays), ENGINE_MAX_SIDE);
    let clip = atlas
        .anim_x_clip("Sparkle", "Atlas Animator", "Frame")
        .unwrap();
    let reread = animx::read(&animx::write(&clip, AssetEncoding::Plain).unwrap()).unwrap();
    assert_eq!("Sparkle", reread.name);
    assert_eq!(0.4f32, reread.global_duration);
    assert_eq!(1, reread.tracks.len());
    let track = reread.tracks[0]
        .as_any()
        .downcast_ref::<DiscreteTrack<i32>>()
        .expect("a discrete int track");
    assert_eq!(
        ("Atlas Animator", "Frame"),
        (track.node.as_str(), track.property.as_str())
    );
    assert_eq!(
        vec![
            Keyframe {
                time: 0.0,
                value: 0
            },
            Keyframe {
                time: 0.1,
                value: 2
            }
        ],
        track.keyframes
    );
}

#[test]
fn a_decoded_apng_packs_with_its_own_delays() {
    let apng =
        png::read_animated(&common::read_fixture("apng/rgba16_every_operation.png")).unwrap();
    let atlas = pack(&apng.animation, ENGINE_MAX_SIDE);
    assert_eq!(5, atlas.frame_count());
    assert_eq!(apng.animation.timing().unwrap().frames, atlas.timing.frames);
    assert_eq!(FrameDelay::new(199, 300).unwrap(), atlas.timing.total);
    assert!(atlas.image.width <= ENGINE_MAX_SIDE && atlas.image.height <= ENGINE_MAX_SIDE);
}
