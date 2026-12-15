using System.Diagnostics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;

namespace Resonite.Assets.ImageOracle;

/// Every decoder ends at interleaved RGBA so each pays for the same work; a reference for this machine only.
public static class DecodeTiming
{
    public sealed record Decoder(string Name, Func<byte[], int> Decode);

    public static void Run(List<CorpusItem> items, IReadOnlyList<Decoder> decoders, int rounds)
    {
        var files = items.Select(item => item.Load()).ToList();
        var usable = new List<byte[]>();
        foreach (byte[] file in files)
        {
            bool everyoneDecodes = true;
            foreach (Decoder decoder in decoders)
            {
                try { decoder.Decode(file); }
                catch (Exception) { everyoneDecodes = false; }
            }
            if (everyoneDecodes) usable.Add(file);
        }
        long encodedBytes = usable.Sum(file => (long)file.Length);
        long pixels = 0;
        Console.WriteLine($"files {usable.Count} of {files.Count} decoded by every decoder, {encodedBytes / 1048576.0:F1} MiB encoded, {rounds} rounds");
        foreach (Decoder decoder in decoders)
        {
            var times = new List<double>();
            for (int round = 0; round <= rounds; round++)
            {
                long roundPixels = 0;
                var clock = Stopwatch.StartNew();
                foreach (byte[] file in usable) roundPixels += decoder.Decode(file);
                clock.Stop();
                pixels = roundPixels;
                if (round > 0) times.Add(clock.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            double median = times[times.Count / 2];
            Console.WriteLine($"  {decoder.Name,-28} median {median,9:F1} ms   {pixels / median / 1000.0,7:F1} Mpixel/s   {encodedBytes / 1048576.0 / (median / 1000.0),7:F1} MiB/s");
        }
    }

    public static int ImageSharpRgba32(byte[] file)
    {
        using Image<Rgba32> image = Image.Load<Rgba32>(file);
        return image.Width * image.Height;
    }

    public static int SkiaRgba8(byte[] file)
    {
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Skia does not recognise the file.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (codec.GetPixels(info, out _) != SKCodecResult.Success) throw new InvalidDataException("Skia failed.");
        return info.Width * info.Height;
    }
}
