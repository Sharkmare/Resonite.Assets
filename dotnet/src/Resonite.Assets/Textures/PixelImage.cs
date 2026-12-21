namespace Resonite.Assets.Textures;

public enum PixelLayout
{
    Gray = 1,
    GrayAlpha = 2,
    Rgb = 3,
    Rgba = 4,
}

/// <summary>Samples at their stored depth, 16-bit ones big-endian, so a row is the file's row unfiltered.</summary>
public sealed class PixelImage
{
    public int Width { get; }
    public int Height { get; }
    public PixelLayout Layout { get; }
    public int BitDepth { get; }
    public byte[] Samples { get; }

    public int Channels => (int)Layout;
    public int BytesPerSample => BitDepth / 8;
    public int Stride => Width * Channels * BytesPerSample;
    public bool HasAlpha => Layout is PixelLayout.GrayAlpha or PixelLayout.Rgba;
    public int MaxSample => (1 << BitDepth) - 1;

    public PixelImage(int width, int height, PixelLayout layout, int bitDepth)
        : this(width, height, layout, bitDepth, new byte[checked(Math.Max(width, 0) * Math.Max(height, 0) * (int)layout * Math.Max(bitDepth / 8, 0))]) { }

    public PixelImage(int width, int height, PixelLayout layout, int bitDepth, byte[] samples)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), $"Size must be positive, got {width}x{height}.");
        if (bitDepth is not (8 or 16)) throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "Samples are 8 or 16 bits.");
        if (!Enum.IsDefined(layout)) throw new ArgumentOutOfRangeException(nameof(layout), layout, "Unknown layout.");
        long expected = (long)width * height * (int)layout * (bitDepth / 8);
        if (samples.Length != expected)
            throw new ArgumentException($"{width}x{height} {layout} at {bitDepth} bits needs {expected} bytes, got {samples.Length}.", nameof(samples));
        Width = width;
        Height = height;
        Layout = layout;
        BitDepth = bitDepth;
        Samples = samples;
    }

    public int Sample(int x, int y, int channel)
    {
        int index = (y * Width + x) * Channels + channel;
        return BitDepth == 8 ? Samples[index] : Samples[index * 2] << 8 | Samples[index * 2 + 1];
    }

    public bool SameSamples(PixelImage other) =>
        Width == other.Width && Height == other.Height && Layout == other.Layout && BitDepth == other.BitDepth &&
        Samples.AsSpan().SequenceEqual(other.Samples);

    /// <summary>Divides each sample by the maximum, so an 8-bit sample is exactly what Bgra8 reads back.</summary>
    public RgbaImage ToRgbaImage()
    {
        var image = new RgbaImage(Width, Height);
        float[] target = image.Pixels;
        float maximum = MaxSample;
        int channels = Channels;
        int pixelCount = Width * Height;
        for (int pixel = 0; pixel < pixelCount; pixel++)
        {
            int source = pixel * channels;
            int texel = pixel * RgbaImage.Channels;
            float red, green, blue, alpha = 1f;
            switch (Layout)
            {
                case PixelLayout.Gray:
                    red = green = blue = At(source) / maximum;
                    break;
                case PixelLayout.GrayAlpha:
                    red = green = blue = At(source) / maximum;
                    alpha = At(source + 1) / maximum;
                    break;
                case PixelLayout.Rgb:
                    red = At(source) / maximum;
                    green = At(source + 1) / maximum;
                    blue = At(source + 2) / maximum;
                    break;
                default:
                    red = At(source) / maximum;
                    green = At(source + 1) / maximum;
                    blue = At(source + 2) / maximum;
                    alpha = At(source + 3) / maximum;
                    break;
            }
            target[texel] = red;
            target[texel + 1] = green;
            target[texel + 2] = blue;
            target[texel + 3] = alpha;
        }
        return image;
    }

    /// <summary>RGBA samples at 8 or 16 bits rounded to nearest, refusing any value outside 0 to 1.</summary>
    public static PixelImage FromRgbaImage(RgbaImage image, int bitDepth)
    {
        var pixels = new PixelImage(image.Width, image.Height, PixelLayout.Rgba, bitDepth);
        int max = pixels.MaxSample;
        float[] values = image.Pixels;
        for (int index = 0; index < values.Length; index++)
        {
            float value = values[index];
            if (!(value >= 0f && value <= 1f))
            {
                int texel = index / RgbaImage.Channels;
                throw new ArgumentOutOfRangeException(nameof(image), value,
                    $"Texel ({texel % image.Width}, {texel / image.Width}) channel {index % RgbaImage.Channels} is outside 0 to 1.");
            }
            pixels.Put(index, (int)Math.Round((double)value * max, MidpointRounding.AwayFromZero));
        }
        return pixels;
    }

    /// <summary>The samples as RGBA at the same depth, gray copied to red, green and blue, missing alpha at maximum.</summary>
    public PixelImage ToRgba()
    {
        if (Layout == PixelLayout.Rgba) return this;
        var rgba = new PixelImage(Width, Height, PixelLayout.Rgba, BitDepth);
        int pixelCount = Width * Height;
        int channels = Channels;
        int max = MaxSample;
        for (int pixel = 0; pixel < pixelCount; pixel++)
        {
            int source = pixel * channels;
            int target = pixel * 4;
            int red, green, blue, alpha = max;
            if (Layout is PixelLayout.Gray or PixelLayout.GrayAlpha)
            {
                red = green = blue = At(source);
                if (Layout == PixelLayout.GrayAlpha) alpha = At(source + 1);
            }
            else
            {
                red = At(source);
                green = At(source + 1);
                blue = At(source + 2);
            }
            rgba.Put(target, red);
            rgba.Put(target + 1, green);
            rgba.Put(target + 2, blue);
            rgba.Put(target + 3, alpha);
        }
        return rgba;
    }

    private int At(int sampleIndex) =>
        BitDepth == 8 ? Samples[sampleIndex] : Samples[sampleIndex * 2] << 8 | Samples[sampleIndex * 2 + 1];

    private void Put(int sampleIndex, int value)
    {
        if (BitDepth == 8)
        {
            Samples[sampleIndex] = (byte)value;
            return;
        }
        Samples[sampleIndex * 2] = (byte)(value >> 8);
        Samples[sampleIndex * 2 + 1] = (byte)value;
    }
}
