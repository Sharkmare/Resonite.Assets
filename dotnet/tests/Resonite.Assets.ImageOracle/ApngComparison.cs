using Resonite.Assets.Textures;
using PngFormat = Resonite.Assets.Textures.PngFormat;
using SixLabors.ImageSharp;
using PngFrameMetadata = SixLabors.ImageSharp.Formats.Png.PngFrameMetadata;
using SixLabors.ImageSharp.PixelFormats;

namespace Resonite.Assets.ImageOracle;

public static class ApngComparison
{
    /// <summary>HiddenColour counts samples differing only under alpha 0 in both decoders.</summary>
    public sealed record FrameResult(
        string Name, int Frames, bool CountsAgree, bool DelaysAgree, long Samples, long Differing, int Largest, long HiddenColour, string? Error);

    public static int Run(IEnumerable<string> files, int tolerance, int detail)
    {
        var results = new List<FrameResult>();
        foreach (string path in files)
        {
            byte[] file = File.ReadAllBytes(path);
            if (!PngFormat.IsAnimated(file)) continue;
            FrameResult result = Compare(path, file, detail);
            results.Add(result);
            string verdict = result.Error != null ? "Refused" : result.CountsAgree && result.DelaysAgree && result.Largest <= tolerance ? "Matched" : "Mismatched";
            Console.WriteLine(
                $"{verdict,-11} {path}: {result.Frames} frames, delays {(result.DelaysAgree ? "agree" : "differ")}, {result.Differing} of {result.Samples} samples differ, largest {result.Largest}, {result.HiddenColour} colour samples differ under alpha 0 {result.Error}");
        }
        int matched = results.Count(result => result.Error == null && result.CountsAgree && result.DelaysAgree && result.Largest <= tolerance);
        Console.WriteLine($"animated files {results.Count}, matched {matched} within {tolerance} 16-bit steps");
        return matched == results.Count ? 0 : 1;
    }

    private static FrameResult Compare(string name, byte[] file, int detail)
    {
        ApngImage ours;
        try
        {
            ours = PngFormat.ReadAnimated(file);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            return new FrameResult(name, 0, false, false, 0, 0, 0, 0, exception.Message);
        }
        IReadOnlyList<AnimationFrame> frames = ours.Animation.Frames;
        List<(ushort[] Samples, FrameDelay Delay)> theirFrames = frames[0].Canvas.BitDepth == 8 ? Theirs8(file) : Theirs16(file);
        // ImageSharp lists a default image outside the animation as its first frame.
        int theirFirst = ours.Animation.StillFallback != null && theirFrames.Count == frames.Count + 1 ? 1 : 0;
        bool countsAgree = theirFrames.Count - theirFirst == frames.Count;
        bool delaysAgree = countsAgree;
        long samples = 0, differing = 0, hiddenColour = 0;
        int largest = 0;
        int width = ours.Animation.Width;
        for (int index = 0; index < Math.Min(frames.Count, theirFrames.Count - theirFirst); index++)
        {
            (ushort[] theirSamples, FrameDelay theirDelay) = theirFrames[index + theirFirst];
            delaysAgree &= theirDelay == frames[index].Delay;
            Rgba16 our = Oracles.Ours(frames[index].Canvas);
            for (int pixel = 0; pixel < theirSamples.Length / 4; pixel++)
            {
                ReadOnlySpan<ushort> their = theirSamples.AsSpan(pixel * 4, 4);
                bool bothTransparent = their[3] == 0 && our.Samples[pixel * 4 + 3] == 0;
                for (int channel = 0; channel < 4; channel++)
                {
                    int difference = Math.Abs(their[channel] - our.Samples[pixel * 4 + channel]);
                    samples++;
                    if (difference == 0) continue;
                    if (bothTransparent)
                    {
                        hiddenColour++;
                        continue;
                    }
                    differing++;
                    largest = Math.Max(largest, difference);
                    if (differing <= detail)
                        Console.WriteLine($"    frame {index} pixel ({pixel % width}, {pixel / width}) channel {channel}: ours {string.Join(' ', our.Samples.AsSpan(pixel * 4, 4).ToArray())}, ImageSharp {string.Join(' ', their.ToArray())}");
                }
            }
        }
        return new FrameResult(name, frames.Count, countsAgree, delaysAgree, samples, differing, largest, hiddenColour, null);
    }

    /// <summary>8-bit files load as Rgba32 so ImageSharp composites at the file's depth.</summary>
    private static List<(ushort[] Samples, FrameDelay Delay)> Theirs8(byte[] file)
    {
        using Image<Rgba32> image = Image.Load<Rgba32>(file);
        var frames = new List<(ushort[], FrameDelay)>();
        foreach (ImageFrame<Rgba32> frame in image.Frames)
        {
            var pixels = new Rgba32[image.Width * image.Height];
            frame.CopyPixelDataTo(pixels);
            var samples = new ushort[pixels.Length * 4];
            for (int pixel = 0; pixel < pixels.Length; pixel++)
            {
                samples[pixel * 4] = (ushort)(pixels[pixel].R * 257);
                samples[pixel * 4 + 1] = (ushort)(pixels[pixel].G * 257);
                samples[pixel * 4 + 2] = (ushort)(pixels[pixel].B * 257);
                samples[pixel * 4 + 3] = (ushort)(pixels[pixel].A * 257);
            }
            frames.Add((samples, DelayOf(frame.Metadata.GetPngMetadata())));
        }
        return frames;
    }

    private static List<(ushort[] Samples, FrameDelay Delay)> Theirs16(byte[] file)
    {
        using Image<Rgba64> image = Image.Load<Rgba64>(file);
        var frames = new List<(ushort[], FrameDelay)>();
        foreach (ImageFrame<Rgba64> frame in image.Frames)
        {
            var pixels = new Rgba64[image.Width * image.Height];
            frame.CopyPixelDataTo(pixels);
            var samples = new ushort[pixels.Length * 4];
            for (int pixel = 0; pixel < pixels.Length; pixel++)
            {
                samples[pixel * 4] = pixels[pixel].R;
                samples[pixel * 4 + 1] = pixels[pixel].G;
                samples[pixel * 4 + 2] = pixels[pixel].B;
                samples[pixel * 4 + 3] = pixels[pixel].A;
            }
            frames.Add((samples, DelayOf(frame.Metadata.GetPngMetadata())));
        }
        return frames;
    }

    private static FrameDelay DelayOf(PngFrameMetadata metadata) =>
        new(metadata.FrameDelay.Numerator, metadata.FrameDelay.Denominator == 0 ? 100 : metadata.FrameDelay.Denominator);
}
