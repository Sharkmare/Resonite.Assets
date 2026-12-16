use resonite_assets::textures::animated_image::{
    AnimatedImage, AnimationFrame, FrameDelay, FrameTimingTable,
};
use resonite_assets::textures::image_file::ImageFileFormat;
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};

fn frame_with(
    delay: FrameDelay,
    width: usize,
    height: usize,
    layout: PixelLayout,
    bit_depth: usize,
) -> AnimationFrame {
    AnimationFrame {
        canvas: PixelImage::new(width, height, layout, bit_depth).unwrap(),
        delay,
    }
}

fn frame(delay: FrameDelay) -> AnimationFrame {
    frame_with(delay, 2, 2, PixelLayout::Rgba, 8)
}

fn animation(frames: Vec<AnimationFrame>) -> Result<AnimatedImage, resonite_assets::Error> {
    AnimatedImage::new(frames, 0, ImageFileFormat::Png, None)
}

#[test]
fn a_delay_is_kept_as_a_reduced_fraction() {
    let delay = FrameDelay::new(30, 1000).unwrap();
    assert_eq!((3, 100), (delay.numerator, delay.denominator));
    assert_eq!(FrameDelay::from_centiseconds(3).unwrap(), delay);
}

#[test]
fn delays_add_exactly_where_floats_drift() {
    let mut total = FrameDelay::ZERO;
    let mut float_total = 0f32;
    for _ in 0..1000 {
        total = total
            .plus(FrameDelay::from_milliseconds(10).unwrap())
            .unwrap();
        float_total += 0.01;
    }
    assert_eq!(FrameDelay::new(10, 1).unwrap(), total);
    assert_ne!(10f32, float_total);
    let sum = FrameDelay::new(1, 3)
        .unwrap()
        .plus(FrameDelay::new(1, 6).unwrap())
        .unwrap();
    assert_eq!(FrameDelay::new(1, 2).unwrap(), sum);
}

#[test]
fn timing_lists_each_frame_once_at_its_own_delay() {
    let image = animation(vec![
        frame(FrameDelay::from_milliseconds(100).unwrap()),
        frame(FrameDelay::new(1, 3).unwrap()),
        frame(FrameDelay::ZERO),
        frame(FrameDelay::from_centiseconds(7).unwrap()),
    ])
    .unwrap();
    let timing: FrameTimingTable = image.timing().unwrap();
    let indices: Vec<usize> = timing.frames.iter().map(|entry| entry.index).collect();
    assert_eq!(vec![0, 1, 2, 3], indices);
    let starts: Vec<FrameDelay> = timing.frames.iter().map(|entry| entry.start).collect();
    assert_eq!(
        vec![
            FrameDelay::ZERO,
            FrameDelay::new(1, 10).unwrap(),
            FrameDelay::new(13, 30).unwrap(),
            FrameDelay::new(13, 30).unwrap(),
        ],
        starts
    );
    let delays: Vec<FrameDelay> = timing.frames.iter().map(|entry| entry.delay).collect();
    let own: Vec<FrameDelay> = image.frames.iter().map(|entry| entry.delay).collect();
    assert_eq!(own, delays);
    assert_eq!(FrameDelay::new(151, 300).unwrap(), timing.total);
}

#[test]
fn frames_that_differ_from_frame_0_are_refused() {
    for (width, height, layout, bit_depth) in [
        (3, 2, PixelLayout::Rgba, 8),
        (2, 2, PixelLayout::Rgb, 8),
        (2, 2, PixelLayout::Rgba, 16),
    ] {
        let delay = FrameDelay::from_milliseconds(10).unwrap();
        let error = animation(vec![
            frame(delay),
            frame_with(delay, width, height, layout, bit_depth),
        ])
        .unwrap_err();
        assert!(error.to_string().contains("Frame 1"), "{error}");
    }
}

#[test]
fn an_empty_animation_and_a_negative_delay_are_refused() {
    assert!(AnimatedImage::new(Vec::new(), 0, ImageFileFormat::Gif, None).is_err());
    assert!(FrameDelay::new(-1, 100).is_err());
    assert!(FrameDelay::new(1, 0).is_err());
}
