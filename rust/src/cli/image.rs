//! The `image` subcommands: the image readers as JSON on stdout, with pixels as SHA-256 hashes.

use std::io::Write;

use super::asset_files::CliError;
use super::write_whole;
use resonite_assets::json::Json;
use resonite_assets::textures::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use resonite_assets::textures::animation_atlas::{AnimationAtlas, ENGINE_MAX_SIDE};
use resonite_assets::textures::dds::{self, DdsStorage};
use resonite_assets::textures::image_file::ImageFileFormat;
use resonite_assets::textures::mip_chain::{self, ChainSettings, ColourSpace, EdgeMode, MipFilter};
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::png::{self, PngWriteOptions};
use resonite_assets::textures::{gif, jpeg, webp};
use resonite_assets::{error, Error};
use sha2::{Digest, Sha256};

const USAGE: &str = "image takes: decode <file> | to-png <input> <output.png> | to-dds <input> <output.dds> [--storage S] [--filter F] [--edge E] [--colour-space C] [--normal-map] [--alpha-cutoff N] | atlas <file>";

struct DecodedFrames {
    format: &'static str,
    frames: Vec<AnimationFrame>,
    animated: bool,
    loop_count: u32,
}

pub fn run(arguments: &[&str], output: &mut dyn Write) -> Result<(), CliError> {
    match arguments {
        ["decode", file] => {
            let content = std::fs::read(file)?;
            let description = if dds::is_dds(&content) {
                describe_dds(&content)?
            } else {
                describe_frames(&decode(&content)?)
            };
            writeln!(output, "{}", description.to_text(false))?;
            Ok(())
        }
        ["to-dds", input, target, options @ ..] => {
            let (storage, settings) = parse_to_dds(options)?;
            let level_zero = first_picture(input)?.to_rgba_image()?;
            let image = mip_chain::build_dds(&level_zero, &settings, storage)?;
            write_whole(target, |staged| {
                dds::write_file(staged, image.storage, &image.levels)?;
                Ok(())
            })
        }
        ["to-png", input, target] => {
            let picture = first_picture(input)?;
            write_whole(target, |staged| {
                let bytes = png::write(&picture, &PngWriteOptions::default())?;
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

// A still PNG keeps its tRNS colour apart from the pixels, so a converted picture has to apply it.
fn first_picture(input: &str) -> Result<PixelImage, Error> {
    let file = std::fs::read(input)?;
    if png::is_png(&file) && !png::is_animated(&file)? {
        return png::read(&file)?.with_transparent_colour_as_alpha();
    }
    Ok(decode(&file)?.frames.swap_remove(0).canvas)
}

fn parse_to_dds(options: &[&str]) -> Result<(Option<DdsStorage>, ChainSettings), CliError> {
    let mut storage = None;
    let mut settings = ChainSettings::default();
    let mut position = 0;
    while position < options.len() {
        let option = options[position];
        if option == "--normal-map" {
            settings.normal_map = true;
            position += 1;
            continue;
        }
        let Some(&text) = options.get(position + 1) else {
            return Err(unknown_options(&options[position..]));
        };
        match option {
            "--storage" => storage = Some(choose(text, option, &STORAGES)?),
            "--filter" => settings.filter = choose(text, option, &FILTERS)?,
            "--edge" => settings.edge = choose(text, option, &EDGES)?,
            "--colour-space" => settings.colour_space = choose(text, option, &COLOUR_SPACES)?,
            "--alpha-cutoff" => settings.alpha_cutoff = Some(alpha_cutoff(text)?),
            _ => return Err(unknown_options(&options[position..])),
        }
        position += 2;
    }
    Ok((storage, settings))
}

const STORAGES: [(&str, DdsStorage); 3] = [
    ("bgra8", DdsStorage::Bgra8),
    ("rgba16f", DdsStorage::Rgba16F),
    ("rgba32f", DdsStorage::Rgba32F),
];
const FILTERS: [(&str, MipFilter); 9] = [
    ("box", MipFilter::Box),
    ("linear", MipFilter::Linear),
    ("catmull-rom", MipFilter::CatmullRom),
    ("mitchell", MipFilter::Mitchell),
    ("b-spline", MipFilter::BSpline),
    ("gaussian", MipFilter::Gaussian),
    ("kaiser", MipFilter::Kaiser),
    ("lanczos", MipFilter::Lanczos),
    ("nearest", MipFilter::Nearest),
];
const EDGES: [(&str, EdgeMode); 2] = [("wrap", EdgeMode::Wrap), ("clamp", EdgeMode::Clamp)];
const COLOUR_SPACES: [(&str, ColourSpace); 2] =
    [("srgb", ColourSpace::Srgb), ("linear", ColourSpace::Linear)];

fn choose<T: Copy>(text: &str, option: &str, choices: &[(&str, T)]) -> Result<T, CliError> {
    choices
        .iter()
        .find(|(name, _)| *name == text)
        .map(|(_, value)| *value)
        .ok_or_else(|| {
            let names: Vec<&str> = choices.iter().map(|(name, _)| *name).collect();
            CliError::Usage(format!(
                "{option} takes one of {}, not '{text}'.",
                names.join(", ")
            ))
        })
}

fn alpha_cutoff(text: &str) -> Result<f32, CliError> {
    match super::model_check::decimal(text) {
        Some(cutoff) if cutoff > 0.0 && cutoff < 1.0 => Ok(cutoff),
        _ => Err(CliError::Usage(format!(
            "--alpha-cutoff takes a number above 0 and below 1, not '{text}'."
        ))),
    }
}

fn unknown_options(rest: &[&str]) -> CliError {
    CliError::Usage(format!("Unknown options: {}", rest.join(" ")))
}

fn describe_dds(file: &[u8]) -> Result<Json, Error> {
    let payloads = dds::level_payloads(file)?;
    let levels = payloads
        .levels
        .iter()
        .map(|level| {
            Json::Object(vec![
                entry("width", Json::integer(level.width as i64)),
                entry("height", Json::integer(level.height as i64)),
                entry("sha256", Json::string(hash(level.bytes))),
            ])
        })
        .collect();
    Ok(Json::Object(vec![
        entry("format", Json::string("dds")),
        entry("width", Json::integer(payloads.levels[0].width as i64)),
        entry("height", Json::integer(payloads.levels[0].height as i64)),
        entry("storage", Json::string(payloads.storage.name())),
        entry(
            "engine_format",
            Json::string(payloads.storage.engine_format()),
        ),
        entry("levels", Json::Array(levels)),
    ]))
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
