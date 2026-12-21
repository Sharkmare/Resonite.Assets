using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class PixelImageTests
{
    // Every sample value of the depth once in each channel, read as RGBA.
    private static PixelImage EverySample(int bitDepth)
    {
        int count = 1 << bitDepth;
        int side = bitDepth == 8 ? 16 : 256;
        var image = new PixelImage(side, count / side, PixelLayout.Rgba, bitDepth);
        for (int index = 0; index < count; index++)
        {
            Put(image, index * 4, index, bitDepth);
            Put(image, index * 4 + 1, count - 1 - index, bitDepth);
            Put(image, index * 4 + 2, index * 7 % count, bitDepth);
            Put(image, index * 4 + 3, index * 13 % count, bitDepth);
        }
        return image;
    }

    private static void Put(PixelImage image, int sampleIndex, int value, int bitDepth)
    {
        if (bitDepth == 8)
        {
            image.Samples[sampleIndex] = (byte)value;
            return;
        }
        image.Samples[sampleIndex * 2] = (byte)(value >> 8);
        image.Samples[sampleIndex * 2 + 1] = (byte)value;
    }

    private static int OnlySample(float value, int bitDepth) =>
        PixelImage.FromRgbaImage(new RgbaImage(1, 1, [value, 0f, 0f, 0f]), bitDepth).Sample(0, 0, 0);

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void Every_sample_comes_back_from_floats_unchanged(int bitDepth)
    {
        PixelImage original = EverySample(bitDepth);

        PixelImage back = PixelImage.FromRgbaImage(original.ToRgbaImage(), bitDepth);

        Assert.True(back.SameSamples(original));
    }

    [Fact]
    public void Eight_bit_samples_become_floats_that_bgra8_holds_exactly()
    {
        RgbaImage floats = EverySample(8).ToRgbaImage();

        Assert.True(DdsStorages.HoldsExactly(floats, DdsStorage.Bgra8));
    }

    [Theory]
    [InlineData(0f, 8, 0)]
    [InlineData(1f, 8, 255)]
    [InlineData(0.5f, 8, 128)]
    [InlineData(0.5f, 16, 32768)]
    [InlineData(1f, 16, 65535)]
    public void Values_round_to_the_nearest_sample_with_halves_up(float value, int bitDepth, int expected)
    {
        Assert.Equal(expected, OnlySample(value, bitDepth));
    }

    [Theory]
    [InlineData(8, 127)]
    [InlineData(16, 32767)]
    public void Just_below_a_half_rounds_down(int bitDepth, int expected)
    {
        Assert.Equal(expected, OnlySample(MathF.BitDecrement(0.5f), bitDepth));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void A_value_a_hair_inside_a_step_stays_on_its_sample(int bitDepth)
    {
        int max = (1 << bitDepth) - 1;
        float below = MathF.BitDecrement(3f / max);
        float above = MathF.BitIncrement(3f / max);

        Assert.Equal(3, OnlySample(below, bitDepth));
        Assert.Equal(3, OnlySample(above, bitDepth));
    }

    [Fact]
    public void Negative_zero_is_zero()
    {
        Assert.Equal(0, OnlySample(-0f, 8));
    }

    [Theory]
    [InlineData(-1e-7f)]
    [InlineData(1.0000001f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void A_value_outside_zero_to_one_is_refused_not_clamped(float value)
    {
        var image = new RgbaImage(2, 1, [0f, 0f, 0f, 0f, 0f, 0f, value, 0f]);

        var refusal = Assert.Throws<ArgumentOutOfRangeException>(() => PixelImage.FromRgbaImage(image, 8));

        Assert.Contains("Texel (1, 0) channel 2", refusal.Message);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(32)]
    public void Depths_other_than_8_and_16_are_refused(int bitDepth)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PixelImage.FromRgbaImage(new RgbaImage(1, 1), bitDepth));
    }

    // Blue holds metallic and green roughness, so the map is RGB = blue and A = max - green, in integers.
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void A_gltf_metallic_roughness_png_repacks_to_the_exact_map(int bitDepth)
    {
        int count = 1 << bitDepth;
        int max = count - 1;
        int side = bitDepth == 8 ? 16 : 256;
        var source = new PixelImage(side, count / side, PixelLayout.Rgb, bitDepth);
        var expected = new PixelImage(side, count / side, PixelLayout.Rgba, bitDepth);
        for (int index = 0; index < count; index++)
        {
            int roughness = max - index;
            int metallic = index;
            Put(source, index * 3, index * 5 % count, bitDepth);
            Put(source, index * 3 + 1, roughness, bitDepth);
            Put(source, index * 3 + 2, metallic, bitDepth);
            for (int channel = 0; channel < 3; channel++)
                Put(expected, index * 4 + channel, metallic, bitDepth);
            Put(expected, index * 4 + 3, max - roughness, bitDepth);
        }
        byte[] sourcePng = PngFormat.Write(source);

        PngImage read = PngFormat.Read(sourcePng);
        RgbaImage map = MetallicMap.FromGltfMetallicRoughness(read.Pixels.ToRgbaImage());
        byte[] mapPng = PngFormat.Write(PixelImage.FromRgbaImage(map, read.Info.BitDepth));

        Assert.Equal(PngFormat.Write(expected), mapPng);
    }
}
