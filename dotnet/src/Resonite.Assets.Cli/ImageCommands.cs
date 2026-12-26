using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Resonite.Assets.Binary;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Cli;

/// <summary>The `image` subcommands: the image readers as JSON on stdout, with pixels as SHA-256 hashes.</summary>
internal static class ImageCommands
{
    private const string Usage = "image takes: decode <file> | to-png <input> <output.png> | to-dds <input> <output.dds> [--storage S] [--filter F] [--edge E] [--colour-space C] [--normal-map] [--alpha-cutoff N] | atlas <file>";

    private sealed record ToDdsOptions(ChainSettings Chain, DdsStorage? Storage);

    private sealed record DecodedFrames(string Format, IReadOnlyList<AnimationFrame> Frames, bool Animated, int LoopCount);

    public static int Run(string[] arguments, TextWriter output)
    {
        switch (arguments)
        {
            case ["decode", var file]:
                byte[] bytes = File.ReadAllBytes(file);
                output.WriteLine((DdsFormat.IsDds(bytes) ? DescribeDds(bytes) : DescribeFrames(Decode(bytes))).ToJsonString());
                return CommandLine.Succeeded;
            case ["to-png", var input, var target]:
                StagedFile.Write(target, staged => PngFormat.Write(staged, FirstPicture(input)));
                return CommandLine.Succeeded;
            case ["to-dds", var input, var target, .. var options]:
                ToDdsOptions dds = ParseToDds(options);
                StagedFile.Write(target, staged =>
                {
                    DdsImage image = MipChain.BuildDds(FirstPicture(input).ToRgbaImage(), dds.Chain, dds.Storage);
                    DdsFormat.Write(staged, image.Storage, image.Levels);
                });
                return CommandLine.Succeeded;
            case ["atlas", var file]:
                output.WriteLine(DescribeAtlas(file).ToJsonString());
                return CommandLine.Succeeded;
            default:
                throw new UsageException(Usage);
        }
    }

    private static DecodedFrames Decode(byte[] file)
    {
        if (PngFormat.IsPng(file) && PngFormat.IsAnimated(file))
        {
            AnimatedImage animation = PngFormat.ReadAnimated(file).Animation;
            return new DecodedFrames("png", animation.Frames, true, animation.LoopCount);
        }
        if (PngFormat.IsPng(file)) return Still("png", PngFormat.Read(file).Pixels);
        if (JpegFormat.IsJpeg(file)) return Still("jpeg", JpegFormat.Read(file).Pixels);
        if (GifFormat.IsGif(file))
        {
            AnimatedImage animation = GifFormat.Read(file).Animation;
            return new DecodedFrames("gif", animation.Frames, animation.Frames.Count > 1, animation.LoopCount);
        }
        if (WebPFormat.IsWebP(file))
        {
            WebPImage webp = WebPFormat.Read(file);
            if (webp.Animation is { } animation) return new DecodedFrames("webp", animation.Frames, true, animation.LoopCount);
            return Still("webp", webp.Still!);
        }
        throw new InvalidDataException("The file is not a PNG, JPEG, GIF or WebP image.");
    }

    // A still PNG keeps its tRNS colour apart from the pixels, so a converted picture has to apply it.
    private static PixelImage FirstPicture(string input)
    {
        byte[] file = File.ReadAllBytes(input);
        return PngFormat.IsPng(file) && !PngFormat.IsAnimated(file)
            ? PngFormat.Read(file).WithTransparentColourAsAlpha()
            : Decode(file).Frames[0].Canvas;
    }

    private static ToDdsOptions ParseToDds(string[] options)
    {
        ChainSettings chain = new();
        DdsStorage? storage = null;
        for (int index = 0; index < options.Length; index++)
        {
            switch (options[index])
            {
                case "--storage" when index + 1 < options.Length:
                    storage = DdsStorages.Parse(options[++index]);
                    break;
                case "--filter" when index + 1 < options.Length:
                    chain = chain with { Filter = Choose(options[++index], "--filter", FilterNames) };
                    break;
                case "--edge" when index + 1 < options.Length:
                    chain = chain with { Edge = Choose(options[++index], "--edge", EdgeNames) };
                    break;
                case "--colour-space" when index + 1 < options.Length:
                    chain = chain with { ColourSpace = Choose(options[++index], "--colour-space", ColourSpaceNames) };
                    break;
                case "--normal-map":
                    chain = chain with { NormalMap = true };
                    break;
                case "--alpha-cutoff" when index + 1 < options.Length:
                    chain = chain with { AlphaCutoff = ParseAlphaCutoff(options[++index]) };
                    break;
                default:
                    throw new UsageException($"Unknown options: {string.Join(' ', options[index..])}");
            }
        }
        return new ToDdsOptions(chain, storage);
    }

    private static readonly (string Name, MipFilter Value)[] FilterNames =
        [.. Enum.GetValues<MipFilter>().Select(filter => (Kebab(filter.ToString()), filter))];

