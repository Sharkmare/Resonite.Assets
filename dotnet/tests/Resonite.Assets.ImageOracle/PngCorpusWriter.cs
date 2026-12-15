using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace Resonite.Assets.ImageOracle;

/// <summary>Written by ImageSharp to share no code with this library, at sizes that leave Adam7 passes empty.</summary>
public static class PngCorpusWriter
{
    private static readonly (int Width, int Height)[] Sizes = [(1, 1), (2, 3), (7, 5), (9, 9), (33, 17), (127, 64)];

    private static readonly (PngColorType Type, PngBitDepth[] Depths)[] Combinations =
    [
        (PngColorType.Grayscale, [PngBitDepth.Bit1, PngBitDepth.Bit2, PngBitDepth.Bit4, PngBitDepth.Bit8, PngBitDepth.Bit16]),
        (PngColorType.Rgb, [PngBitDepth.Bit8, PngBitDepth.Bit16]),
        (PngColorType.Palette, [PngBitDepth.Bit1, PngBitDepth.Bit2, PngBitDepth.Bit4, PngBitDepth.Bit8]),
        (PngColorType.GrayscaleWithAlpha, [PngBitDepth.Bit8, PngBitDepth.Bit16]),
        (PngColorType.RgbWithAlpha, [PngBitDepth.Bit8, PngBitDepth.Bit16]),
    ];

    public static int Write(string folder, int seed)
    {
        Directory.CreateDirectory(folder);
        var random = new Random(seed);
        int written = 0;
        foreach (var (type, depths) in Combinations)
        {
            foreach (PngBitDepth depth in depths)
            {
                foreach (bool interlaced in new[] { false, true })
                {
                    foreach (var (width, height) in Sizes)
                    {
                        using Image<Rgba64> image = NoiseImage(width, height, random);
                        var encoder = new PngEncoder
                        {
                            ColorType = type,
                            BitDepth = depth,
                            InterlaceMethod = interlaced ? PngInterlaceMode.Adam7 : PngInterlaceMode.None,
                            FilterMethod = PngFilterMethod.Adaptive,
                        };
                        string name = $"{type}-{(int)depth}bit-{(interlaced ? "adam7" : "plain")}-{width}x{height}.png".ToLowerInvariant();
                        image.SaveAsPng(Path.Combine(folder, name), encoder);
                        written++;
                    }
                }
            }
        }
        return written;
    }

    /// <summary>Gradients with noise on top, so every filter type wins some rows and every sample bit varies.</summary>
    private static Image<Rgba64> NoiseImage(int width, int height, Random random)
    {
        var image = new Image<Rgba64>(width, height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                ushort Channel(int gradient) => (ushort)Math.Clamp(gradient + random.Next(-4096, 4096), 0, ushort.MaxValue);
                image[x, y] = new Rgba64(
                    Channel(x * ushort.MaxValue / Math.Max(1, width - 1)),
                    Channel(y * ushort.MaxValue / Math.Max(1, height - 1)),
                    Channel((x + y) * ushort.MaxValue / Math.Max(1, width + height - 2)),
                    Channel(ushort.MaxValue - x * ushort.MaxValue / Math.Max(1, width - 1)));
            }
        }
        return image;
    }
}
