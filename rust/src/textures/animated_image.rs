use std::fmt::{self, Display};
use std::ops::Range;

use super::image_file::ImageFileFormat;
use super::pixel_image::PixelImage;
use crate::error::{invalid_argument, invalid_operation, Result};

// Exact, so frames timed in milliseconds, centiseconds or any fraction add up without drift.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FrameDelay {
    pub numerator: i64,
    pub denominator: i64,
}

impl FrameDelay {
    pub const ZERO: FrameDelay = FrameDelay {
        numerator: 0,
        denominator: 1,
    };

    pub fn new(numerator: i64, denominator: i64) -> Result<FrameDelay> {
        if numerator < 0 {
            return Err(invalid_argument(format!(
                "numerator must be non-negative, got {numerator}."
            )));
        }
        if denominator <= 0 {
            return Err(invalid_argument(format!(
                "denominator must be positive, got {denominator}."
            )));
        }
        let divisor = greatest_common_divisor(numerator, denominator);
        Ok(FrameDelay {
            numerator: numerator / divisor,
            denominator: denominator / divisor,
        })
    }

    pub fn from_milliseconds(milliseconds: i64) -> Result<FrameDelay> {
        FrameDelay::new(milliseconds, 1000)
    }

    pub fn from_centiseconds(centiseconds: i64) -> Result<FrameDelay> {
        FrameDelay::new(centiseconds, 100)
    }

    pub fn seconds(self) -> f64 {
        self.numerator as f64 / self.denominator as f64
    }

    pub fn plus(self, other: FrameDelay) -> Result<FrameDelay> {
        let overflow = || invalid_operation("Arithmetic operation resulted in an overflow.");
        let shared = greatest_common_divisor(self.denominator, other.denominator);
        let denominator = (self.denominator / shared)
            .checked_mul(other.denominator)
            .ok_or_else(overflow)?;
        let left = self
            .numerator
            .checked_mul(denominator / self.denominator)
            .ok_or_else(overflow)?;
        let right = other
            .numerator
            .checked_mul(denominator / other.denominator)
            .ok_or_else(overflow)?;
        FrameDelay::new(left.checked_add(right).ok_or_else(overflow)?, denominator)
    }
}

impl Display for FrameDelay {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.denominator == 1 {
            write!(formatter, "{} s", self.numerator)
        } else {
            write!(formatter, "{}/{} s", self.numerator, self.denominator)
        }
    }
}

// A frame's rectangle within a canvas of row-major pixels.
#[derive(Clone, Copy)]
pub(super) struct Region {
    pub(super) x: usize,
    pub(super) y: usize,
    pub(super) width: usize,
    pub(super) height: usize,
    pub(super) canvas_width: usize,
    pub(super) pixel_bytes: usize,
}

impl Region {
    fn rows(self) -> impl Iterator<Item = Range<usize>> {
        let row_bytes = self.width * self.pixel_bytes;
        (self.y..self.y + self.height).map(move |row| {
            let start = (row * self.canvas_width + self.x) * self.pixel_bytes;
            start..start + row_bytes
        })
    }

    pub(super) fn copy(self, canvas: &[u8]) -> Vec<u8> {
        let mut copy = Vec::with_capacity(self.width * self.height * self.pixel_bytes);
        for row in self.rows() {
            copy.extend_from_slice(&canvas[row]);
        }
        copy
    }

    pub(super) fn restore(self, canvas: &mut [u8], copy: &[u8]) {
        for (row, saved) in self
            .rows()
            .zip(copy.chunks_exact(self.width * self.pixel_bytes))
        {
            canvas[row].copy_from_slice(saved);
        }
    }

    pub(super) fn clear(self, canvas: &mut [u8]) {
        for row in self.rows() {
            canvas[row].fill(0);
        }
    }
}

fn greatest_common_divisor(first: i64, second: i64) -> i64 {
    let (mut larger, mut smaller) = (first, second);
    while smaller != 0 {
        (larger, smaller) = (smaller, larger % smaller);
    }
    larger
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AnimationFrame {
    pub canvas: PixelImage,
    pub delay: FrameDelay,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FrameTiming {
    pub index: usize,
    pub start: FrameDelay,
    pub delay: FrameDelay,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FrameTimingTable {
    pub frames: Vec<FrameTiming>,
    pub total: FrameDelay,
}

// Frames arrive composited onto the full canvas, so disposal and blending stay in the decoders.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AnimatedImage {
    pub width: usize,
    pub height: usize,
    pub frames: Vec<AnimationFrame>,
    // 0 plays forever, as APNG, GIF and WebP all write it.
    pub loop_count: u32,
    pub source: ImageFileFormat,
    // An APNG's IDAT image outside the animation, shown only where animation is not supported.
    pub still_fallback: Option<PixelImage>,
}

impl AnimatedImage {
    pub fn new(
        frames: Vec<AnimationFrame>,
        loop_count: u32,
        source: ImageFileFormat,
        still_fallback: Option<PixelImage>,
    ) -> Result<AnimatedImage> {
        let Some(first_frame) = frames.first() else {
            return Err(invalid_argument(
                "An animated image has at least one frame.",
            ));
        };
        let first = &first_frame.canvas;
        for (index, frame) in frames.iter().enumerate().skip(1) {
            let canvas = &frame.canvas;
            if canvas.width != first.width
                || canvas.height != first.height
                || canvas.layout != first.layout
                || canvas.bit_depth != first.bit_depth
            {
                return Err(invalid_argument(format!(
                    "Frame {index} is {}x{} {} {}-bit; frame 0 is {}x{} {} {}-bit.",
                    canvas.width,
                    canvas.height,
                    canvas.layout.name(),
                    canvas.bit_depth,
                    first.width,
                    first.height,
                    first.layout.name(),
                    first.bit_depth
                )));
            }
        }
        Ok(AnimatedImage {
            width: first.width,
            height: first.height,
            frames,
            loop_count,
            source,
            still_fallback,
        })
    }

    pub fn timing(&self) -> Result<FrameTimingTable> {
        let mut timings = Vec::with_capacity(self.frames.len());
        let mut start = FrameDelay::ZERO;
        for (index, frame) in self.frames.iter().enumerate() {
            timings.push(FrameTiming {
                index,
                start,
                delay: frame.delay,
            });
            start = start.plus(frame.delay).map_err(|_| {
                invalid_operation(format!(
                    "The delays do not fit 64 bits from frame {index}, whose delay is {}/{}.",
                    frame.delay.numerator, frame.delay.denominator
                ))
            })?;
        }
        Ok(FrameTimingTable {
            frames: timings,
            total: start,
        })
    }
}
