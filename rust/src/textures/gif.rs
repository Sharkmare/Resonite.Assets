use super::animated_image::{AnimatedImage, AnimationFrame, FrameDelay};
use super::image_file::ImageFileFormat;
use super::pixel_image::{PixelImage, PixelLayout};
use super::MAX_ARRAY_BYTES;
use crate::error::{invalid_data, Result};

const HEADER_BYTES: usize = 6;
const SCREEN_DESCRIPTOR_BYTES: usize = 7;
const EXTENSION_INTRODUCER: u8 = 0x21;
const IMAGE_SEPARATOR: u8 = 0x2C;
const TRAILER: u8 = 0x3B;
const GRAPHIC_CONTROL_LABEL: u8 = 0xF9;
const COMMENT_LABEL: u8 = 0xFE;
const APPLICATION_LABEL: u8 = 0xFF;
const GRAPHIC_CONTROL_BYTES: usize = 4;
const IMAGE_DESCRIPTOR_BYTES: usize = 9;
const APPLICATION_IDENTIFIER_BYTES: usize = 11;
const RGB_BYTES: usize = 3;
const RGBA_BYTES: usize = 4;
const INTERLACE_STARTS: [usize; 4] = [0, 4, 2, 1];
const INTERLACE_STEPS: [usize; 4] = [8, 8, 4, 2];
const MAX_CODE_BITS: usize = 12;
const MAX_CODES: usize = 1 << MAX_CODE_BITS;
const MINIMUM_CODE_SIZE: usize = 2;
const MAXIMUM_CODE_SIZE: usize = 8;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GifDispose {
    Unspecified = 0,
    DoNotDispose = 1,
    RestoreToBackground = 2,
    RestoreToPrevious = 3,
}

// One image descriptor with the graphic control extension before it, as the file stores them.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct GifFrameControl {
    pub x: usize,
    pub y: usize,
    pub width: usize,
    pub height: usize,
    pub interlaced: bool,
    pub delay_centiseconds: u16,
    pub dispose_value: u8,
    pub transparent_index: Option<u8>,
    pub user_input: bool,
    pub local_palette: bool,
}

