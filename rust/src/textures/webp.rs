use super::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use super::image_file::ImageFileFormat;
use super::pixel_image::{PixelImage, PixelLayout};
use super::webp_lossless::{decode_lossless, decode_lossless_image, LosslessBits};
use super::webp_lossy::decode_lossy;
use super::{read_uint24, MAX_ARRAY_BYTES};
use crate::error::{invalid_data, Result};

const RIFF_HEADER_BYTES: usize = 12;
const CHUNK_HEADER_BYTES: usize = 8;
const EXTENDED_HEADER_BYTES: usize = 10;
const ANIMATION_HEADER_BYTES: usize = 6;
const FRAME_HEADER_BYTES: usize = 16;
const RGBA_BYTES: usize = 4;
const ALPHA_FLAG: u8 = 0x10;
const ANIMATION_FLAG: u8 = 0x02;
const EXTENDED_SIZE_OFFSET: usize = 4;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WebPCompression {
    Lossy,
    Lossless,
}

// One ANMF as stored: the frame rectangle on the canvas and how it is blended and disposed.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct WebPFrameControl {
    pub x: usize,
    pub y: usize,
    pub width: usize,
    pub height: usize,
    pub duration_milliseconds: usize,
    pub blend: bool,
    pub dispose_to_background: bool,
    pub compression: WebPCompression,
    pub has_alpha_chunk: bool,
}

// Metadata chunks as stored, and the background colour in the BGRA order ANIM writes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WebPInfo {
    pub canvas_width: usize,
    pub canvas_height: usize,
    pub alpha_flag: bool,
    pub is_animated: bool,
    pub background_bgra: Option<u32>,
    pub icc_profile: Option<Vec<u8>>,
    pub exif: Option<Vec<u8>>,
    pub xmp: Option<Vec<u8>>,
}

// Exactly one of the still pixels and the animation is set.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WebPImage {
    pub still: Option<PixelImage>,
    pub animation: Option<AnimatedImage>,
    pub info: WebPInfo,
    pub controls: Vec<WebPFrameControl>,
    pub still_compression: Option<WebPCompression>,
}

#[derive(Clone, Debug)]
struct Chunk {
    tag: [u8; 4],
    start: usize,
    length: usize,
}

impl Chunk {
    fn is(&self, tag: &[u8; 4]) -> bool {
        &self.tag == tag
    }

    fn is_image(&self) -> bool {
        self.is(b"VP8 ") || self.is(b"VP8L")
    }

    fn tag_text(&self) -> String {
        self.tag.iter().map(|&byte| byte as char).collect()
    }
}

