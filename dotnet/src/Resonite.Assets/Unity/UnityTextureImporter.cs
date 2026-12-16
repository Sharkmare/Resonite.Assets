namespace Resonite.Assets.Unity;

/// <summary>The TextureImporter settings of a .meta as written, null where its Unity version lacks one.</summary>
public sealed class UnityTextureImporter
{
    public const string SectionName = "TextureImporter";

    private static readonly (string Name, string[] Path)[] SettingFields =
    [
        ("texture_type", ["textureType"]), ("texture_shape", ["textureShape"]), ("alpha_usage", ["alphaUsage"]),
        ("alpha_is_transparency", ["alphaIsTransparency"]), ("is_readable", ["isReadable"]), ("npot_scale", ["nPOTScale"]),
        ("streaming_mipmaps", ["streamingMipmaps"]), ("single_channel_component", ["singleChannelComponent"]),
        ("gray_scale_to_alpha", ["grayScaleToAlpha"]), ("generate_cubemap", ["generateCubemap"]),
        ("max_texture_size", ["maxTextureSize"]), ("texture_format", ["textureFormat"]), ("compression_quality", ["compressionQuality"]),
    ];

    private static readonly (string Name, string[] Path)[] MipmapFields =
    [
        ("enable", ["mipmaps", "enableMipMap"]), ("mode", ["mipmaps", "mipMapMode"]), ("srgb", ["mipmaps", "sRGBTexture"]),
        ("linear", ["mipmaps", "linearTexture"]), ("preserve_coverage", ["mipmaps", "mipMapsPreserveCoverage"]),
        ("alpha_test_reference_value", ["mipmaps", "alphaTestReferenceValue"]), ("fade_out", ["mipmaps", "fadeOut"]),
        ("border", ["mipmaps", "borderMipMap"]),
    ];

    private static readonly (string Name, string[] Path)[] SamplerFields =
    [
        ("filter_mode", ["textureSettings", "filterMode"]), ("aniso", ["textureSettings", "aniso"]),
        ("mip_bias", ["textureSettings", "mipBias"]), ("wrap_mode", ["textureSettings", "wrapMode"]),
        ("wrap_u", ["textureSettings", "wrapU"]), ("wrap_v", ["textureSettings", "wrapV"]), ("wrap_w", ["textureSettings", "wrapW"]),
    ];

    private static readonly (string Name, string[] Path)[] NormalMapFields =
    [
        ("convert_to_normal_map", ["bumpmap", "convertToNormalMap"]), ("height_scale", ["bumpmap", "heightScale"]),
        ("normal_map_filter", ["bumpmap", "normalMapFilter"]), ("flip_green_channel", ["bumpmap", "flipGreenChannel"]),
    ];

    private static readonly (string Name, string[] Path)[] SpriteFields =
    [
        ("mode", ["spriteMode"]), ("pixels_to_units", ["spritePixelsToUnits"]), ("mesh_type", ["spriteMeshType"]),
        ("extrude", ["spriteExtrude"]), ("generate_fallback_physics_shape", ["spriteGenerateFallbackPhysicsShape"]),
        ("pivot_x", ["spritePivot", "x"]), ("pivot_y", ["spritePivot", "y"]),
        ("border_x", ["spriteBorder", "x"]), ("border_y", ["spriteBorder", "y"]),
        ("border_z", ["spriteBorder", "z"]), ("border_w", ["spriteBorder", "w"]),
    ];

    private static readonly (string Name, string[] Path)[] PlatformFields =
    [
        ("build_target", ["buildTarget"]), ("max_texture_size", ["maxTextureSize"]), ("texture_format", ["textureFormat"]),
        ("texture_compression", ["textureCompression"]), ("compression_quality", ["compressionQuality"]),
        ("crunched_compression", ["crunchedCompression"]), ("overridden", ["overridden"]), ("resize_algorithm", ["resizeAlgorithm"]),
    ];

    public string Guid { get; private init; } = "";

    public string? SerializedVersion { get; private init; }

    public IReadOnlyList<KeyValuePair<string, string?>> Settings { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string?>> Mipmaps { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string?>> Sampler { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string?>> NormalMap { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string?>> Sprite { get; private init; } = [];

    public IReadOnlyList<IReadOnlyList<KeyValuePair<string, string?>>> Platforms { get; private init; } = [];

    public static UnityTextureImporter ReadFile(string path) => Read(UnityFile.ReadMeta(File.ReadAllBytes(path), Path.GetFileName(path)), Path.GetFileName(path));

    /// <summary>The importer of a .meta tree as <see cref="UnityFile.ReadMeta"/> returns it.</summary>
    public static UnityTextureImporter Read(UnityYamlNode meta, string source = "meta")
    {
        if (meta[SectionName] is not UnityYamlMapping importer)
            throw new InvalidDataException($"{source}: holds no {SectionName} section.");
        if (meta["guid"]?.Text is not string guid || guid.Length == 0)
            throw new InvalidDataException($"{source}: holds no guid.");
        return new UnityTextureImporter
        {
            Guid = guid,
            SerializedVersion = Value(importer, ["serializedVersion"], source),
            Settings = Fields(importer, SettingFields, source),
            Mipmaps = Fields(importer, MipmapFields, source),
            Sampler = Fields(importer, SamplerFields, source),
            NormalMap = Fields(importer, NormalMapFields, source),
            Sprite = Fields(importer, SpriteFields, source),
            Platforms = Platform(importer["platformSettings"], source),
        };
    }

    private static List<KeyValuePair<string, string?>> Fields(UnityYamlNode scope, (string Name, string[] Path)[] schema, string source) =>
        [.. schema.Select(field => new KeyValuePair<string, string?>(field.Name, Value(scope, field.Path, source)))];

    private static string? Value(UnityYamlNode scope, string[] path, string source)
    {
        UnityYamlNode? node = scope;
        for (int index = 0; index < path.Length; index++)
        {
            node = node?[path[index]];
            if (node is null)
                return null;
            if (index < path.Length - 1 && node is not UnityYamlMapping)
                throw new InvalidDataException($"{source}: {SectionName}.{string.Join('.', path[..(index + 1)])} is not a mapping.");
        }
        return node?.Text ?? throw new InvalidDataException($"{source}: {SectionName}.{string.Join('.', path)} is not a scalar.");
    }

    private static List<IReadOnlyList<KeyValuePair<string, string?>>> Platform(UnityYamlNode? node, string source)
    {
        switch (node)
        {
            case null:
            case UnityYamlScalar { Value: "" }:
                return [];
            case UnityYamlSequence sequence when sequence.Items.All(item => item is UnityYamlMapping):
                return [.. sequence.Items.Select(item => (IReadOnlyList<KeyValuePair<string, string?>>)Fields(item, PlatformFields, source))];
            default:
                throw new InvalidDataException($"{source}: {SectionName}.platformSettings is not a list of mappings.");
        }
    }
}
