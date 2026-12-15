using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class AnimatedImageTests
{
    private static AnimationFrame Frame(FrameDelay delay, int width = 2, int height = 2, PixelLayout layout = PixelLayout.Rgba, int bitDepth = 8) =>
        new(new PixelImage(width, height, layout, bitDepth), delay);

    [Fact]
    public void A_delay_is_kept_as_a_reduced_fraction()
    {
        var delay = new FrameDelay(30, 1000);
        Assert.Equal(3, delay.Numerator);
        Assert.Equal(100, delay.Denominator);
        Assert.Equal(FrameDelay.FromCentiseconds(3), delay);
    }

    [Fact]
    public void Delays_add_exactly_where_floats_drift()
    {
        FrameDelay total = FrameDelay.Zero;
        float floatTotal = 0f;
        for (int frame = 0; frame < 1000; frame++)
        {
            total += FrameDelay.FromMilliseconds(10);
            floatTotal += 0.01f;
        }
        Assert.Equal(new FrameDelay(10, 1), total);
        Assert.NotEqual(10f, floatTotal);
        Assert.Equal(new FrameDelay(1, 2), new FrameDelay(1, 3) + new FrameDelay(1, 6));
    }

    [Fact]
    public void Timing_lists_each_frame_once_at_its_own_delay()
    {
        var image = new AnimatedImage(
            [Frame(FrameDelay.FromMilliseconds(100)), Frame(new FrameDelay(1, 3)), Frame(FrameDelay.Zero), Frame(FrameDelay.FromCentiseconds(7))],
            loopCount: 0, ImageFileFormat.Png);
        FrameTimingTable timing = image.Timing();
        Assert.Equal([0, 1, 2, 3], timing.Frames.Select(frame => frame.Index));
        Assert.Equal(
            [FrameDelay.Zero, new FrameDelay(1, 10), new FrameDelay(13, 30), new FrameDelay(13, 30)],
            timing.Frames.Select(frame => frame.Start));
        Assert.Equal(image.Frames.Select(frame => frame.Delay), timing.Frames.Select(frame => frame.Delay));
        Assert.Equal(new FrameDelay(151, 300), timing.Total);
    }

    [Theory]
    [InlineData(3, 2, PixelLayout.Rgba, 8)]
    [InlineData(2, 2, PixelLayout.Rgb, 8)]
    [InlineData(2, 2, PixelLayout.Rgba, 16)]
    public void Frames_that_differ_from_frame_0_are_refused(int width, int height, PixelLayout layout, int bitDepth)
    {
        var error = Assert.Throws<ArgumentException>(() => new AnimatedImage(
            [Frame(FrameDelay.FromMilliseconds(10)), Frame(FrameDelay.FromMilliseconds(10), width, height, layout, bitDepth)],
            loopCount: 0, ImageFileFormat.Png));
        Assert.Contains("Frame 1", error.Message);
    }

    [Fact]
    public void An_empty_animation_and_a_negative_delay_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new AnimatedImage([], 0, ImageFileFormat.Gif));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameDelay(-1, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameDelay(1, 0));
    }
}
