using Resonite.Assets.Animations;

namespace Resonite.Assets.Textures;

/// <summary>The smallest grid still exceeds the texture limit, so nothing was scaled or split.</summary>
public sealed class AtlasTooLargeException(int frames, int frameWidth, int frameHeight, int columns, int rows, int maxSide)
    : Exception(
        $"{frames} frames of {frameWidth}x{frameHeight} need at least a {columns}x{rows} grid, {columns * (long)frameWidth}x{rows * (long)frameHeight} pixels, " +
        $"and the texture limit is {maxSide} on each side. Nothing was scaled or split.")
{
    public int Frames { get; } = frames;
    public int FrameWidth { get; } = frameWidth;
    public int FrameHeight { get; } = frameHeight;
    public int Columns { get; } = columns;
    public int Rows { get; } = rows;
    public int MaxSide { get; } = maxSide;
}

/// <summary>One gradient step: from Position seconds on, the frame is Frame.</summary>
public readonly record struct AtlasStep(float Position, int Frame);

/// <summary>Frames run row-major from the top-left cell, the order UVAtlasAnimator counts in.</summary>
public sealed record AnimationAtlas(PixelImage Image, int Columns, int Rows, int FrameWidth, int FrameHeight, FrameTimingTable Timing, int LoopCount)
{
    /// <summary>The largest side Texture2DVariantDescriptor accepts.</summary>
    public const int EngineMaxSide = 16384;

    public int FrameCount => Timing.Frames.Count;

    public static AnimationAtlas Pack(AnimatedImage animation, int maxSide = EngineMaxSide)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSide, 1);
        int frames = animation.Frames.Count, frameWidth = animation.Width, frameHeight = animation.Height;
        (int columns, int rows) = SmallestGrid(frames, frameWidth, frameHeight, maxSide)
            ?? throw Refusal(frames, frameWidth, frameHeight, maxSide);
        PixelImage first = animation.Frames[0].Canvas;
        var atlas = new PixelImage(columns * frameWidth, rows * frameHeight, first.Layout, first.BitDepth);
        int frameStride = first.Stride;
        for (int index = 0; index < frames; index++)
        {
            byte[] source = animation.Frames[index].Canvas.Samples;
            int left = index % columns * frameStride, top = index / columns * frameHeight;
            for (int row = 0; row < frameHeight; row++)
                Array.Copy(source, row * frameStride, atlas.Samples, (top + row) * atlas.Stride + left, frameStride);
        }
        return new AnimationAtlas(atlas, columns, rows, frameWidth, frameHeight, animation.Timing(), animation.LoopCount);
    }

    /// <summary>Steps at each frame's start, skipping zero-delay frames, which are never on screen.</summary>
    public IReadOnlyList<AtlasStep> GradientSteps() =>
        [.. Shown().Select(frame => new AtlasStep((float)frame.Start.Seconds, frame.Index))];

    /// <summary>A discrete int track keyed at each shown frame's start, for UVAtlasAnimator.Frame.</summary>
    public Animation AnimXClip(string name, string node, string property = "Frame")
    {
        var track = new DiscreteTrack<int> { Node = node, Property = property };
        foreach (FrameTiming frame in Shown()) track.Insert((float)frame.Start.Seconds, frame.Index);
        var clip = new Animation { Name = name, GlobalDuration = (float)Timing.Total.Seconds };
        clip.Tracks.Add(track);
        return clip;
    }

    private IEnumerable<FrameTiming> Shown() => Timing.Frames.Where(frame => frame.Delay.Numerator != 0);

    /// <summary>The grid with the shortest longer side, then the fewest empty cells.</summary>
    private static (int Columns, int Rows)? SmallestGrid(int frames, int frameWidth, int frameHeight, long maxSide)
    {
        (int Columns, int Rows)? best = null;
        long bestSide = long.MaxValue, bestEmpty = long.MaxValue;
        for (int columns = 1; columns <= frames; columns++)
        {
            int rows = (frames + columns - 1) / columns;
            long width = (long)columns * frameWidth, height = (long)rows * frameHeight;
            if (width > maxSide || height > maxSide) continue;
            long side = Math.Max(width, height), empty = (long)columns * rows - frames;
            if (side > bestSide || side == bestSide && empty >= bestEmpty) continue;
            (best, bestSide, bestEmpty) = ((columns, rows), side, empty);
        }
        return best;
    }

    private static AtlasTooLargeException Refusal(int frames, int frameWidth, int frameHeight, int maxSide)
    {
        (int columns, int rows) = SmallestGrid(frames, frameWidth, frameHeight, long.MaxValue)!.Value;
        return new AtlasTooLargeException(frames, frameWidth, frameHeight, columns, rows, maxSide);
    }
}
