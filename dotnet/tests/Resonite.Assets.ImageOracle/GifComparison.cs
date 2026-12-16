using Resonite.Assets.Textures;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;
using StbImageSharp;
using GifFormat = Resonite.Assets.Textures.GifFormat;

namespace Resonite.Assets.ImageOracle;

/// <summary>A decoder's frames as RGBA 8-bit canvases, or only the first when its animated path differs.</summary>
public sealed record OracleFrames(string Name, List<(byte[] Rgba, int? DelayCentiseconds)>? Frames, string? Error, bool FirstFrameOnly = false);

public static class GifComparison
{
    public sealed record DecoderAgreement(string Name, string Outcome, long Differing, long Samples, long HiddenColour, bool DelaysAgree);

    public static int Run(IEnumerable<string> files, int detail)
    {
        int compared = 0, failed = 0;
        var perDecoder = new Dictionary<string, Dictionary<string, int>>();
        foreach (string path in files)
        {
            byte[] file = File.ReadAllBytes(path);
            if (!GifFormat.IsGif(file)) continue;
            compared++;
            GifImage ours;
            try
            {
                ours = GifFormat.Read(file);
            }
            catch (InvalidDataException exception)
            {
                failed++;
                Console.WriteLine($"RefusedByUs  {path}: {exception.Message}");
                continue;
            }
            var agreements = new[] { ImageSharpFrames(file), SkiaFrames(file), StbFrames(file) }.Select(theirs => Agree(ours, theirs, detail, path)).ToList();
            Console.WriteLine($"{path} ({ours.Animation.Frames.Count} frames): " + string.Join(", ", agreements.Select(Describe)));
            foreach (DecoderAgreement agreement in agreements)
            {
                if (!perDecoder.TryGetValue(agreement.Name, out var counts)) perDecoder[agreement.Name] = counts = [];
                counts[agreement.Outcome] = counts.GetValueOrDefault(agreement.Outcome) + 1;
            }
            if (agreements.All(agreement => agreement.Outcome != "Matched")) failed++;
        }
        Console.WriteLine($"gif files {compared}, with no decoder agreeing or refused by us: {failed}");
        foreach (var (name, counts) in perDecoder) Console.WriteLine($"  {name}: " + string.Join(", ", counts.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} {entry.Value}")));
        return failed == 0 ? 0 : 1;
    }

    private static string Describe(DecoderAgreement agreement) =>
        $"{agreement.Name} {agreement.Outcome}" + (agreement.Outcome == "Differs" ? $" {agreement.Differing}/{agreement.Samples}" : "") +
        (agreement.HiddenColour > 0 ? $" +{agreement.HiddenColour} hidden" : "") + (agreement.DelaysAgree ? "" : " delays differ");

    private static DecoderAgreement Agree(GifImage ours, OracleFrames theirs, int detail, string path)
    {
        if (theirs.Frames == null) return new DecoderAgreement(theirs.Name, "Refused", 0, 0, 0, true);
        IReadOnlyList<AnimationFrame> frames = ours.Animation.Frames;
        int compareCount = theirs.FirstFrameOnly ? 1 : frames.Count;
        if (theirs.Frames.Count != compareCount) return new DecoderAgreement(theirs.Name, $"Differs ({theirs.Frames.Count} frames)", frames.Count, frames.Count, 0, false);
        long differing = 0, samples = 0, hidden = 0;
        bool delaysAgree = true;
        for (int index = 0; index < compareCount; index++)
        {
            byte[] mine = frames[index].Canvas.Samples, theirsRgba = theirs.Frames[index].Rgba;
            if (theirs.Frames[index].DelayCentiseconds is { } centiseconds && FrameDelay.FromCentiseconds(centiseconds) != frames[index].Delay) delaysAgree = false;
            for (int pixel = 0; pixel < mine.Length / 4; pixel++)
            {
                bool bothTransparent = mine[pixel * 4 + 3] == 0 && theirsRgba[pixel * 4 + 3] == 0;
                for (int channel = 0; channel < 4; channel++)
                {
                    samples++;
                    if (mine[pixel * 4 + channel] == theirsRgba[pixel * 4 + channel]) continue;
                    if (bothTransparent)
                    {
                        hidden++;
                        continue;
                    }
                    differing++;
                    if (differing <= detail)
                        Console.WriteLine($"    {theirs.Name} frame {index} pixel {pixel} channel {channel}: ours {mine[pixel * 4 + channel]}, theirs {theirsRgba[pixel * 4 + channel]} in {Path.GetFileName(path)}");
                }
            }
        }
        return new DecoderAgreement(theirs.Name, differing == 0 ? "Matched" : "Differs", differing, samples, hidden, delaysAgree);
    }

    private static OracleFrames ImageSharpFrames(byte[] file)
    {
        try
        {
            using Image<Rgba32> image = Image.Load<Rgba32>(file);
            var frames = new List<(byte[], int?)>();
            foreach (ImageFrame<Rgba32> frame in image.Frames)
            {
                var pixels = new Rgba32[image.Width * image.Height];
                frame.CopyPixelDataTo(pixels);
                var rgba = new byte[pixels.Length * 4];
                for (int pixel = 0; pixel < pixels.Length; pixel++)
                    (rgba[pixel * 4], rgba[pixel * 4 + 1], rgba[pixel * 4 + 2], rgba[pixel * 4 + 3]) = (pixels[pixel].R, pixels[pixel].G, pixels[pixel].B, pixels[pixel].A);
                frames.Add((rgba, frame.Metadata.GetGifMetadata().FrameDelay));
            }
            return new OracleFrames("imagesharp", frames, null);
        }
        catch (Exception exception)
        {
            return new OracleFrames("imagesharp", null, exception.Message);
        }
    }

    private static OracleFrames SkiaFrames(byte[] file)
    {
        try
        {
            using var data = SKData.CreateCopy(file);
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Skia does not recognise the file.");
            var frames = new List<(byte[], int?)>();
            SKCodecFrameInfo[] infos = codec.FrameInfo;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            for (int index = 0; index < Math.Max(1, infos.Length); index++)
            {
                var pixels = new byte[info.BytesSize];
                System.Runtime.InteropServices.GCHandle handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    SKCodecResult result = codec.GetPixels(info, handle.AddrOfPinnedObject(), new SKCodecOptions(index));
                    if (result != SKCodecResult.Success) throw new InvalidDataException($"Skia: {result}.");
                }
                finally
                {
                    handle.Free();
                }
                frames.Add((pixels, infos.Length == 0 ? null : (int)Math.Round(infos[index].Duration / 10.0)));
            }
            return new OracleFrames("skia", frames, null);
        }
        catch (Exception exception)
        {
            return new OracleFrames("skia", null, exception.Message);
        }
    }

    private static OracleFrames StbFrames(byte[] file)
    {
        try
        {
            ImageResult first = ImageResult.FromMemory(file, ColorComponents.RedGreenBlueAlpha);
            return new OracleFrames("stb", [(first.Data, null)], null, FirstFrameOnly: true);
        }
        catch (Exception exception)
        {
            return new OracleFrames("stb", null, exception.Message);
        }
    }
}
