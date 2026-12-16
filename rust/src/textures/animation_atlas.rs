use std::fmt::{self, Display};

use super::animated_image::{AnimatedImage, FrameTiming, FrameTimingTable};
use super::pixel_image::PixelImage;
use crate::animations::{Animation, DiscreteTrack};
use crate::error::{invalid_argument, Error};

// The smallest grid still exceeds the texture limit, so nothing was scaled or split.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AtlasTooLarge {
    pub frames: usize,
    pub frame_width: usize,
    pub frame_height: usize,
    pub columns: usize,
    pub rows: usize,
    pub max_side: usize,
}

impl Display for AtlasTooLarge {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            formatter,
            "{} frames of {}x{} need at least a {}x{} grid, {}x{} pixels, and the texture limit is {} on each side. Nothing was scaled or split.",
            self.frames,
            self.frame_width,
            self.frame_height,
            self.columns,
            self.rows,
            self.columns * self.frame_width,
            self.rows * self.frame_height,
            self.max_side
        )
    }
}

#[derive(Debug)]
pub enum AtlasError {
    TooLarge(AtlasTooLarge),
    Failed(Error),
}

impl Display for AtlasError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            AtlasError::TooLarge(refusal) => refusal.fmt(formatter),
            AtlasError::Failed(error) => error.fmt(formatter),
        }
    }
}

impl std::error::Error for AtlasError {}

impl From<Error> for AtlasError {
    fn from(error: Error) -> Self {
        AtlasError::Failed(error)
    }
}

// One gradient step: from position seconds on, the frame is frame.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct AtlasStep {
    pub position: f32,
    pub frame: usize,
}

// Frames run row-major from the top-left cell, the order UVAtlasAnimator counts in.
#[derive(Clone, Debug)]
pub struct AnimationAtlas {
    pub image: PixelImage,
    pub columns: usize,
    pub rows: usize,
    pub frame_width: usize,
    pub frame_height: usize,
    pub timing: FrameTimingTable,
    pub loop_count: u32,
}

// The largest side Texture2DVariantDescriptor accepts.
pub const ENGINE_MAX_SIDE: usize = 16384;

impl AnimationAtlas {
    pub fn frame_count(&self) -> usize {
        self.timing.frames.len()
    }

    pub fn pack(
        animation: &AnimatedImage,
        max_side: usize,
    ) -> std::result::Result<AnimationAtlas, AtlasError> {
        if max_side < 1 {
            return Err(
                invalid_argument(format!("maxSide must be at least 1, got {max_side}.")).into(),
            );
        }
        let frames = animation.frames.len();
        let (frame_width, frame_height) = (animation.width, animation.height);
        let Some((columns, rows)) = smallest_grid(frames, frame_width, frame_height, max_side)
        else {
            let (columns, rows) =
                smallest_grid(frames, frame_width, frame_height, usize::MAX).unwrap_or((1, 1));
            return Err(AtlasError::TooLarge(AtlasTooLarge {
                frames,
                frame_width,
                frame_height,
                columns,
                rows,
                max_side,
            }));
        };
        let first = &animation.frames[0].canvas;
        let mut atlas = PixelImage::new(
            columns * frame_width,
            rows * frame_height,
            first.layout,
            first.bit_depth,
        )?;
        let frame_stride = first.stride();
        let atlas_stride = atlas.stride();
        for (index, frame) in animation.frames.iter().enumerate() {
            let left = index % columns * frame_stride;
            let top = index / columns * frame_height;
            for row in 0..frame_height {
                let target = (top + row) * atlas_stride + left;
                atlas.samples[target..target + frame_stride]
                    .copy_from_slice(&frame.canvas.samples[row * frame_stride..][..frame_stride]);
            }
        }
        Ok(AnimationAtlas {
            image: atlas,
            columns,
            rows,
            frame_width,
            frame_height,
            timing: animation.timing()?,
            loop_count: animation.loop_count,
        })
    }

    // Steps at each frame's start, skipping zero-delay frames, which are never on screen.
    pub fn gradient_steps(&self) -> Vec<AtlasStep> {
        self.shown()
            .map(|frame| AtlasStep {
                position: frame.start.seconds() as f32,
                frame: frame.index,
            })
            .collect()
    }

    // A discrete int track keyed at each shown frame's start, for UVAtlasAnimator.Frame.
    pub fn anim_x_clip(
        &self,
        name: &str,
        node: &str,
        property: &str,
    ) -> crate::error::Result<Animation> {
        let mut track = DiscreteTrack::<i32> {
            node: node.to_owned(),
            property: property.to_owned(),
            keyframes: Vec::new(),
        };
        for frame in self.shown() {
            track.insert(frame.start.seconds() as f32, frame.index as i32)?;
        }
        Ok(Animation {
            name: name.to_owned(),
            global_duration: self.timing.total.seconds() as f32,
            tracks: vec![Box::new(track)],
        })
    }

    fn shown(&self) -> impl Iterator<Item = &FrameTiming> {
        self.timing
            .frames
            .iter()
            .filter(|frame| frame.delay.numerator != 0)
    }
}

// The grid with the shortest longer side, then the fewest empty cells.
fn smallest_grid(
    frames: usize,
    frame_width: usize,
    frame_height: usize,
    max_side: usize,
) -> Option<(usize, usize)> {
    let mut best = None;
    let (mut best_side, mut best_empty) = (u128::MAX, u128::MAX);
    for columns in 1..=frames {
        let rows = frames.div_ceil(columns);
        let width = columns as u128 * frame_width as u128;
        let height = rows as u128 * frame_height as u128;
        if width > max_side as u128 || height > max_side as u128 {
            continue;
        }
        let side = width.max(height);
        let empty = (columns * rows - frames) as u128;
        if side > best_side || side == best_side && empty >= best_empty {
            continue;
        }
        (best, best_side, best_empty) = (Some((columns, rows)), side, empty);
    }
    best
}
