use super::super::animated_image::{AnimatedImage, AnimationFrame, FrameDelay, Region};
use super::super::image_file::ImageFileFormat;
use super::super::pixel_image::{PixelImage, PixelLayout};
use super::read::{parse_chunks, reconstruct, AnimationChunk};
use super::*;
use crate::error::{invalid_data, Result};

const ANIMATION_CONTROL_BYTES: usize = 8;
const FRAME_CONTROL_BYTES: usize = 26;
const SEQUENCE_NUMBER_BYTES: usize = 4;
const IMPLICIT_DELAY_DENOMINATOR: i64 = 100;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ApngDispose {
    None = 0,
    Background = 1,
    Previous = 2,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ApngBlend {
    Source = 0,
    Over = 1,
}

// One fcTL as stored, so a zero delay denominator is still 0 here.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ApngFrameControl {
    pub x: usize,
    pub y: usize,
    pub width: usize,
    pub height: usize,
    pub delay_numerator: u16,
    pub delay_denominator: u16,
    pub dispose: ApngDispose,
    pub blend: ApngBlend,
}

#[derive(Clone, Debug)]
pub struct ApngImage {
    pub animation: AnimatedImage,
    pub info: PngInfo,
    pub controls: Vec<ApngFrameControl>,
    pub declared_plays: u32,
}

pub fn is_animated(file: &[u8]) -> Result<bool> {
    if !is_png(file) {
        return Ok(false);
    }
    Ok(parse_chunks(file)?
        .animation_chunks
        .iter()
        .any(|chunk| chunk.kind == ACTL && !chunk.after_image_data))
}

pub fn read_animated_file(path: impl AsRef<std::path::Path>) -> Result<ApngImage> {
    read_animated(&std::fs::read(path)?)
}

struct ApngFrameData {
    control: ApngFrameControl,
    data: Vec<(usize, usize)>,
}

