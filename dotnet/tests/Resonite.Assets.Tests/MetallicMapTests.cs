using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class MetallicMapTests
{
    // Occlusion, roughness, metallic as glTF packs them, with the second texel fully rough and not metal.
    private static RgbaImage Packed() => new(2, 1, [0.3f, 0.6f, 0.8f, 1f, 0.9f, 1f, 0f, 1f]);

    [Fact]
    public void Metallic_goes_to_rgb_and_smoothness_to_alpha()
    {
        RgbaImage map = MetallicMap.FromGltfMetallicRoughness(Packed());

        Assert.Equal([0.8f, 0.8f, 0.8f, 1f - 0.6f, 0f, 0f, 0f, 0f], map.Pixels);
    }

    [Fact]
    public void Factors_scale_the_channels_before_smoothness_is_taken()
    {
        RgbaImage map = MetallicMap.FromGltfMetallicRoughness(Packed(), new GltfMetallicMapOptions { MetallicFactor = 0.5f, RoughnessFactor = 0.25f });

        Assert.Equal([0.8f * 0.5f, 0.8f * 0.5f, 0.8f * 0.5f, 1f - 0.6f * 0.25f, 0f, 0f, 0f, 1f - 0.25f], map.Pixels);
    }

    [Fact]
    public void Matching_the_import_reads_smoothness_from_red_and_drops_metallic()
    {
        RgbaImage map = MetallicMap.FromGltfMetallicRoughness(Packed(), new GltfMetallicMapOptions { MetallicFactor = 0.5f, MatchImport = true });

        Assert.Equal([0f, 0f, 0f, 1f - 0.3f, 0f, 0f, 0f, 1f - 0.9f], map.Pixels);
    }

    [Theory]
    [InlineData(1.5f)]
    [InlineData(-0.1f)]
    [InlineData(float.NaN)]
    public void A_factor_outside_zero_to_one_is_refused(float factor)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MetallicMap.FromGltfMetallicRoughness(Packed(), new GltfMetallicMapOptions { MetallicFactor = factor }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MetallicMap.FromGltfMetallicRoughness(Packed(), new GltfMetallicMapOptions { RoughnessFactor = factor }));
    }
}
