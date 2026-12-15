using Resonite.Assets.Animations;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class AnimationAtlasTests
{
    private static AnimatedImage Numbered(int frames, int width, int height, int bitDepth, params FrameDelay[] delays)
    {
        var list = new List<AnimationFrame>();
        for (int index = 0; index < frames; index++)
        {
            var canvas = new PixelImage(width, height, PixelLayout.Rgba, bitDepth);
            for (int sample = 0; sample < canvas.Samples.Length; sample++) canvas.Samples[sample] = (byte)(index * 31 + sample + 1);
            list.Add(new AnimationFrame(canvas, delays.Length == 0 ? FrameDelay.FromCentiseconds(10) : delays[index]));
        }
        return new AnimatedImage(list, 0, ImageFileFormat.Png);
    }

    [Fact]
    public void Each_frame_lands_whole_in_its_row_major_cell_from_the_top_left()
    {
        AnimatedImage animation = Numbered(5, 3, 2, 16);
        AnimationAtlas atlas = AnimationAtlas.Pack(animation);
        Assert.Equal((2, 3), (atlas.Columns, atlas.Rows));
        Assert.Equal((6, 6), (atlas.Image.Width, atlas.Image.Height));
        Assert.Equal((PixelLayout.Rgba, 16), (atlas.Image.Layout, atlas.Image.BitDepth));
        for (int index = 0; index < 5; index++)
        {
            int cellX = index % 2 * 3, cellY = index / 2 * 2;
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < 3; x++)
            for (int channel = 0; channel < 4; channel++)
                Assert.Equal(animation.Frames[index].Canvas.Sample(x, y, channel), atlas.Image.Sample(cellX + x, cellY + y, channel));
        }
        for (int y = 4; y < 6; y++)
        for (int x = 3; x < 6; x++)
        for (int channel = 0; channel < 4; channel++)
            Assert.Equal(0, atlas.Image.Sample(x, y, channel));
    }

    [Theory]
    [InlineData(1, 10, 10, 1, 1)]
    [InlineData(4, 10, 10, 2, 2)]
    [InlineData(6, 10, 10, 2, 3)]
    [InlineData(12, 40, 10, 2, 6)]
    public void The_grid_keeps_the_longer_side_shortest(int frames, int width, int height, int columns, int rows)
    {
        AnimationAtlas atlas = AnimationAtlas.Pack(Numbered(frames, width, height, 8));
        Assert.Equal((columns, rows), (atlas.Columns, atlas.Rows));
    }

    [Fact]
    public void An_atlas_past_the_limit_is_refused_with_its_numbers()
    {
        var error = Assert.Throws<AtlasTooLargeException>(() => AnimationAtlas.Pack(Numbered(5, 10, 10, 8), maxSide: 29));
        Assert.Equal((2, 3, 29), (error.Columns, error.Rows, error.MaxSide));
        Assert.Contains("5 frames of 10x10 need at least a 2x3 grid, 20x30 pixels", error.Message);
        Assert.Contains("limit is 29", error.Message);
        Assert.Equal(30, AnimationAtlas.Pack(Numbered(5, 10, 10, 8), maxSide: 30).Image.Height);
    }

    [Fact]
    public void The_engine_limit_is_the_default()
    {
        var error = Assert.Throws<AtlasTooLargeException>(() => AnimationAtlas.Pack(Numbered(2, 16385, 1, 8)));
        Assert.Equal(16384, error.MaxSide);
    }

    [Fact]
    public void Timing_is_exact_and_steps_skip_only_zero_delay_frames()
    {
        AnimatedImage animation = Numbered(4, 2, 2, 8, new FrameDelay(1, 3), FrameDelay.Zero, new FrameDelay(1, 7), FrameDelay.FromMilliseconds(250));
        AnimationAtlas atlas = AnimationAtlas.Pack(animation);
        Assert.Equal(new FrameDelay(1, 3) + new FrameDelay(1, 7) + new FrameDelay(1, 4), atlas.Timing.Total);
        Assert.Equal(new FrameDelay(10, 21), atlas.Timing.Frames[3].Start);
        Assert.Equal(
            [new AtlasStep(0f, 0), new AtlasStep((float)(1 / 3.0), 2), new AtlasStep((float)(10 / 21.0), 3)],
            atlas.GradientSteps());
    }

    [Fact]
    public void The_clip_keys_each_shown_frame_and_survives_an_animx_round_trip()
    {
        AnimatedImage animation = Numbered(3, 2, 2, 8, new FrameDelay(1, 10), FrameDelay.Zero, new FrameDelay(3, 10));
        Animation clip = AnimationAtlas.Pack(animation).AnimXClip("Sparkle", "Atlas Animator");
        Animation reread = AnimXFormat.Read(new MemoryStream(AnimXFormat.ToArray(clip)));
        Assert.Equal("Sparkle", reread.Name);
        Assert.Equal(0.4f, reread.GlobalDuration);
        var track = Assert.IsType<DiscreteTrack<int>>(Assert.Single(reread.Tracks));
        Assert.Equal(("Atlas Animator", "Frame"), (track.Node, track.Property));
        Assert.Equal([new Keyframe<int>(0f, 0), new Keyframe<int>(0.1f, 2)], track.Keyframes);
    }

    [Fact]
    public void A_decoded_apng_packs_with_its_own_delays()
    {
        ApngImage apng = PngFormat.ReadAnimated(Path.Combine(FixtureFiles.Root, "apng", "rgba16_every_operation.png"));
        AnimationAtlas atlas = AnimationAtlas.Pack(apng.Animation);
        Assert.Equal(5, atlas.FrameCount);
        Assert.Equal(apng.Animation.Timing().Frames, atlas.Timing.Frames);
        Assert.Equal(new FrameDelay(199, 300), atlas.Timing.Total);
        Assert.True(atlas.Image.Width <= AnimationAtlas.EngineMaxSide && atlas.Image.Height <= AnimationAtlas.EngineMaxSide);
    }
}