// Every frame is the full canvas at the file's bit depth, as RGBA.
pub fn read_animated(file: &[u8]) -> Result<ApngImage> {
    let parsed = parse_chunks(file)?;
    if let Some(damaged) = parsed
        .info
        .damaged_chunks
        .iter()
        .find(|name| matches!(name.as_str(), "acTL" | "fcTL" | "fdAT"))
    {
        return Err(invalid_data(format!(
            "The animation chunk {damaged} fails its CRC, so the frames cannot be trusted."
        )));
    }
    let chunks = &parsed.animation_chunks;
    let controls: Vec<&AnimationChunk> = chunks.iter().filter(|chunk| chunk.kind == ACTL).collect();
    if controls.is_empty() || controls[0].after_image_data {
        return Err(invalid_data(
            "The file has no acTL chunk before its image data, so it is a still PNG; read it with png::read.",
        ));
    }
    if controls.len() > 1 {
        return Err(invalid_data("The file has a second acTL chunk."));
    }
    let control = chunk_data(file, controls[0]);
    if control.len() != ANIMATION_CONTROL_BYTES {
        return Err(invalid_data(format!(
            "acTL holds {} bytes, not {ANIMATION_CONTROL_BYTES}.",
            control.len()
        )));
    }
    let declared_frames = be_u32(control, 0);
    let declared_plays = be_u32(control, 4);
    if declared_frames == 0 {
        return Err(invalid_data("acTL declares 0 frames."));
    }
    if declared_plays > i32::MAX as u32 {
        return Err(invalid_data(format!(
            "acTL declares {declared_plays} plays."
        )));
    }

    let header = parsed.header;
    let mut frames: Vec<ApngFrameData> = Vec::new();
    let mut default_image_is_frame = false;
    let mut expected_sequence = 0u32;
    for chunk in chunks {
        if chunk.kind == ACTL {
            continue;
        }
        let data = chunk_data(file, chunk);
        let name = chunk_name(chunk.kind);
        if data.len() < SEQUENCE_NUMBER_BYTES {
            return Err(invalid_data(format!(
                "{name} holds {} bytes, too few for its sequence number.",
                data.len()
            )));
        }
        let sequence = be_u32(data, 0);
        if sequence != expected_sequence {
            return Err(invalid_data(format!(
                "{name} has sequence number {sequence} where {expected_sequence} comes next."
            )));
        }
        expected_sequence += 1;
        if chunk.kind == FCTL {
            let frame_control = parse_frame_control(data, &header, frames.len())?;
            if !chunk.after_image_data {
                if !frames.is_empty() {
                    return Err(invalid_data("Two fcTL chunks come before the image data."));
                }
                if frame_control.x != 0
                    || frame_control.y != 0
                    || frame_control.width != header.width
                    || frame_control.height != header.height
                {
                    return Err(invalid_data(format!(
                        "The fcTL of the default image gives {}x{} at ({}, {}); it must cover the whole {}x{} image.",
                        frame_control.width,
                        frame_control.height,
                        frame_control.x,
                        frame_control.y,
                        header.width,
                        header.height
                    )));
                }
                default_image_is_frame = true;
                frames.push(ApngFrameData {
                    control: frame_control,
                    data: parsed.image_data.clone(),
                });
            } else {
                frames.push(ApngFrameData {
                    control: frame_control,
                    data: Vec::new(),
                });
            }
        } else {
            if !chunk.after_image_data {
                return Err(invalid_data("An fdAT chunk comes before the image data."));
            }
            if frames.is_empty() {
                return Err(invalid_data("An fdAT chunk comes before any fcTL."));
            }
            if default_image_is_frame && frames.len() == 1 {
                return Err(invalid_data(
                    "An fdAT chunk adds to the default image, which IDAT already holds.",
                ));
            }
            frames.last_mut().expect("a frame exists").data.push((
                chunk.data_start + SEQUENCE_NUMBER_BYTES,
                chunk.length - SEQUENCE_NUMBER_BYTES,
            ));
        }
    }
    if frames.len() != declared_frames as usize {
        return Err(invalid_data(format!(
            "acTL declares {declared_frames} frames; the file has {}.",
            frames.len()
        )));
    }
    for (index, frame) in frames.iter().enumerate() {
        if frame.data.is_empty() {
            return Err(invalid_data(format!("Frame {index} has no image data.")));
        }
    }

    let mut canvas = Canvas::new(
        header.width,
        header.height,
        if header.bit_depth == 16 { 16 } else { 8 },
    )?;
    let mut animation_frames = Vec::with_capacity(frames.len());
    for frame in &frames {
        let control = frame.control;
        let frame_header = Header {
            width: control.width,
            height: control.height,
            ..header
        };
        let decoded = reconstruct(
            &frame_header,
            file,
            &frame.data,
            &parsed.palette,
            parsed.palette_alpha.as_deref(),
        )?;
        let keyed = PngImage {
            pixels: decoded,
            info: parsed.info.clone(),
        };
        let pixels = keyed.with_transparent_colour_as_alpha()?.to_rgba()?;
        let region = canvas.region(&control);
        let before =
            (control.dispose == ApngDispose::Previous).then(|| region.copy(&canvas.image.samples));
        canvas.draw(&pixels, &control);
        animation_frames.push(AnimationFrame {
            canvas: canvas.snapshot()?,
            delay: frame_delay(&control)?,
        });
        if control.dispose == ApngDispose::Background {
            region.clear(&mut canvas.image.samples);
        } else if let Some(before) = before {
            region.restore(&mut canvas.image.samples, &before);
        }
    }

    let fallback = if default_image_is_frame {
        None
    } else {
        Some(reconstruct(
            &header,
            file,
            &parsed.image_data,
            &parsed.palette,
            parsed.palette_alpha.as_deref(),
        )?)
    };
    let animation = AnimatedImage::new(
        animation_frames,
        declared_plays,
        ImageFileFormat::Png,
        fallback,
    )?;
    Ok(ApngImage {
        animation,
        info: parsed.info,
        controls: frames.iter().map(|frame| frame.control).collect(),
        declared_plays,
    })
}

fn chunk_data<'a>(file: &'a [u8], chunk: &AnimationChunk) -> &'a [u8] {
    &file[chunk.data_start..chunk.data_start + chunk.length]
}

fn frame_delay(control: &ApngFrameControl) -> Result<FrameDelay> {
    let denominator = if control.delay_denominator == 0 {
        IMPLICIT_DELAY_DENOMINATOR
    } else {
        control.delay_denominator as i64
    };
    FrameDelay::new(control.delay_numerator as i64, denominator)
}

