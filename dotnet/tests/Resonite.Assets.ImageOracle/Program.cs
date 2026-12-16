using Resonite.Assets.ImageOracle;
using Resonite.Assets.Textures;

const string Usage = """
    usage:
      image-oracle write-png-corpus --out DIR [--seed N]
      image-oracle self-check JPEG_FIXTURES
      image-oracle compare-apng [--tolerance N] [--detail N] ROOT...
      image-oracle compare-gif [--detail N] ROOT...
      image-oracle compare-webp [--tolerance N] [--detail N] ROOT...
      image-oracle compare --format png|jpeg [--glb | --glb-only] [--stride N] [--limit N] [--report FILE] ROOT...
      image-oracle time --format png|jpeg [--glb | --glb-only] [--stride N] [--limit N] [--rounds N] ROOT...
    --format picks the file extensions collected (.png, or .jpg and .jpeg) and the decoders timed; compare decodes each
    file by its content.
    compare exits 1 when any item mismatches or only this library refuses it. PNG must match exactly; JPEG
    within CorpusComparison.JpegGrayTolerance or JpegColourTolerance 8-bit steps.
    self-check writes the generated PNG corpus to a temporary folder and compares it and the JPEG fixtures, so it
    needs no archive; it is the run the test group makes.
    """;

if (args.Length == 0)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

string command = args[0];
var roots = new List<string>();
var options = new Dictionary<string, string>();
var flags = new HashSet<string>();
for (int index = 1; index < args.Length; index++)
{
    string argument = args[index];
    if (argument is "--glb" or "--glb-only") flags.Add(argument);
    else if (argument.StartsWith("--", StringComparison.Ordinal) && index + 1 < args.Length) options[argument] = args[++index];
    else roots.Add(argument);
}

int Number(string name, int fallback) => options.TryGetValue(name, out string? text) ? int.Parse(text) : fallback;

switch (command)
{
    case "write-png-corpus":
        if (!options.TryGetValue("--out", out string? folder)) break;
        Console.WriteLine($"wrote {PngCorpusWriter.Write(folder, Number("--seed", 1))} files to {folder}");
        return 0;
    case "self-check":
    {
        if (roots.Count != 1) break;
        string scratch = Path.Combine(Path.GetTempPath(), "image-oracle-" + Guid.NewGuid().ToString("N"));
        try
        {
            Console.WriteLine($"wrote {PngCorpusWriter.Write(scratch, 1)} generated PNGs");
            int pngExit = CorpusComparison.Run(CorpusInputs.Collect([scratch], new HashSet<string> { "png" }, false, false, 1, int.MaxValue), CorpusComparison.Decode, null);
            int jpegExit = CorpusComparison.Run(CorpusInputs.Collect(roots, new HashSet<string> { "jpg", "jpeg" }, false, false, 1, int.MaxValue), CorpusComparison.Decode, null);
            return Math.Max(pngExit, jpegExit);
        }
        finally
        {
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
    case "compare-gif":
        if (roots.Count == 0) break;
        IEnumerable<string> gifFiles = roots.SelectMany(root => File.Exists(root) ? [root] : Directory.EnumerateFiles(root, "*.gif", SearchOption.AllDirectories));
        return GifComparison.Run(gifFiles, Number("--detail", 0));
    case "compare-webp":
        if (roots.Count == 0) break;
        IEnumerable<string> webpFiles = roots.SelectMany(root => File.Exists(root) ? [root] : Directory.EnumerateFiles(root, "*.webp", SearchOption.AllDirectories));
        return WebPComparison.Run(webpFiles, Number("--detail", 0), Number("--tolerance", 0));
    case "compare-apng":
        if (roots.Count == 0) break;
        IEnumerable<string> apngFiles = roots.SelectMany(root => File.Exists(root) ? [root] : Directory.EnumerateFiles(root, "*.png", SearchOption.AllDirectories));
        return ApngComparison.Run(apngFiles, Number("--tolerance", 0), Number("--detail", 0));
    case "compare":
    case "time":
        string format = options.GetValueOrDefault("--format", "png");
        if (format is not ("png" or "jpeg") || roots.Count == 0) break;
        bool jpeg = format == "jpeg";
        IReadOnlySet<string> extensions = jpeg ? new HashSet<string> { "jpg", "jpeg" } : new HashSet<string> { "png" };
        List<CorpusItem> items = CorpusInputs.Collect(roots, extensions, flags.Contains("--glb") || flags.Contains("--glb-only"), flags.Contains("--glb-only"), Math.Max(1, Number("--stride", 1)), Number("--limit", int.MaxValue));
        if (command == "compare")
        {
            return CorpusComparison.Run(items, CorpusComparison.Decode, options.GetValueOrDefault("--report"));
        }
        if (jpeg)
        {
            DecodeTiming.Run(items,
            [
                new DecodeTiming.Decoder("Resonite.Assets", file => { PixelImage image = JpegFormat.Read(file).Pixels; return image.Width * image.Height; }),
                new DecodeTiming.Decoder("ImageSharp 3.1.12 Rgba32", DecodeTiming.ImageSharpRgba32),
                new DecodeTiming.Decoder("SkiaSharp 2.88.9 RGBA8", DecodeTiming.SkiaRgba8),
            ], Number("--rounds", 5));
            return 0;
        }
        DecodeTiming.Run(items,
        [
            new DecodeTiming.Decoder("Resonite.Assets", file => { PixelImage image = PngFormat.Read(file).Pixels; return image.Width * image.Height; }),
            new DecodeTiming.Decoder("Resonite.Assets to RGBA", file => { PixelImage image = PngFormat.Read(file).WithTransparentColourAsAlpha().ToRgba(); return image.Width * image.Height; }),
            new DecodeTiming.Decoder("ImageSharp 3.1.12 Rgba32", DecodeTiming.ImageSharpRgba32),
            new DecodeTiming.Decoder("SkiaSharp 2.88.9 RGBA8", DecodeTiming.SkiaRgba8),
        ], Number("--rounds", 5));
        return 0;
}
Console.Error.WriteLine(Usage);
return 2;
