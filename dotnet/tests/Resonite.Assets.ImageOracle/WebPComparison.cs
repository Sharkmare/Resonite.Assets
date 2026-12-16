using System.Runtime.InteropServices;
using System.Text.Json;
using Resonite.Assets.Textures;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;

namespace Resonite.Assets.ImageOracle;

public static class WebPComparison
{
    public static int Run(IEnumerable<string> files, int detail, int tolerance)
    {
        int compared = 0, failed = 0;
        var perDecoder = new Dictionary<string, Dictionary<string, int>>();
        foreach (string path in files)
        {
            byte[] file = File.ReadAllBytes(path);
            if (!WebPFormat.IsWebP(file)) continue;
            compared++;
            WebPImage ours;
            try
            {
                ours = WebPFormat.Read(file);
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
            {
                failed++;
                Console.WriteLine($"RefusedByUs  {path}: {exception.Message}");
                continue;
            }
            List<(byte[] Rgba, int Milliseconds)> mine = OurFrames(ours);
            var agreements = new[] { ImageSharpFrames(file), SkiaFrames(file) }.Select(theirs => Agree(mine, theirs, detail, tolerance, path)).ToList();
            Console.WriteLine($"{path} ({mine.Count} frames): " + string.Join(", ", agreements.Select(Describe)));
            foreach (GifComparison.DecoderAgreement agreement in agreements)
            {
                if (!perDecoder.TryGetValue(agreement.Name, out var counts)) perDecoder[agreement.Name] = counts = [];
                counts[agreement.Outcome] = counts.GetValueOrDefault(agreement.Outcome) + 1;
            }
            if (agreements.All(agreement => agreement.Outcome != "Matched") && !LibwebpOnly(path)) failed++;
        }
        Console.WriteLine($"webp files {compared}, with no decoder agreeing or refused by us: {failed}");
        foreach (var (name, counts) in perDecoder) Console.WriteLine($"  {name}: " + string.Join(", ", counts.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} {entry.Value}")));
        return failed == 0 ? 0 : 1;
    }

    /// <summary>True when the fixtures' cases.json marks the file as one only libwebp blends this way.</summary>
    private static bool LibwebpOnly(string path)
    {
        string manifest = Path.Combine(Path.GetDirectoryName(path)!, "cases.json");
        if (!File.Exists(manifest)) return false;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifest));
        return document.RootElement.GetProperty("cases").EnumerateArray().Any(entry =>
            entry.GetProperty("file").GetString() == Path.GetFileName(path) && entry.TryGetProperty("libwebp_only", out JsonElement flag) && flag.GetBoolean());
    }

    private static List<(byte[] Rgba, int Milliseconds)> OurFrames(WebPImage image)
    {
        if (image.Animation != null) return image.Animation.Frames.Select(frame => (frame.Canvas.Samples, (int)Math.Round(frame.Delay.Seconds * 1000))).ToList();
        PixelImage still = image.Still!;
        if (still.Layout == PixelLayout.Rgba) return [(still.Samples, 0)];
        var rgba = new byte[still.Width * still.Height * 4];
        for (int pixel = 0; pixel < still.Width * still.Height; pixel++)
        {
            Array.Copy(still.Samples, pixel * 3, rgba, pixel * 4, 3);
            rgba[pixel * 4 + 3] = 255;
        }
        return [(rgba, 0)];
    }

    private static string Describe(GifComparison.DecoderAgreement agreement) =>
        $"{agreement.Name} {agreement.Outcome}" + (agreement.Outcome == "Differs" ? $" {agreement.Differing}/{agreement.Samples}" : "") +
        (agreement.HiddenColour > 0 ? $" +{agreement.HiddenColour} hidden" : "") + (agreement.DelaysAgree ? "" : " delays differ");

    private static GifComparison.DecoderAgreement Agree(List<(byte[] Rgba, int Milliseconds)> mine, OracleFrames theirs, int detail, int tolerance, string path)
    {
        if (theirs.Frames == null) return new GifComparison.DecoderAgreement(theirs.Name, "Refused", 0, 0, 0, true);
        if (theirs.Frames.Count != mine.Count) return new GifComparison.DecoderAgreement(theirs.Name, $"Differs ({theirs.Frames.Count} frames)", mine.Count, mine.Count, 0, false);
        long differing = 0, samples = 0, hidden = 0;
        bool delaysAgree = true;
        for (int index = 0; index < mine.Count; index++)
        {
            byte[] ours = mine[index].Rgba, other = theirs.Frames[index].Rgba;
            if (theirs.Frames[index].DelayCentiseconds is { } milliseconds && milliseconds != mine[index].Milliseconds) delaysAgree = false;
            for (int pixel = 0; pixel < ours.Length / 4; pixel++)
            {
                bool bothTransparent = ours[pixel * 4 + 3] == 0 && other[pixel * 4 + 3] == 0;
                for (int channel = 0; channel < 4; channel++)
                {
                    samples++;
                    if (Math.Abs(ours[pixel * 4 + channel] - other[pixel * 4 + channel]) <= tolerance) continue;
                    if (bothTransparent)
                    {
                        hidden++;
                        continue;
                    }
                    differing++;
                    if (differing <= detail)
                        Console.WriteLine($"    {theirs.Name} frame {index} pixel {pixel} channel {channel}: ours {ours[pixel * 4 + channel]}, theirs {other[pixel * 4 + channel]} in {Path.GetFileName(path)}");
                }
            }
        }
        return new GifComparison.DecoderAgreement(theirs.Name, differing == 0 ? "Matched" : "Differs", differing, samples, hidden, delaysAgree);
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
                frames.Add((rgba, image.Frames.Count > 1 ? (int)frame.Metadata.GetWebpMetadata().FrameDelay : null));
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
                int required = infos.Length == 0 ? -1 : infos[index].RequiredFrame;
                byte[] pixels = required >= 0 ? (byte[])frames[required].Item1.Clone() : new byte[info.BytesSize];
                GCHandle handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    SKCodecResult result = codec.GetPixels(info, handle.AddrOfPinnedObject(), new SKCodecOptions(index));
                    if (result != SKCodecResult.Success) throw new InvalidDataException($"Skia: {result}.");
                }
                finally
                {
                    handle.Free();
                }
                frames.Add((pixels, infos.Length == 0 ? null : infos[index].Duration));
            }
            return new OracleFrames("skia", frames, null);
        }
        catch (Exception exception)
        {
            return new OracleFrames("skia", null, exception.Message);
        }
    }
}