impl GifFrameControl {
    // Values 4 to 7 are undefined by the specification, and read as Unspecified.
    pub fn dispose(&self) -> GifDispose {
        match self.dispose_value {
            1 => GifDispose::DoNotDispose,
            2 => GifDispose::RestoreToBackground,
            3 => GifDispose::RestoreToPrevious,
            _ => GifDispose::Unspecified,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct GifInfo {
    pub version: String,
    pub width: usize,
    pub height: usize,
    pub background_index: u8,
    pub pixel_aspect_ratio: u8,
    pub global_palette: Option<Vec<u8>>,
    pub netscape_loop_count: Option<u16>,
    pub comments: Vec<String>,
}

#[derive(Clone, Debug)]
pub struct GifImage {
    pub animation: AnimatedImage,
    pub info: GifInfo,
    pub controls: Vec<GifFrameControl>,
}

pub fn is_gif(bytes: &[u8]) -> bool {
    bytes.starts_with(b"GIF87a") || bytes.starts_with(b"GIF89a")
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<GifImage> {
    read(&std::fs::read(path)?)
}

#[derive(Clone, Copy, Default)]
struct GraphicControl {
    dispose_value: u8,
    user_input: bool,
    transparent_index: Option<u8>,
    delay_centiseconds: u16,
}

struct Reader<'a> {
    file: &'a [u8],
    position: usize,
}

impl<'a> Reader<'a> {
    fn at_end(&self) -> bool {
        self.position >= self.file.len()
    }

    fn take(&mut self, count: usize, what: &str) -> Result<&'a [u8]> {
        if self.position + count > self.file.len() {
            return Err(invalid_data(format!(
                "The file ends inside {what}, at byte {}.",
                self.file.len()
            )));
        }
        let bytes = &self.file[self.position..self.position + count];
        self.position += count;
        Ok(bytes)
    }

    // The next data sub-block, or an empty one at the terminator.
    fn sub_block(&mut self, what: &str) -> Result<&'a [u8]> {
        let length = self.take(1, what)?[0] as usize;
        self.take(length, what)
    }

    fn skip_sub_blocks(&mut self) -> Result<()> {
        while !self.sub_block("a data sub-block")?.is_empty() {}
        Ok(())
    }

    fn join_sub_blocks(&mut self, what: &str) -> Result<Vec<u8>> {
        let mut joined = Vec::new();
        loop {
            let block = self.sub_block(what)?;
            if block.is_empty() {
                return Ok(joined);
            }
            joined.extend_from_slice(block);
        }
    }
}

fn little_u16(bytes: &[u8], at: usize) -> u16 {
    u16::from_le_bytes([bytes[at], bytes[at + 1]])
}

// With no NETSCAPE loop extension a GIF plays once, and N repeats mean N + 1 plays.
pub fn read(file: &[u8]) -> Result<GifImage> {
    if !is_gif(file) {
        return Err(invalid_data(
            "The file does not start with GIF87a or GIF89a.",
        ));
    }
    let mut reader = Reader {
        file,
        position: HEADER_BYTES,
    };
    let screen = reader.take(SCREEN_DESCRIPTOR_BYTES, "the logical screen descriptor")?;
    let width = little_u16(screen, 0) as usize;
    let height = little_u16(screen, 2) as usize;
    let packed = screen[4];
    if width == 0 || height == 0 {
        return Err(invalid_data(format!(
            "The logical screen is {width}x{height}."
        )));
    }
    if width as u64 * height as u64 * RGBA_BYTES as u64 > MAX_ARRAY_BYTES {
        return Err(invalid_data(format!(
            "The logical screen at byte {HEADER_BYTES} is {width}x{height}, too large for one RGBA canvas."
        )));
    }
    let global_palette = if packed & 0x80 != 0 {
        Some(
            reader
                .take(RGB_BYTES << ((packed & 7) + 1), "the global colour table")?
                .to_vec(),
        )
    } else {
        None
    };

    let mut comments = Vec::new();
    let mut frames = Vec::new();
    let mut controls = Vec::new();
    let mut canvas = vec![0u8; width * height * RGBA_BYTES];
    let mut loop_count: Option<u16> = None;
    let mut pending: Option<GraphicControl> = None;
    let mut saw_trailer = false;
    while !reader.at_end() && !saw_trailer {
        let introducer_at = reader.position;
        let introducer = reader.take(1, "a block")?[0];
        match introducer {
            TRAILER => saw_trailer = true,
            EXTENSION_INTRODUCER => {
                let label = reader.take(1, "an extension label")?[0];
                match label {
                    GRAPHIC_CONTROL_LABEL => {
                        let block = reader.sub_block("a graphic control extension")?;
                        if block.len() != GRAPHIC_CONTROL_BYTES {
                            return Err(invalid_data(format!(
                                "The graphic control extension at byte {introducer_at} holds {} bytes, not {GRAPHIC_CONTROL_BYTES}.",
                                block.len()
                            )));
                        }
                        pending = Some(GraphicControl {
                            dispose_value: (block[0] >> 2) & 7,
                            user_input: block[0] & 2 != 0,
                            transparent_index: (block[0] & 1 != 0).then_some(block[3]),
                            delay_centiseconds: little_u16(block, 1),
                        });
                        reader.skip_sub_blocks()?;
                    }
                    COMMENT_LABEL => {
                        let text = reader.join_sub_blocks("a comment")?;
                        comments.push(text.iter().map(|&byte| byte as char).collect());
                    }
                    APPLICATION_LABEL => {
                        let identifier = reader.sub_block("an application extension")?;
                        let data = reader.join_sub_blocks("an application extension")?;
                        if identifier.len() == APPLICATION_IDENTIFIER_BYTES
                            && data.len() >= 3
                            && data[0] == 1
                            && (identifier.starts_with(b"NETSCAPE2.0")
                                || identifier.starts_with(b"ANIMEXTS1.0"))
                        {
                            loop_count = Some(little_u16(&data, 1));
                        }
                    }
                    _ => reader.skip_sub_blocks()?,
                }
            }
            IMAGE_SEPARATOR => {
                let control = pending.take().unwrap_or_default();
                let frame = read_frame(
                    &mut reader,
                    frames.len(),
                    (width, height),
                    global_palette.as_deref(),
                    control,
                    &mut canvas,
                    &mut controls,
                )?;
                frames.push(frame);
            }
            _ => {
                return Err(invalid_data(format!(
                    "Byte {introducer_at} is 0x{introducer:02X}, not a block introducer."
                )));
            }
        }
    }
    if frames.is_empty() {
        return Err(invalid_data("The file holds no image."));
    }
    let info = GifInfo {
        version: file[3..6].iter().map(|&byte| byte as char).collect(),
        width,
        height,
        background_index: screen[5],
        pixel_aspect_ratio: screen[6],
        global_palette,
        netscape_loop_count: loop_count,
        comments,
    };
    let plays = match loop_count {
        None => 1,
        Some(0) => 0,
        Some(repeats) => repeats as u32 + 1,
    };
    Ok(GifImage {
        animation: AnimatedImage::new(frames, plays, ImageFileFormat::Gif, None)?,
        info,
        controls,
    })
}

fn read_frame(
    reader: &mut Reader,
    index: usize,
    screen: (usize, usize),
    global_palette: Option<&[u8]>,
    control: GraphicControl,
    canvas: &mut [u8],
    controls: &mut Vec<GifFrameControl>,
) -> Result<AnimationFrame> {
    let (width, height) = screen;
    let descriptor = reader.take(IMAGE_DESCRIPTOR_BYTES, "an image descriptor")?;
    let x = little_u16(descriptor, 0) as usize;
    let y = little_u16(descriptor, 2) as usize;
    let frame_width = little_u16(descriptor, 4) as usize;
    let frame_height = little_u16(descriptor, 6) as usize;
    let packed = descriptor[8];
    if frame_width == 0 || frame_height == 0 || x + frame_width > width || y + frame_height > height
    {
        return Err(invalid_data(format!(
            "Frame {index} is {frame_width}x{frame_height} at ({x}, {y}), outside the {width}x{height} logical screen."
        )));
    }
    let local = packed & 0x80 != 0;
    let interlaced = packed & 0x40 != 0;
    let palette = if local {
        Some(reader.take(RGB_BYTES << ((packed & 7) + 1), "a local colour table")?)
    } else {
        global_palette
    };
    let Some(palette) = palette else {
        return Err(invalid_data(format!(
            "Frame {index} has no local colour table and the file has no global one."
        )));
    };
    let minimum_code_size = reader.take(1, "the LZW minimum code size")?[0] as usize;
    let image_data = reader.join_sub_blocks("the image data")?;
    let indices = decode_lzw(
        &image_data,
        minimum_code_size,
        frame_width * frame_height,
        index,
    )?;
    let palette_size = palette.len() / RGB_BYTES;
    let frame_control = GifFrameControl {
        x,
        y,
        width: frame_width,
        height: frame_height,
        interlaced,
        delay_centiseconds: control.delay_centiseconds,
        dispose_value: control.dispose_value,
        transparent_index: control.transparent_index,
        user_input: control.user_input,
        local_palette: local,
    };
    controls.push(frame_control);

    let dispose = frame_control.dispose();
    let before = (dispose == GifDispose::RestoreToPrevious)
        .then(|| copy_region(canvas, width, x, y, frame_width, frame_height));
    for row in 0..frame_height {
        let canvas_row = y + if interlaced {
            interlaced_row(row, frame_height)
        } else {
            row
        };
        for column in 0..frame_width {
            let palette_index = indices[row * frame_width + column];
            if Some(palette_index) == control.transparent_index {
                continue;
            }
            if palette_index as usize >= palette_size {
                return Err(invalid_data(format!(
                    "Frame {index} uses colour {palette_index}, and its table holds {palette_size}."
                )));
            }
            let to = (canvas_row * width + x + column) * RGBA_BYTES;
            let from = palette_index as usize * RGB_BYTES;
            canvas[to..to + RGB_BYTES].copy_from_slice(&palette[from..from + RGB_BYTES]);
            canvas[to + 3] = u8::MAX;
        }
    }
    let snapshot = PixelImage::from_samples(width, height, PixelLayout::Rgba, 8, canvas.to_vec())?;
    if dispose == GifDispose::RestoreToBackground {
        clear_region(canvas, width, x, y, frame_width, frame_height);
    } else if let Some(before) = before {
        restore_region(canvas, width, x, y, frame_width, &before);
    }
    Ok(AnimationFrame {
        canvas: snapshot,
        delay: FrameDelay::from_centiseconds(control.delay_centiseconds as i64)?,
    })
}

// Interlaced rows arrive as four passes, from rows 0, 4, 2 and 1 in steps of 8, 8, 4 and 2.
fn interlaced_row(stored_row: usize, height: usize) -> usize {
    let mut remaining = stored_row;
    for pass in 0..INTERLACE_STARTS.len() {
        let rows_in_pass = (height + INTERLACE_STEPS[pass] - 1)
            .saturating_sub(INTERLACE_STARTS[pass])
            / INTERLACE_STEPS[pass];
        if remaining < rows_in_pass {
            return INTERLACE_STARTS[pass] + remaining * INTERLACE_STEPS[pass];
        }
        remaining -= rows_in_pass;
    }
    unreachable!("the stored row lies past the last pass")
}

fn copy_region(
    canvas: &[u8],
    canvas_width: usize,
    x: usize,
    y: usize,
    width: usize,
    height: usize,
) -> Vec<u8> {
    let row_bytes = width * RGBA_BYTES;
    let mut copy = Vec::with_capacity(row_bytes * height);
    for row in 0..height {
        let at = ((y + row) * canvas_width + x) * RGBA_BYTES;
        copy.extend_from_slice(&canvas[at..at + row_bytes]);
    }
    copy
}

fn restore_region(
    canvas: &mut [u8],
    canvas_width: usize,
    x: usize,
    y: usize,
    width: usize,
    copy: &[u8],
) {
    let row_bytes = width * RGBA_BYTES;
    for (row, saved) in copy.chunks_exact(row_bytes).enumerate() {
        let at = ((y + row) * canvas_width + x) * RGBA_BYTES;
        canvas[at..at + row_bytes].copy_from_slice(saved);
    }
}

fn clear_region(
    canvas: &mut [u8],
    canvas_width: usize,
    x: usize,
    y: usize,
    width: usize,
    height: usize,
) {
    for row in 0..height {
        let at = ((y + row) * canvas_width + x) * RGBA_BYTES;
        canvas[at..at + width * RGBA_BYTES].fill(0);
    }
}

// Expands GIF's LZW codes into palette indices and refuses data that ends early.
fn decode_lzw(
    codes: &[u8],
    minimum_code_size: usize,
    pixel_count: usize,
    frame_index: usize,
) -> Result<Vec<u8>> {
    if !(MINIMUM_CODE_SIZE..=MAXIMUM_CODE_SIZE).contains(&minimum_code_size) {
        return Err(invalid_data(format!(
            "Frame {frame_index} has LZW minimum code size {minimum_code_size}, not {MINIMUM_CODE_SIZE} to {MAXIMUM_CODE_SIZE}."
        )));
    }
    let clear_code = 1usize << minimum_code_size;
    let end_code = clear_code + 1;
    let mut prefix = vec![0u16; MAX_CODES];
    let mut suffix = vec![0u8; MAX_CODES];
    let mut stack = vec![0u8; MAX_CODES + 1];
    let mut output = vec![0u8; pixel_count];
    let mut written = 0usize;
    let mut next_code = end_code + 1;
    let mut code_size = minimum_code_size + 1;
    let mut previous: i32 = -1;
    let mut first = 0usize;
    let mut bit_buffer: u32 = 0;
    let mut bit_count = 0usize;
    let mut position = 0usize;
    while written < pixel_count {
        while bit_count < code_size && position < codes.len() {
            bit_buffer |= (codes[position] as u32) << bit_count;
            position += 1;
            bit_count += 8;
        }
        if bit_count < code_size {
            break;
        }
        let mut code = (bit_buffer & ((1 << code_size) - 1)) as usize;
        bit_buffer >>= code_size;
        bit_count -= code_size;
        if code == clear_code {
            next_code = end_code + 1;
            code_size = minimum_code_size + 1;
            previous = -1;
            continue;
        }
        if code == end_code {
            break;
        }
        if previous < 0 {
            if code >= clear_code {
                return Err(invalid_data(format!(
                    "Frame {frame_index} starts a code run with the table code {code}."
                )));
            }
            output[written] = code as u8;
            written += 1;
            first = code;
            previous = code as i32;
            continue;
        }
        let current = code;
        let mut stack_size = 0usize;
        if code > next_code || code == next_code && next_code >= MAX_CODES {
            return Err(invalid_data(format!(
                "Frame {frame_index} uses LZW code {code} where the table ends at {next_code}."
            )));
        }
        if code == next_code {
            stack[stack_size] = first as u8;
            stack_size += 1;
            code = previous as usize;
        }
        while code >= clear_code {
            stack[stack_size] = suffix[code];
            stack_size += 1;
            code = prefix[code] as usize;
        }
        first = code;
        stack[stack_size] = code as u8;
        stack_size += 1;
        while stack_size > 0 && written < pixel_count {
            stack_size -= 1;
            output[written] = stack[stack_size];
            written += 1;
        }
        if next_code < MAX_CODES {
            prefix[next_code] = previous as u16;
            suffix[next_code] = first as u8;
            next_code += 1;
            if next_code == 1 << code_size && code_size < MAX_CODE_BITS {
                code_size += 1;
            }
        }
        previous = current as i32;
    }
    if written < pixel_count {
        return Err(invalid_data(format!(
            "Frame {frame_index} has image data for {written} of its {pixel_count} pixels."
        )));
    }
    Ok(output)
}