pub fn is_webp(bytes: &[u8]) -> bool {
    bytes.len() >= RIFF_HEADER_BYTES && &bytes[0..4] == b"RIFF" && &bytes[8..12] == b"WEBP"
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<WebPImage> {
    read(&std::fs::read(path)?)
}

pub fn read(file: &[u8]) -> Result<WebPImage> {
    if !is_webp(file) {
        return Err(invalid_data("The file does not start with RIFF and WEBP."));
    }
    let riff_size = u32::from_le_bytes([file[4], file[5], file[6], file[7]]) as u64;
    let end = (file.len() as u64).min(riff_size + 8) as usize;
    let chunks = read_chunks(file, RIFF_HEADER_BYTES, end)?;
    if chunks.is_empty() {
        return Err(invalid_data("The WebP file holds no chunk."));
    }

    let Some(extended) = chunks.iter().find(|chunk| chunk.is(b"VP8X")) else {
        return read_simple(file, &chunks);
    };
    if extended.length < EXTENDED_HEADER_BYTES {
        return Err(invalid_data(format!(
            "The VP8X chunk holds {} bytes, not {EXTENDED_HEADER_BYTES}.",
            extended.length
        )));
    }
    let header = &file[extended.start..extended.start + EXTENDED_HEADER_BYTES];
    let flags = header[0];
    let canvas_width = read_uint24(&header[4..]) + 1;
    let canvas_height = read_uint24(&header[7..]) + 1;
    if canvas_width as u64 * canvas_height as u64 * RGBA_BYTES as u64 > MAX_ARRAY_BYTES {
        return Err(invalid_data(format!(
            "The canvas at byte {} is {canvas_width}x{canvas_height}, too large for one RGBA canvas.",
            extended.start + EXTENDED_SIZE_OFFSET
        )));
    }
    let payload = |tag: &[u8; 4]| {
        chunks
            .iter()
            .find(|chunk| chunk.is(tag))
            .map(|found| file[found.start..found.start + found.length].to_vec())
    };
    let animated = flags & ANIMATION_FLAG != 0;
    let info = WebPInfo {
        canvas_width,
        canvas_height,
        alpha_flag: flags & ALPHA_FLAG != 0,
        is_animated: animated,
        background_bgra: None,
        icc_profile: payload(b"ICCP"),
        exif: payload(b"EXIF"),
        xmp: payload(b"XMP "),
    };
    if animated {
        read_animation(file, &chunks, info)
    } else {
        read_still_extended(file, &chunks, info)
    }
}

fn read_chunks(file: &[u8], start: usize, end: usize) -> Result<Vec<Chunk>> {
    let mut chunks = Vec::new();
    let mut position = start;
    while position + CHUNK_HEADER_BYTES <= end {
        let tag = [
            file[position],
            file[position + 1],
            file[position + 2],
            file[position + 3],
        ];
        let length = u32::from_le_bytes([
            file[position + 4],
            file[position + 5],
            file[position + 6],
            file[position + 7],
        ]) as u64;
        let body_start = position + CHUNK_HEADER_BYTES;
        let chunk = Chunk {
            tag,
            start: body_start,
            length: length as usize,
        };
        if body_start as u64 + length > end as u64 {
            return Err(invalid_data(format!(
                "The {} chunk at byte {position} holds {length} bytes but the file ends at {end}.",
                chunk.tag_text()
            )));
        }
        position = body_start + chunk.length + (chunk.length & 1);
        chunks.push(chunk);
    }
    Ok(chunks)
}

fn read_simple(file: &[u8], chunks: &[Chunk]) -> Result<WebPImage> {
    let Some(image) = chunks.iter().find(|chunk| chunk.is_image()) else {
        return Err(invalid_data("The WebP file holds no VP8 or VP8L chunk."));
    };
    let (pixels, compression) = decode_bitstream(file, image, None)?;
    let info = WebPInfo {
        canvas_width: pixels.width,
        canvas_height: pixels.height,
        alpha_flag: pixels.has_alpha(),
        is_animated: false,
        background_bgra: None,
        icc_profile: None,
        exif: None,
        xmp: None,
    };
    Ok(WebPImage {
        still: Some(pixels),
        animation: None,
        info,
        controls: Vec::new(),
        still_compression: Some(compression),
    })
}

fn read_still_extended(file: &[u8], chunks: &[Chunk], info: WebPInfo) -> Result<WebPImage> {
    let Some(image) = chunks.iter().find(|chunk| chunk.is_image()) else {
        return Err(invalid_data("The WebP file holds no VP8 or VP8L chunk."));
    };
    let alpha = chunks.iter().find(|chunk| chunk.is(b"ALPH"));
    let (pixels, compression) = decode_bitstream(file, image, alpha)?;
    if pixels.width != info.canvas_width || pixels.height != info.canvas_height {
        return Err(invalid_data(format!(
            "The image is {}x{} but the VP8X canvas is {}x{}.",
            pixels.width, pixels.height, info.canvas_width, info.canvas_height
        )));
    }
    Ok(WebPImage {
        still: Some(pixels),
        animation: None,
        info,
        controls: Vec::new(),
        still_compression: Some(compression),
    })
}

fn read_animation(file: &[u8], chunks: &[Chunk], mut info: WebPInfo) -> Result<WebPImage> {
    let Some(animation) = chunks.iter().find(|chunk| chunk.is(b"ANIM")) else {
        return Err(invalid_data("An animated WebP has no ANIM chunk."));
    };
    if animation.length < ANIMATION_HEADER_BYTES {
        return Err(invalid_data(format!(
            "The ANIM chunk holds {} bytes, not {ANIMATION_HEADER_BYTES}.",
            animation.length
        )));
    }
    let at = animation.start;
    let background = u32::from_le_bytes([file[at], file[at + 1], file[at + 2], file[at + 3]]);
    let loop_count = u16::from_le_bytes([file[at + 4], file[at + 5]]) as u32;
    info.background_bgra = Some(background);

    let width = info.canvas_width;
    let height = info.canvas_height;
    let mut canvas = vec![0u8; width * height * RGBA_BYTES];
    let mut frames: Vec<AnimationFrame> = Vec::new();
    let mut controls: Vec<WebPFrameControl> = Vec::new();
    let mut previous: Option<WebPFrameControl> = None;
    let mut previous_was_key_frame = false;
    for frame_chunk in chunks.iter().filter(|chunk| chunk.is(b"ANMF")) {
        let index = frames.len();
        if frame_chunk.length < FRAME_HEADER_BYTES {
            return Err(invalid_data(format!(
                "Frame {index} holds {} bytes, not even its {FRAME_HEADER_BYTES} byte header.",
                frame_chunk.length
            )));
        }
        let header = &file[frame_chunk.start..frame_chunk.start + FRAME_HEADER_BYTES];
        let x = read_uint24(header) * 2;
        let y = read_uint24(&header[3..]) * 2;
        let frame_width = read_uint24(&header[6..]) + 1;
        let frame_height = read_uint24(&header[9..]) + 1;
        let duration = read_uint24(&header[12..]);
        let flags = header[15];
        if x + frame_width > width || y + frame_height > height {
            return Err(invalid_data(format!(
                "Frame {index} is {frame_width}x{frame_height} at ({x}, {y}), outside the {width}x{height} canvas."
            )));
        }
        let frame_data = read_chunks(
            file,
            frame_chunk.start + FRAME_HEADER_BYTES,
            frame_chunk.start + frame_chunk.length,
        )?;
        let Some(image) = frame_data.iter().find(|chunk| chunk.is_image()) else {
            return Err(invalid_data(format!(
                "Frame {index} holds no VP8 or VP8L chunk."
            )));
        };
        let alpha = frame_data.iter().find(|chunk| chunk.is(b"ALPH"));
        let (pixels, compression) = decode_bitstream(file, image, alpha)?;
        if pixels.width != frame_width || pixels.height != frame_height {
            return Err(invalid_data(format!(
                "Frame {index} says {frame_width}x{frame_height} but its image is {}x{}.",
                pixels.width, pixels.height
            )));
        }
        let control = WebPFrameControl {
            x,
            y,
            width: frame_width,
            height: frame_height,
            duration_milliseconds: duration,
            blend: flags & 2 == 0,
            dispose_to_background: flags & 1 != 0,
            compression,
            has_alpha_chunk: alpha.is_some(),
        };

        let key_frame = is_key_frame(
            &control,
            pixels.has_alpha(),
            previous.as_ref(),
            previous_was_key_frame,
            (width, height),
        );
        let cleared = previous.filter(|earlier| earlier.dispose_to_background);
        if let Some(earlier) = &cleared {
            clear_rectangle(&mut canvas, width, earlier);
        }
        composite(
            &mut canvas,
            width,
            &pixels,
            &control,
            control.blend && !key_frame,
            cleared.as_ref(),
        )?;
        frames.push(AnimationFrame {
            canvas: PixelImage::from_samples(width, height, PixelLayout::Rgba, 8, canvas.clone())?,
            delay: FrameDelay::from_milliseconds(duration as i64)?,
        });
        controls.push(control);
        previous = Some(control);
        previous_was_key_frame = key_frame;
    }
    if frames.is_empty() {
        return Err(invalid_data("An animated WebP holds no frame."));
    }
    Ok(WebPImage {
        still: None,
        animation: Some(AnimatedImage::new(
            frames,
            loop_count,
            ImageFileFormat::WebP,
            None,
        )?),
        info,
        controls,
        still_compression: None,
    })
}

fn clear_rectangle(canvas: &mut [u8], canvas_width: usize, control: &WebPFrameControl) {
    for row in 0..control.height {
        let from = ((control.y + row) * canvas_width + control.x) * RGBA_BYTES;
        canvas[from..from + control.width * RGBA_BYTES].fill(0);
    }
}

// libwebp's rule for a frame it decodes onto an already cleared canvas without blending.
fn is_key_frame(
    control: &WebPFrameControl,
    has_alpha: bool,
    previous: Option<&WebPFrameControl>,
    previous_was_key_frame: bool,
    canvas: (usize, usize),
) -> bool {
    let Some(earlier) = previous else {
        return true;
    };
    if (!has_alpha || !control.blend) && is_full_frame(control, canvas) {
        return true;
    }
    earlier.dispose_to_background && (is_full_frame(earlier, canvas) || previous_was_key_frame)
}

fn is_full_frame(control: &WebPFrameControl, canvas: (usize, usize)) -> bool {
    control.width == canvas.0 && control.height == canvas.1
}

fn inside_rectangle(rectangle: Option<&WebPFrameControl>, x: usize, y: usize) -> bool {
    rectangle.is_some_and(|area| {
        x >= area.x && x < area.x + area.width && y >= area.y && y < area.y + area.height
    })
}

// The blend is libwebp's integer one on straight alpha, copying instead where libwebp does.
fn composite(
    canvas: &mut [u8],
    canvas_width: usize,
    frame: &PixelImage,
    control: &WebPFrameControl,
    blend: bool,
    cleared: Option<&WebPFrameControl>,
) -> Result<()> {
    let converted;
    let source: &[u8] = if frame.layout == PixelLayout::Rgba {
        &frame.samples
    } else {
        converted = to_rgba(frame);
        &converted
    };
    for row in 0..control.height {
        for column in 0..control.width {
            let from = (row * control.width + column) * RGBA_BYTES;
            let to = ((control.y + row) * canvas_width + control.x + column) * RGBA_BYTES;
            if !blend || inside_rectangle(cleared, control.x + column, control.y + row) {
                canvas[to..to + RGBA_BYTES].copy_from_slice(&source[from..from + RGBA_BYTES]);
                continue;
            }
            blend_pixel(source, from, canvas, to);
        }
    }
    Ok(())
}

fn blend_pixel(source: &[u8], from: usize, canvas: &mut [u8], to: usize) {
    let source_alpha = source[from + 3] as i32;
    if source_alpha == 255 {
        canvas[to..to + RGBA_BYTES].copy_from_slice(&source[from..from + RGBA_BYTES]);
        return;
    }
    if source_alpha == 0 {
        return;
    }
    let destination_factor = (canvas[to + 3] as i32 * (256 - source_alpha)) >> 8;
    let blended_alpha = source_alpha + destination_factor;
    let scale = (1 << 24) / blended_alpha;
    for channel in 0..3 {
        let mixed = source[from + channel] as i32 * source_alpha
            + canvas[to + channel] as i32 * destination_factor;
        canvas[to + channel] = (mixed.wrapping_mul(scale) >> 24) as u8;
    }
    canvas[to + 3] = blended_alpha as u8;
}

fn to_rgba(image: &PixelImage) -> Vec<u8> {
    let mut rgba = vec![0u8; image.width * image.height * RGBA_BYTES];
    for pixel in 0..image.width * image.height {
        rgba[pixel * RGBA_BYTES..pixel * RGBA_BYTES + 3]
            .copy_from_slice(&image.samples[pixel * 3..pixel * 3 + 3]);
        rgba[pixel * RGBA_BYTES + 3] = 255;
    }
    rgba
}

// Decodes one VP8 or VP8L chunk, with the ALPH chunk that goes with a lossy one.
fn decode_bitstream(
    file: &[u8],
    image: &Chunk,
    alpha: Option<&Chunk>,
) -> Result<(PixelImage, WebPCompression)> {
    if image.is(b"VP8L") {
        let decoded = decode_lossless(file, image.start, image.length)?;
        let pixels = argb_to_pixels(
            &decoded.argb,
            decoded.width,
            decoded.height,
            decoded.alpha_hint,
        )?;
        return Ok((pixels, WebPCompression::Lossless));
    }
    let alpha_decoder = alpha.map(|chunk| {
        move |width: usize, height: usize| decode_alpha_plane(file, chunk, width, height)
    });
    let pixels = decode_lossy(
        file,
        image.start,
        image.length,
        alpha_decoder
            .as_ref()
            .map(|decoder| decoder as &dyn Fn(usize, usize) -> Result<Vec<u8>>),
    )?;
    Ok((pixels, WebPCompression::Lossy))
}

fn argb_to_pixels(
    argb: &[u32],
    width: usize,
    height: usize,
    alpha_hint: bool,
) -> Result<PixelImage> {
    let keep_alpha = alpha_hint || argb.iter().any(|&pixel| pixel >> 24 != 0xFF);
    let channels = if keep_alpha { 4 } else { 3 };
    let mut samples = vec![0u8; width * height * channels];
    for (index, &pixel) in argb.iter().enumerate() {
        samples[index * channels] = (pixel >> 16) as u8;
        samples[index * channels + 1] = (pixel >> 8) as u8;
        samples[index * channels + 2] = pixel as u8;
        if keep_alpha {
            samples[index * channels + 3] = (pixel >> 24) as u8;
        }
    }
    let layout = if keep_alpha {
        PixelLayout::Rgba
    } else {
        PixelLayout::Rgb
    };
    PixelImage::from_samples(width, height, layout, 8, samples)
}

// Applies the ALPH filter, a prediction from the pixels already restored.
fn unfilter_alpha(plane: &mut [u8], width: usize, height: usize, filter: usize) {
    if filter == 0 {
        return;
    }
    for y in 0..height {
        for x in 0..width {
            let index = y * width + x;
            let predicted = if y == 0 {
                if x == 0 {
                    0
                } else {
                    plane[index - 1]
                }
            } else if x == 0 {
                plane[index - width]
            } else {
                let left = plane[index - 1] as i32;
                let top = plane[index - width] as i32;
                match filter {
                    1 => left as u8,
                    2 => top as u8,
                    _ => (left + top - plane[index - width - 1] as i32).clamp(0, 255) as u8,
                }
            };
            plane[index] = plane[index].wrapping_add(predicted);
        }
    }
}

// Reads an ALPH chunk into one alpha byte per pixel.
fn decode_alpha_plane(file: &[u8], alpha: &Chunk, width: usize, height: usize) -> Result<Vec<u8>> {
    if alpha.length < 1 {
        return Err(invalid_data("The ALPH chunk is empty."));
    }
    let header = file[alpha.start];
    let compression = header & 3;
    let filter = ((header >> 2) & 3) as usize;
    let mut plane = vec![0u8; width * height];
    if compression == 0 {
        if alpha.length - 1 < plane.len() {
            return Err(invalid_data(format!(
                "The ALPH chunk holds {} alpha bytes for {} pixels.",
                alpha.length - 1,
                plane.len()
            )));
        }
        let plane_length = plane.len();
        plane.copy_from_slice(&file[alpha.start + 1..alpha.start + 1 + plane_length]);
    } else if compression == 1 {
        let mut bits = LosslessBits::new(file, alpha.start + 1, alpha.start + alpha.length);
        let argb = decode_lossless_image(&mut bits, width, height)?;
        for (slot, pixel) in plane.iter_mut().zip(argb) {
            *slot = (pixel >> 8) as u8;
        }
    } else {
        return Err(invalid_data(format!(
            "The ALPH chunk uses compression method {compression}."
        )));
    }
    unfilter_alpha(&mut plane, width, height, filter);
    Ok(plane)
}
