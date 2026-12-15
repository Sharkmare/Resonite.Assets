using Resonite.Assets.Textures;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;
using StbImageSharp;

namespace Resonite.Assets.ImageOracle;

/// <summary>8-bit v becomes v * 257, as ImageSharp's Rgba32 to Rgba64 does, so 8-bit data compares exactly.</summary>
public sealed record Rgba16(int Width, int Height, ushort[] Samples, bool SixteenBit);

public static class Oracles
{
    public static Rgba16 Ours(PixelImage image)
    {
        PixelImage rgba = image.ToRgba();
        var samples = new ushort[rgba.Width * rgba.Height * 4];
        if (rgba.BitDepth == 8)
        {
            for (int index = 0; index < samples.Length; index++) samples[index] = (ushort)(rgba.Samples[index] * 257);
        }
        else
        {
            for (int index = 0; index < samples.Length; index++) samples[index] = (ushort)(rgba.Samples[index * 2] << 8 | rgba.Samples[index * 2 + 1]);
        }
        return new Rgba16(rgba.Width, rgba.Height, samples, rgba.BitDepth == 16);
    }

    public static Rgba16 ImageSharp(byte[] file)
    {
        using Image<Rgba64> image = Image.Load<Rgba64>(file);
        var pixels = new Rgba64[image.Width * image.Height];
        image.CopyPixelDataTo(pixels);
        var samples = new ushort[pixels.Length * 4];
        for (int pixel = 0; pixel < pixels.Length; pixel++)
        {
            samples[pixel * 4] = pixels[pixel].R;
            samples[pixel * 4 + 1] = pixels[pixel].G;
            samples[pixel * 4 + 2] = pixels[pixel].B;
            samples[pixel * 4 + 3] = pixels[pixel].A;
        }
        return new Rgba16(image.Width, image.Height, samples, false);
    }

    /// <summary>With no target colour space Skia leaves samples as stored.</summary>
    public static Rgba16 Skia(byte[] file, bool sixteenBit)
    {
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Skia does not recognise the file.");
        var colourType = sixteenBit ? SKColorType.Rgba16161616 : SKColorType.Rgba8888;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, colourType, SKAlphaType.Unpremul);
        SKCodecResult result = codec.GetPixels(info, out byte[] bytes);
        if (result != SKCodecResult.Success) throw new InvalidDataException($"Skia: {result}.");
        int count = info.Width * info.Height * 4;
        var samples = new ushort[count];
        for (int index = 0; index < count; index++)
            samples[index] = sixteenBit ? BitConverter.ToUInt16(bytes, index * 2) : (ushort)(bytes[index] * 257);
        return new Rgba16(info.Width, info.Height, samples, sixteenBit);
    }

    /// <summary>stb_image returns 8 bits a channel, so 16-bit files lose their low byte.</summary>
    public static Rgba16 Stb(byte[] file)
    {
        ImageResult image = ImageResult.FromMemory(file, ColorComponents.RedGreenBlueAlpha);
        var samples = new ushort[image.Width * image.Height * 4];
        for (int index = 0; index < samples.Length; index++) samples[index] = (ushort)(image.Data[index] * 257);
        return new Rgba16(image.Width, image.Height, samples, false);
    }

    public sealed record Difference(long Differing, int Largest, int FirstX, int FirstY, int FirstChannel, int Ours, int Theirs);

    public static Difference? Compare(Rgba16 ours, Rgba16 theirs, int tolerance)
    {
        if (ours.Width != theirs.Width || ours.Height != theirs.Height)
            return new Difference(-1, int.MaxValue, ours.Width, ours.Height, -1, theirs.Width, theirs.Height);
        long differing = 0;
        int largest = 0, firstIndex = -1;
        for (int index = 0; index < ours.Samples.Length; index++)
        {
            int gap = Math.Abs(ours.Samples[index] - theirs.Samples[index]);
            if (gap <= tolerance) continue;
            differing++;
            if (gap > largest) largest = gap;
            if (firstIndex < 0) firstIndex = index;
        }
        if (differing == 0) return null;
        int pixel = firstIndex / 4;
        return new Difference(differing, largest, pixel % ours.Width, pixel / ours.Width, firstIndex % 4, ours.Samples[firstIndex], theirs.Samples[firstIndex]);
    }
}
