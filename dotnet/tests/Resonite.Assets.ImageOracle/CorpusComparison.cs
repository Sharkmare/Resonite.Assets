using System.Text.Json;
using Resonite.Assets.Textures;

namespace Resonite.Assets.ImageOracle;

public enum Outcome
{
    Matched,
    Mismatched,
    /// <summary>ImageSharp disagrees, and Skia or StbImageSharp, decoding independently, agrees with us.</summary>
    OracleDisputed,
    RefusedByUs,
    RefusedByOracle,
    RefusedByBoth,
}

/// <summary>Differences count in 8-bit steps for 8-bit images and 16-bit steps for 16-bit ones.</summary>
public sealed record Agreement(long Samples, long Differing, int Largest);

public sealed record ItemResult(string Name, string Kind, Outcome Outcome, int ToleranceSteps, string? OurError, string? OracleError,
    Agreement? ImageSharp, Agreement? Skia, string? SkiaNote, Agreement? Stb = null, string? StbNote = null);

/// <summary>What this library made of a file, and how many steps it may differ from another decoder by.</summary>
public sealed record OurDecode(PixelImage Image, string Kind, int ToleranceSteps);

/// <summary>An item ImageSharp decodes differently passes only when Skia or Stb agrees with us.</summary>
public static class CorpusComparison
{
    private const int EightBitStep = 257;

    /// <summary>T.83 allows 1 IDCT step, which JFIF carries to up to 1 + 1.772 in colour, 3 once rounded.</summary>
    public const int JpegGrayTolerance = 1;
    public const int JpegColourTolerance = 3;

    public delegate OurDecode OurDecoder(byte[] file);

    /// <summary>By content, as ImageFile.Read decides, so a PNG named .jpg is compared as the PNG it is.</summary>
    public static OurDecode Decode(byte[] file)
    {
        DecodedImageFile decoded = ImageFile.Read(file);
        if (decoded.Png is { } png)
        {
            string pngKind = $"png {png.ColourType} {png.BitDepth}-bit{(png.Interlaced ? " adam7" : "")}{(png.TransparentColour != null ? " trns-colour" : "")}";
            return new OurDecode(new PngImage(decoded.Pixels, png).WithTransparentColourAsAlpha(), pngKind, 0);
        }
        JpegInfo jpeg = decoded.Jpeg!;
        string kind = $"jpeg {(jpeg.Progressive ? "progressive" : "sequential")} {jpeg.Sampling}{(jpeg.ColourTransform == JpegColourTransform.Rgb ? " rgb" : "")}{(jpeg.RestartInterval > 0 ? " restarts" : "")}";
        return new OurDecode(decoded.Pixels, kind, jpeg.Components == 1 ? JpegGrayTolerance : JpegColourTolerance);
    }

    private static Agreement Agree(Rgba16 ours, Rgba16 theirs, int unit)
    {
        Oracles.Difference? difference = Oracles.Compare(ours, theirs, 0);
        if (difference == null) return new Agreement(ours.Samples.Length, 0, 0);
        if (difference.Differing < 0) return new Agreement(ours.Samples.Length, ours.Samples.Length, int.MaxValue);
        return new Agreement(ours.Samples.Length, difference.Differing, DivideUp(difference.Largest, unit));
    }

    private static int DivideUp(int value, int divisor) => (value + divisor - 1) / divisor;

