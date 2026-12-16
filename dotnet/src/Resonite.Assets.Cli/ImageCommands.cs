using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Cli;

/// <summary>The `image` subcommands: the image readers as JSON on stdout, with pixels as SHA-256 hashes.</summary>
internal static class ImageCommands
{
    private sealed record DecodedFrames(string Format, IReadOnlyList<AnimationFrame> Frames, bool Animated, int LoopCount);

    public static int Run(string[] arguments, TextWriter output)
    {
        switch (arguments)
        {
            case ["decode", var file]:
                output.WriteLine(DescribeFrames(Decode(File.ReadAllBytes(file))).ToJsonString());
                return CommandLine.Succeeded;
            case ["to-png", var input, var target]:
                CommandLine.WriteWhole(target, staged => PngFormat.Write(staged, Decode(File.ReadAllBytes(input)).Frames[0].Canvas));
                return CommandLine.Succeeded;
            case ["atlas", var file]:
                output.WriteLine(DescribeAtlas(file).ToJsonString());
                return CommandLine.Succeeded;
            default:
                throw new UsageException("image takes: decode <file> | to-png <input> <output.png> | atlas <file>");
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
