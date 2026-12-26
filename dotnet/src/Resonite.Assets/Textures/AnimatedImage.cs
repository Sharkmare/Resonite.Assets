using System.Numerics;

namespace Resonite.Assets.Textures;

/// <summary>Exact, so frames timed in milliseconds, centiseconds or any fraction add up without drift.</summary>
public readonly record struct FrameDelay
{
    public long Numerator { get; }
    public long Denominator { get; }

    public FrameDelay(long numerator, long denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        long divisor = (long)BigInteger.GreatestCommonDivisor(numerator, denominator);
        Numerator = numerator / divisor;
        Denominator = denominator / divisor;
    }

    public static FrameDelay Zero => new(0, 1);

    public static FrameDelay FromMilliseconds(long milliseconds) => new(milliseconds, 1000);

    public static FrameDelay FromCentiseconds(long centiseconds) => new(centiseconds, 100);

    public double Seconds => (double)Numerator / Denominator;

    public static FrameDelay operator +(FrameDelay left, FrameDelay right)
    {
        long denominator = checked(left.Denominator / (long)BigInteger.GreatestCommonDivisor(left.Denominator, right.Denominator) * right.Denominator);
        return new FrameDelay(checked(left.Numerator * (denominator / left.Denominator) + right.Numerator * (denominator / right.Denominator)), denominator);
    }

    public override string ToString() => Denominator == 1 ? $"{Numerator} s" : $"{Numerator}/{Denominator} s";
}

public sealed record AnimationFrame(PixelImage Canvas, FrameDelay Delay);

public readonly record struct FrameTiming(int Index, FrameDelay Start, FrameDelay Delay);

public sealed record FrameTimingTable(IReadOnlyList<FrameTiming> Frames, FrameDelay Total);

/// <summary>Frames arrive composited onto the full canvas, so disposal and blending stay in the decoders.</summary>
public sealed class AnimatedImage
{
    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<AnimationFrame> Frames { get; }

    /// <summary>0 plays forever, as APNG, GIF and WebP all write it.</summary>
    public int LoopCount { get; }

    public ImageFileFormat Source { get; }

    /// <summary>An APNG's IDAT image outside the animation, shown only where animation is not supported.</summary>
    public PixelImage? StillFallback { get; }

    public AnimatedImage(IReadOnlyList<AnimationFrame> frames, int loopCount, ImageFileFormat source, PixelImage? stillFallback = null)
    {
        if (frames.Count == 0) throw new ArgumentException("An animated image has at least one frame.", nameof(frames));
        ArgumentOutOfRangeException.ThrowIfNegative(loopCount);
        PixelImage first = frames[0].Canvas;
        for (int index = 1; index < frames.Count; index++)
        {
            PixelImage canvas = frames[index].Canvas;
            if (canvas.Width != first.Width || canvas.Height != first.Height || canvas.Layout != first.Layout || canvas.BitDepth != first.BitDepth)
                throw new ArgumentException(
                    $"Frame {index} is {canvas.Width}x{canvas.Height} {canvas.Layout} {canvas.BitDepth}-bit; frame 0 is {first.Width}x{first.Height} {first.Layout} {first.BitDepth}-bit.",
                    nameof(frames));
        }
        Width = first.Width;
        Height = first.Height;
        Frames = frames;
        LoopCount = loopCount;
        Source = source;
        StillFallback = stillFallback;
    }

    public FrameTimingTable Timing()
    {
        var timings = new FrameTiming[Frames.Count];
        FrameDelay start = FrameDelay.Zero;
        for (int index = 0; index < Frames.Count; index++)
        {
            timings[index] = new FrameTiming(index, start, Frames[index].Delay);
            try
            {
                start += Frames[index].Delay;
            }
            catch (OverflowException)
            {
                FrameDelay delay = Frames[index].Delay;
                throw new OverflowException($"The delays do not fit 64 bits from frame {index}, whose delay is {delay.Numerator}/{delay.Denominator}.");
            }
        }
        return new FrameTimingTable(timings, start);
    }
}
