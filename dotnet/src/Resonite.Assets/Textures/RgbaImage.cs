namespace Resonite.Assets.Textures;

// Top row first, four floats a texel in the stored encoding: 0 to 1 for 8-bit data (sRGB-encoded for colour), raw values for float data.
public sealed class RgbaImage
{
    public const int Channels = 4;

    public int Width { get; }
    public int Height { get; }
    public float[] Pixels { get; }

    public RgbaImage(int width, int height) : this(width, height, new float[checked(Math.Max(width, 0) * Math.Max(height, 0) * Channels)]) { }

    public RgbaImage(int width, int height, float[] pixels)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), $"Size must be positive, got {width}x{height}.");
        if (pixels.Length != (long)width * height * Channels)
            throw new ArgumentException($"{width}x{height} RGBA needs {(long)width * height * Channels} values, got {pixels.Length}.", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Offset(int x, int y) => (y * Width + x) * Channels;

    public float this[int x, int y, int channel]
    {
        get => Pixels[Offset(x, y) + channel];
        set => Pixels[Offset(x, y) + channel] = value;
    }

    public RgbaImage Clone() => new(Width, Height, (float[])Pixels.Clone());

    public bool SameValues(RgbaImage other) =>
        Width == other.Width && Height == other.Height && Pixels.AsSpan().SequenceEqual(other.Pixels);
}
