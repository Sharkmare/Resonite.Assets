namespace Resonite.Assets.Textures;

public sealed class GltfMetallicMapOptions
{
    // glTF's factors scale the texture's channels; 1 and 1 when the material leaves them out.
    public float MetallicFactor { get; init; } = 1f;
    public float RoughnessFactor { get; init; } = 1f;
    /// Gives what the import makes of the texture instead (metallic-roughness-texture-misread): no metallic, smoothness from red.
    public bool MatchImport { get; init; }
}

/// A glTF metallicRoughnessTexture as the metallic map PBS_Metallic reads: metallic in RGB and smoothness, 1 - roughness, in alpha.
public static class MetallicMap
{
    private const int Red = 0;
    private const int Green = 1;
    private const int Blue = 2;
    private const int Alpha = 3;

    public static RgbaImage FromGltfMetallicRoughness(RgbaImage metallicRoughness, GltfMetallicMapOptions? options = null)
    {
        options ??= new GltfMetallicMapOptions();
        RequireFactor(options.MetallicFactor, nameof(options.MetallicFactor));
        RequireFactor(options.RoughnessFactor, nameof(options.RoughnessFactor));
        var map = new RgbaImage(metallicRoughness.Width, metallicRoughness.Height);
        float[] source = metallicRoughness.Pixels;
        float[] target = map.Pixels;
        for (int texel = 0; texel < source.Length; texel += RgbaImage.Channels)
        {
            float metallic = options.MatchImport ? 0f : source[texel + Blue] * options.MetallicFactor;
            float roughness = options.MatchImport ? source[texel + Red] : source[texel + Green] * options.RoughnessFactor;
            target[texel + Red] = metallic;
            target[texel + Green] = metallic;
            target[texel + Blue] = metallic;
            target[texel + Alpha] = 1f - roughness;
        }
        return map;
    }

    private static void RequireFactor(float factor, string name)
    {
        if (!(factor >= 0f && factor <= 1f))
            throw new ArgumentOutOfRangeException(name, factor, "glTF factors are between 0 and 1.");
    }
}
