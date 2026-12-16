//! The `image` subcommands: the image readers as JSON on stdout, with pixels as SHA-256 hashes.

use std::io::Write;

use super::asset_files::CliError;
use super::write_whole;
use resonite_assets::json::Json;
use resonite_assets::textures::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use resonite_assets::textures::animation_atlas::{AnimationAtlas, ENGINE_MAX_SIDE};
use resonite_assets::textures::image_file::ImageFileFormat;
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::png::{self, PngWriteOptions};
use resonite_assets::textures::{gif, jpeg, webp};
use resonite_assets::{error, Error};
use sha2::{Digest, Sha256};

const USAGE: &str = "image takes: decode <file> | to-png <input> <output.png> | atlas <file>";

struct DecodedFrames {
    format: &'static str,
    frames: Vec<AnimationFrame>,
    animated: bool,
    loop_count: u32,
}

pub fn run(arguments: &[&str], output: &mut dyn Write) -> Result<(), CliError> {
    match arguments {
        ["decode", file] => {
            let decoded = decode(&std::fs::read(file)?)?;
            writeln!(output, "{}", describe_frames(&decoded).to_text(false))?;
            Ok(())
        }
        ["to-png", input, target] => {
            let decoded = decode(&std::fs::read(input)?)?;
            write_whole(target, |staged| {
                let bytes = png::write(&decoded.frames[0].canvas, &PngWriteOptions::default())?;
                std::fs::write(staged, bytes)?;
                Ok(())
            })
        }
        ["atlas", file] => {
            writeln!(output, "{}", describe_atlas(file)?.to_text(false))?;
            Ok(())
        }
        _ => Err(CliError::Usage(USAGE.into())),
    }
}

fn still(format: &'static str, pixels: PixelImage) -> DecodedFrames {
    DecodedFrames {
        format,
        frames: vec![AnimationFrame {
            canvas: pixels,
            delay: FrameDelay::ZERO,
        }],
        animated: false,
        loop_count: 0,
    }
}

fn decode(file: &[u8]) -> Result<DecodedFrames, Error> {
    if png::is_png(file) && png::is_animated(file)? {
        let animation = png::read_animated(file)?.animation;
        return Ok(DecodedFrames {
            format: "png",
            loop_count: animation.loop_count,
            frames: animation.frames,
            animated: true,
        });
    }
    if png::is_png(file) {
        return Ok(still("png", png::read(file)?.pixels));
    }
    if jpeg::is_jpeg(file) {
        return Ok(still("jpeg", jpeg::read(file)?.pixels));
    }
    if gif::is_gif(file) {
        let animation = gif::read(file)?.animation;
        return Ok(DecodedFrames {
            format: "gif",
            animated: animation.frames.len() > 1,
            loop_count: animation.loop_count,
            frames: animation.frames,
        });
    }
    if webp::is_webp(file) {
        let image = webp::read(file)?;
        if let Some(animation) = image.animation {
            return Ok(DecodedFrames {
                format: "webp",
                loop_count: animation.loop_count,
                frames: animation.frames,
                animated: true,
            });
        }
        if let Some(pixels) = image.still {
            return Ok(still("webp", pixels));
        }
    }
    Err(error::invalid_data(
        "The file is not a PNG, JPEG, GIF or WebP image.",
    ))
}

fn layout_name(layout: PixelLayout) -> &'static str {
    match layout {
        PixelLayout::Gray => "gray",
        PixelLayout::GrayAlpha => "gray-alpha",
        PixelLayout::Rgb => "rgb",
        PixelLayout::Rgba => "rgba",
    }
}

fn hash(samples: &[u8]) -> String {
    Sha256::digest(samples)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

fn entry(key: &str, value: Json) -> (String, Json) {
    (key.to_owned(), value)
}

fn describe_frames(decoded: &DecodedFrames) -> Json {
    let first = &decoded.frames[0].canvas;
    let frames = decoded
        .frames
        .iter()
        .map(|frame| {
            Json::Object(vec![
                entry("sha256", Json::string(hash(&frame.canvas.samples))),
                entry("delay_numerator", Json::integer(frame.delay.numerator)),
                entry("delay_denominator", Json::integer(frame.delay.denominator)),
            ])
        })
        .collect();
    Json::Object(vec![
        entry("format", Json::string(decoded.format)),
        entry("width", Json::integer(first.width as i64)),
        entry("height", Json::integer(first.height as i64)),
        entry("layout", Json::string(layout_name(first.layout))),
        entry("bit_depth", Json::integer(first.bit_depth as i64)),
        entry("animated", Json::Bool(decoded.animated)),
        entry("loop_count", Json::integer(decoded.loop_count)),
        entry("frames", Json::Array(frames)),
    ])
}

fn describe_atlas(file: &str) -> Result<Json, CliError> {
    let decoded = decode(&std::fs::read(file)?)?;
    if !decoded.animated {
        return Err(
            error::invalid_data("The file holds one image, so there is no atlas to pack.").into(),
        );
    }
    let animation = AnimatedImage::new(
        decoded.frames,
        decoded.loop_count,
        ImageFileFormat::Png,
        None,
    )?;
    let atlas =
        AnimationAtlas::pack(&animation, ENGINE_MAX_SIDE).map_err(error::invalid_operation)?;
    let frames = atlas
        .timing
        .frames
        .iter()
        .map(|timing| {
            Json::Object(vec![
                entry("index", Json::integer(timing.index as i64)),
                entry("start_numerator", Json::integer(timing.start.numerator)),
                entry("start_denominator", Json::integer(timing.start.denominator)),
                entry("delay_numerator", Json::integer(timing.delay.numerator)),
                entry("delay_denominator", Json::integer(timing.delay.denominator)),
            ])
        })
        .collect();
    Ok(Json::Object(vec![
        entry("columns", Json::integer(atlas.columns as i64)),
        entry("rows", Json::integer(atlas.rows as i64)),
        entry("frame_width", Json::integer(atlas.frame_width as i64)),
        entry("frame_height", Json::integer(atlas.frame_height as i64)),
        entry("frame_count", Json::integer(atlas.frame_count() as i64)),
        entry("loop_count", Json::integer(atlas.loop_count)),
        entry("width", Json::integer(atlas.image.width as i64)),
        entry("height", Json::integer(atlas.image.height as i64)),
        entry("sha256", Json::string(hash(&atlas.image.samples))),
        entry("frames", Json::Array(frames)),
        entry(
            "total_numerator",
            Json::integer(atlas.timing.total.numerator),
        ),
        entry(
            "total_denominator",
            Json::integer(atlas.timing.total.denominator),
        ),
    ]))
}