fn parse_frame_control(data: &[u8], header: &Header, index: usize) -> Result<ApngFrameControl> {
    if data.len() != FRAME_CONTROL_BYTES {
        return Err(invalid_data(format!(
            "The fcTL of frame {index} holds {} bytes, not {FRAME_CONTROL_BYTES}.",
            data.len()
        )));
    }
    let width = be_u32(data, 4) as u64;
    let height = be_u32(data, 8) as u64;
    let x = be_u32(data, 12) as u64;
    let y = be_u32(data, 16) as u64;
    if width == 0
        || height == 0
        || x + width > header.width as u64
        || y + height > header.height as u64
    {
        return Err(invalid_data(format!(
            "Frame {index} is {width}x{height} at ({x}, {y}), outside the {}x{} image.",
            header.width, header.height
        )));
    }
    let dispose = match data[24] {
        0 => ApngDispose::None,
        1 => ApngDispose::Background,
        2 => ApngDispose::Previous,
        other => {
            return Err(invalid_data(format!(
                "Frame {index} has dispose operation {other}; APNG defines 0 to 2."
            )));
        }
    };
    let blend = match data[25] {
        0 => ApngBlend::Source,
        1 => ApngBlend::Over,
        other => {
            return Err(invalid_data(format!(
                "Frame {index} has blend operation {other}; APNG defines 0 and 1."
            )));
        }
    };
    Ok(ApngFrameControl {
        x: x as usize,
        y: y as usize,
        width: width as usize,
        height: height as usize,
        delay_numerator: be_u16(data, 20),
        delay_denominator: be_u16(data, 22),
        dispose,
        blend,
    })
}

// The output buffer, transparent black until the first frame is drawn.
struct Canvas {
    image: PixelImage,
}

impl Canvas {
    fn new(width: usize, height: usize, bit_depth: usize) -> Result<Canvas> {
        Ok(Canvas {
            image: PixelImage::new(width, height, PixelLayout::Rgba, bit_depth)?,
        })
    }

    fn pixel_bytes(&self) -> usize {
        4 * self.image.bytes_per_sample()
    }

    fn offset(&self, x: usize, y: usize) -> usize {
        (y * self.image.width + x) * self.pixel_bytes()
    }

    fn snapshot(&self) -> Result<PixelImage> {
        Ok(self.image.clone())
    }

    fn region(&self, control: &ApngFrameControl) -> Region {
        Region {
            x: control.x,
            y: control.y,
            width: control.width,
            height: control.height,
            canvas_width: self.image.width,
            pixel_bytes: self.pixel_bytes(),
        }
    }

    fn read_sample(&self, samples: &[u8], pixel: usize, channel: usize) -> i64 {
        if self.image.bit_depth == 8 {
            samples[pixel + channel] as i64
        } else {
            (samples[pixel + channel * 2] as i64) << 8 | samples[pixel + channel * 2 + 1] as i64
        }
    }

    fn write_sample(&mut self, pixel: usize, channel: usize, value: i64) {
        if self.image.bit_depth == 8 {
            self.image.samples[pixel + channel] = value as u8;
        } else {
            self.image.samples[pixel + channel * 2] = (value >> 8) as u8;
            self.image.samples[pixel + channel * 2 + 1] = value as u8;
        }
    }

    fn draw(&mut self, frame: &PixelImage, region: &ApngFrameControl) {
        let pixel_bytes = self.pixel_bytes();
        let row_bytes = region.width * pixel_bytes;
        if region.blend == ApngBlend::Source {
            for row in 0..region.height {
                let at = self.offset(region.x, region.y + row);
                self.image.samples[at..at + row_bytes]
                    .copy_from_slice(&frame.samples[row * row_bytes..(row + 1) * row_bytes]);
            }
            return;
        }
        let maximum = self.image.max_sample() as i64;
        for row in 0..region.height {
            for column in 0..region.width {
                let from = (row * region.width + column) * pixel_bytes;
                let to = self.offset(region.x + column, region.y + row);
                let source: Vec<i64> = (0..4)
                    .map(|channel| self.read_sample(&frame.samples, from, channel))
                    .collect();
                let target: Vec<i64> = (0..4)
                    .map(|channel| self.read_sample(&self.image.samples, to, channel))
                    .collect();
                let source_alpha = source[3];
                if source_alpha == 0 {
                    continue;
                }
                if source_alpha == maximum {
                    self.image.samples[to..to + pixel_bytes]
                        .copy_from_slice(&frame.samples[from..from + pixel_bytes]);
                    continue;
                }
                // Scaling by max squared keeps the blend in integers so it rounds to nearest once.
                let target_weight = target[3] * (maximum - source_alpha);
                let alpha_scaled = source_alpha * maximum + target_weight;
                for channel in 0..3 {
                    let numerator =
                        source[channel] * source_alpha * maximum + target[channel] * target_weight;
                    self.write_sample(
                        to,
                        channel,
                        (2 * numerator + alpha_scaled) / (2 * alpha_scaled),
                    );
                }
                self.write_sample(to, 3, (2 * alpha_scaled + maximum) / (2 * maximum));
            }
        }
    }
}
