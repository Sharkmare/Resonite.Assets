import numpy as np
import pytest

from resonite_assets.textures.animated_image import AnimatedImage, AnimationFrame, FrameDelay, ImageFileFormat
from resonite_assets.textures.pixel_image import PixelImage, PixelLayout


def frame(delay: FrameDelay, width=2, height=2, layout=PixelLayout.RGBA, bit_depth=8) -> AnimationFrame:
    return AnimationFrame(PixelImage(width, height, layout, bit_depth), delay)


def test_a_delay_is_kept_as_a_reduced_fraction():
    delay = FrameDelay(30, 1000)
    assert (delay.numerator, delay.denominator) == (3, 100)
    assert delay == FrameDelay.from_centiseconds(3)


def test_delays_add_exactly_where_floats_drift():
    total = FrameDelay.zero()
    float_total = np.float32(0)
    for _ in range(1000):
        total = total + FrameDelay.from_milliseconds(10)
        float_total = np.float32(float_total + np.float32(0.01))
    assert total == FrameDelay(10, 1)
    assert float_total != np.float32(10)
    assert FrameDelay(1, 3) + FrameDelay(1, 6) == FrameDelay(1, 2)


def test_timing_lists_each_frame_once_at_its_own_delay():
    frames = [frame(FrameDelay.from_milliseconds(100)), frame(FrameDelay(1, 3)), frame(FrameDelay.zero()), frame(FrameDelay.from_centiseconds(7))]
    image = AnimatedImage(frames, 0, ImageFileFormat.PNG)
    timing = image.timing()
    assert [entry.index for entry in timing.frames] == [0, 1, 2, 3]
    assert [entry.start for entry in timing.frames] == [FrameDelay.zero(), FrameDelay(1, 10), FrameDelay(13, 30), FrameDelay(13, 30)]
    assert [entry.delay for entry in timing.frames] == [entry.delay for entry in image.frames]
    assert timing.total == FrameDelay(151, 300)


@pytest.mark.parametrize("width, height, layout, bit_depth", [(3, 2, PixelLayout.RGBA, 8), (2, 2, PixelLayout.RGB, 8), (2, 2, PixelLayout.RGBA, 16)])
def test_frames_that_differ_from_frame_0_are_refused(width, height, layout, bit_depth):
    frames = [frame(FrameDelay.from_milliseconds(10)), frame(FrameDelay.from_milliseconds(10), width, height, layout, bit_depth)]
    with pytest.raises(ValueError, match="Frame 1"):
        AnimatedImage(frames, 0, ImageFileFormat.PNG)


def test_an_empty_animation_and_a_negative_delay_are_refused():
    with pytest.raises(ValueError):
        AnimatedImage([], 0, ImageFileFormat.GIF)
    with pytest.raises(ValueError):
        FrameDelay(-1, 100)
    with pytest.raises(ValueError):
        FrameDelay(1, 0)