    private static readonly (string Name, EdgeMode Value)[] EdgeNames = [("wrap", EdgeMode.Wrap), ("clamp", EdgeMode.Clamp)];

    private static readonly (string Name, ColourSpace Value)[] ColourSpaceNames = [("srgb", ColourSpace.Srgb), ("linear", ColourSpace.Linear)];

    private static string Kebab(string name) => string.Concat(name.Select((letter, position) => position > 0 && char.IsUpper(letter) ? "-" + char.ToLowerInvariant(letter) : char.ToLowerInvariant(letter).ToString()));

    private static T Choose<T>(string text, string option, (string Name, T Value)[] choices)
    {
        foreach ((string name, T value) in choices)
            if (name == text) return value;
        throw new UsageException($"{option} takes one of {string.Join(", ", choices.Select(choice => choice.Name))}, not '{text}'.");
    }

    // An ASCII decimal with no spaces or separators, rounded to float before any range check.
    internal static float? Decimal(string text) =>
        float.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value)
            ? value
            : null;

    private static float ParseAlphaCutoff(string text) =>
        Decimal(text) is { } cutoff && cutoff > 0 && cutoff < 1
            ? cutoff
            : throw new UsageException($"--alpha-cutoff takes a number above 0 and below 1, not '{text}'.");

    private static JsonObject DescribeDds(byte[] file)
    {
        DdsPayloads payloads = DdsFormat.LevelPayloads(file);
        var levels = new JsonArray();
        foreach (DdsLevelPayload level in payloads.Levels)
        {
            levels.Add((JsonNode)new JsonObject
            {
                ["width"] = level.Width,
                ["height"] = level.Height,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(level.Bytes.Span)),
            });
        }
        return new JsonObject
        {
            ["format"] = "dds",
            ["width"] = payloads.Levels[0].Width,
            ["height"] = payloads.Levels[0].Height,
            ["storage"] = payloads.Storage.Name(),
            ["engine_format"] = payloads.Storage.EngineFormat(),
            ["levels"] = levels,
        };
    }

    private static DecodedFrames Still(string format, PixelImage pixels) =>
        new(format, [new AnimationFrame(pixels, FrameDelay.Zero)], false, 0);

    private static string LayoutName(PixelLayout layout) => layout switch
    {
        PixelLayout.Gray => "gray",
        PixelLayout.GrayAlpha => "gray-alpha",
        PixelLayout.Rgb => "rgb",
        _ => "rgba",
    };

    private static string Hash(byte[] samples) => Convert.ToHexStringLower(SHA256.HashData(samples));

    private static JsonObject DescribeFrames(DecodedFrames decoded)
    {
        PixelImage first = decoded.Frames[0].Canvas;
        var frames = new JsonArray();
        foreach (AnimationFrame frame in decoded.Frames)
        {
            frames.Add((JsonNode)new JsonObject
            {
                ["sha256"] = Hash(frame.Canvas.Samples),
                ["delay_numerator"] = frame.Delay.Numerator,
                ["delay_denominator"] = frame.Delay.Denominator,
            });
        }
        return new JsonObject
        {
            ["format"] = decoded.Format,
            ["width"] = first.Width,
            ["height"] = first.Height,
            ["layout"] = LayoutName(first.Layout),
            ["bit_depth"] = first.BitDepth,
            ["animated"] = decoded.Animated,
            ["loop_count"] = decoded.LoopCount,
            ["frames"] = frames,
        };
    }

    private static JsonObject DescribeAtlas(string file)
    {
        DecodedFrames decoded = Decode(File.ReadAllBytes(file));
        if (!decoded.Animated) throw new InvalidDataException("The file holds one image, so there is no atlas to pack.");
        var animation = new AnimatedImage(decoded.Frames, decoded.LoopCount, ImageFileFormat.Png);
        AnimationAtlas atlas = AnimationAtlas.Pack(animation);
        var frames = new JsonArray();
        foreach (FrameTiming timing in atlas.Timing.Frames)
        {
            frames.Add((JsonNode)new JsonObject
            {
                ["index"] = timing.Index,
                ["start_numerator"] = timing.Start.Numerator,
                ["start_denominator"] = timing.Start.Denominator,
                ["delay_numerator"] = timing.Delay.Numerator,
                ["delay_denominator"] = timing.Delay.Denominator,
            });
        }
        return new JsonObject
        {
            ["columns"] = atlas.Columns,
            ["rows"] = atlas.Rows,
            ["frame_width"] = atlas.FrameWidth,
            ["frame_height"] = atlas.FrameHeight,
            ["frame_count"] = atlas.FrameCount,
            ["loop_count"] = atlas.LoopCount,
            ["width"] = atlas.Image.Width,
            ["height"] = atlas.Image.Height,
            ["sha256"] = Hash(atlas.Image.Samples),
            ["frames"] = frames,
            ["total_numerator"] = atlas.Timing.Total.Numerator,
            ["total_denominator"] = atlas.Timing.Total.Denominator,
        };
    }
}
