import numpy as np
import pytest
from conftest import fixture_bytes

from resonite_assets import animx
from resonite_assets.animations import DiscreteTrack, Keyframe
from resonite_assets.textures import png
from resonite_assets.textures.animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from resonite_assets.textures.animation_atlas import ENGINE_MAX_SIDE, AnimationAtlas, AtlasStep, AtlasTooLargeError
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout


def numbered(frames: int, width: int, height: int, bit_depth: int, *delays: FrameDelay) -> AnimatedImage:
    listing = []
    for index in range(frames):
        canvas = PixelImage(width, height, PixelLayout.RGBA, bit_depth)
        for sample in range(len(canvas.samples)):
            canvas.samples[sample] = (index * 31 + sample + 1) & 0xFF
        listing.append(AnimationFrame(canvas, delays[index] if delays else FrameDelay.from_centiseconds(10)))
    return AnimatedImage(listing, 0, ImageFileFormat.PNG)


def test_each_frame_lands_whole_in_its_row_major_cell_from_the_top_left():
    animation = numbered(5, 3, 2, 16)
    atlas = AnimationAtlas.pack(animation)
    assert (atlas.columns, atlas.rows) == (2, 3)
    assert (atlas.image.width, atlas.image.height) == (6, 6)
    assert (atlas.image.layout, atlas.image.bit_depth) == (PixelLayout.RGBA, 16)
    for index in range(5):
        cell_x, cell_y = index % 2 * 3, index // 2 * 2
        for y in range(2):
            for x in range(3):
                for channel in range(4):
                    assert animation.frames[index].canvas.sample(x, y, channel) == atlas.image.sample(cell_x + x, cell_y + y, channel)
    for y in range(4, 6):
        for x in range(3, 6):
            for channel in range(4):
                assert atlas.image.sample(x, y, channel) == 0


@pytest.mark.parametrize("frames, width, height, columns, rows", [(1, 10, 10, 1, 1), (4, 10, 10, 2, 2), (6, 10, 10, 2, 3), (12, 40, 10, 2, 6)])
def test_the_grid_keeps_the_longer_side_shortest(frames, width, height, columns, rows):
    atlas = AnimationAtlas.pack(numbered(frames, width, height, 8))
    assert (atlas.columns, atlas.rows) == (columns, rows)


def test_an_atlas_past_the_limit_is_refused_with_its_numbers():
    with pytest.raises(AtlasTooLargeError) as refusal:
        AnimationAtlas.pack(numbered(5, 10, 10, 8), max_side=29)
    error = refusal.value
    assert (error.columns, error.rows, error.max_side) == (2, 3, 29)
    assert "5 frames of 10x10 need at least a 2x3 grid, 20x30 pixels" in str(error)
    assert "limit is 29" in str(error)
    assert AnimationAtlas.pack(numbered(5, 10, 10, 8), max_side=30).image.height == 30


def test_the_engine_limit_is_the_default():
    with pytest.raises(AtlasTooLargeError) as refusal:
        AnimationAtlas.pack(numbered(2, 16385, 1, 8))
    assert refusal.value.max_side == 16384 == ENGINE_MAX_SIDE


def test_timing_is_exact_and_steps_skip_only_zero_delay_frames():
    delays = (FrameDelay(1, 3), FrameDelay.zero(), FrameDelay(1, 7), FrameDelay.from_milliseconds(250))
    atlas = AnimationAtlas.pack(numbered(4, 2, 2, 8, *delays))
    assert atlas.timing.total == FrameDelay(1, 3) + FrameDelay(1, 7) + FrameDelay(1, 4)
    assert atlas.timing.frames[3].start == FrameDelay(10, 21)
    assert atlas.gradient_steps() == [
        AtlasStep(0.0, 0), AtlasStep(float(np.float32(1 / 3.0)), 2), AtlasStep(float(np.float32(10 / 21.0)), 3)]


def test_the_clip_keys_each_shown_frame_and_survives_an_animx_round_trip():
    delays = (FrameDelay(1, 10), FrameDelay.zero(), FrameDelay(3, 10))
    clip = AnimationAtlas.pack(numbered(3, 2, 2, 8, *delays)).animx_clip("Sparkle", "Atlas Animator")
    reread = animx.read(animx.to_bytes(clip))
    assert reread.name == "Sparkle"
    assert reread.global_duration == float(np.float32(0.4))
    assert len(reread.tracks) == 1
    track = reread.tracks[0]
    assert isinstance(track, DiscreteTrack)
    assert (track.node, track.property_name) == ("Atlas Animator", "Frame")
    assert track.keyframes == [Keyframe(0.0, 0), Keyframe(float(np.float32(0.1)), 2)]


def test_a_decoded_apng_packs_with_its_own_delays():
    apng = png.read_animated(fixture_bytes("apng/rgba16_every_operation.png"))
    atlas = AnimationAtlas.pack(apng.animation)
    assert atlas.frame_count == 5
    assert apng.animation.timing().frames == atlas.timing.frames
    assert atlas.timing.total == FrameDelay(199, 300)
    assert atlas.image.width <= ENGINE_MAX_SIDE and atlas.image.height <= ENGINE_MAX_SIDE