    public static ItemResult Compare(CorpusItem item, OurDecoder decode)
    {
        byte[] file;
        try
        {
            file = item.Load();
        }
        catch (IOException exception)
        {
            return new ItemResult(item.Name, "unreadable", Outcome.RefusedByBoth, 0, exception.Message, exception.Message, null, null, null);
        }

        Rgba16? ours = null, theirs = null;
        string? ourError = null, oracleError = null;
        string kind = "unknown";
        int tolerance = 0;
        try
        {
            OurDecode decoded = decode(file);
            kind = decoded.Kind;
            tolerance = decoded.ToleranceSteps;
            ours = Oracles.Ours(decoded.Image);
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            ourError = $"{exception.GetType().Name}: {exception.Message}";
        }
        try
        {
            theirs = Oracles.ImageSharp(file);
        }
        catch (Exception exception)
        {
            oracleError = $"{exception.GetType().Name}: {exception.Message}";
        }
        if (ours == null)
        {
            Outcome refused = theirs == null ? Outcome.RefusedByBoth : Outcome.RefusedByUs;
            return new ItemResult(item.Name, kind, refused, tolerance, ourError, oracleError, null, null, null);
        }

        // Skia 2.88 refuses RGBA 16161616, so 16-bit files meet Skia at 8 bits within one step.
        int unit = ours.SixteenBit ? 1 : EightBitStep;
        Agreement? imageSharp = theirs == null ? null : Agree(ours, theirs, unit);
        Agreement? skia = null;
        string? skiaNote = null;
        bool skiaAgrees = false;
        try
        {
            try
            {
                skia = Agree(ours, Oracles.Skia(file, ours.SixteenBit), unit);
                skiaAgrees = skia.Largest <= tolerance;
            }
            catch (InvalidDataException) when (ours.SixteenBit)
            {
                skia = Agree(ours, Oracles.Skia(file, false), EightBitStep);
                skiaNote = "at 8 bits";
                skiaAgrees = skia.Largest <= Math.Max(tolerance, 1);
            }
        }
        catch (Exception exception)
        {
            skiaNote = $"refused: {exception.Message}";
        }
        Agreement? stb = null;
        string? stbNote = null;
        bool stbAgrees = false;
        try
        {
            stb = Agree(ours, Oracles.Stb(file), EightBitStep);
            stbAgrees = stb.Largest <= (ours.SixteenBit ? Math.Max(tolerance, 1) : tolerance);
        }
        catch (Exception exception)
        {
            stbNote = $"refused: {exception.Message}";
        }
        Outcome outcome = imageSharp == null ? Outcome.RefusedByOracle
            : imageSharp.Largest <= tolerance ? Outcome.Matched
            : skiaAgrees || stbAgrees ? Outcome.OracleDisputed
            : Outcome.Mismatched;
        return new ItemResult(item.Name, kind, outcome, tolerance, null, oracleError, imageSharp, skia, skiaNote, stb, stbNote);
    }

    public static int Run(List<CorpusItem> items, OurDecoder decode, string? reportPath)
    {
        var results = new List<ItemResult>(items.Count);
        foreach (CorpusItem item in items)
        {
            ItemResult result = Compare(item, decode);
            results.Add(result);
            if (result.Outcome != Outcome.Matched)
                Console.WriteLine($"{result.Outcome,-16} {result.Name}\n    ours: {result.OurError ?? "-"}\n    oracle: {result.OracleError ?? "-"}\n    imagesharp: {result.ImageSharp}\n    skia: {result.Skia} {result.SkiaNote}\n    stb: {result.Stb} {result.StbNote}");
        }
        var counts = results.GroupBy(result => result.Outcome).ToDictionary(group => group.Key.ToString(), group => group.Count());
        var kinds = results.GroupBy(result => result.Kind).OrderBy(group => group.Key).ToDictionary(group => group.Key, Summarise);
        Console.WriteLine($"items {results.Count}");
        foreach (var (outcome, count) in counts) Console.WriteLine($"  {outcome}: {count}");
        foreach (var (kind, summary) in kinds) Console.WriteLine($"  {kind}: {summary}");
        if (reportPath != null)
        {
            var report = new { items = results.Count, counts, kinds, notMatched = results.Where(result => result.Outcome != Outcome.Matched) };
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
        return results.Any(result => result.Outcome is Outcome.Mismatched or Outcome.RefusedByUs) ? 1 : 0;
    }

    private static string Summarise(IEnumerable<ItemResult> group)
    {
        var list = group.ToList();
        string outcomes = string.Join(", ", list.GroupBy(result => result.Outcome).Select(inner => $"{inner.Key} {inner.Count()}"));
        string Spread(Func<ItemResult, Agreement?> pick, string name)
        {
            var agreements = list.Select(pick).OfType<Agreement>().ToList();
            if (agreements.Count == 0) return "";
            long samples = agreements.Sum(agreement => agreement.Samples), differing = agreements.Sum(agreement => agreement.Differing);
            return $"; {name} {100.0 * differing / samples:F4}% of samples differ, largest {agreements.Max(agreement => agreement.Largest)}";
        }
        return outcomes + Spread(result => result.ImageSharp, "imagesharp") + Spread(result => result.Skia, "skia") + Spread(result => result.Stb, "stb");
    }
}
