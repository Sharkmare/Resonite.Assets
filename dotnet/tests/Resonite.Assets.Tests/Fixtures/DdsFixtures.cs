using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests.Fixtures;

// Each file's level 0 and supplied levels are the inputs: built again with the case's settings, they give the file byte for byte.
public sealed record DdsCase(string Name, Func<RgbaImage> Source, ChainSettings Settings, IReadOnlyList<int> SuppliedLevels);

public static class DdsFixtures
{
    public const string ManifestName = "cases.json";

    public static IReadOnlyList<DdsCase> Cases { get; } =
    [
        new("box_srgb", () => Bytes(13, 6, 1), new ChainSettings(), []),
        new("kaiser_alpha_coverage", () => BinaryAlpha(16, 16, 2),
            new ChainSettings { Filter = MipFilter.Kaiser, Edge = EdgeMode.Clamp, AlphaCutoff = 0.5f }, []),
        new("lanczos_linear_half", () => Halves(12, 9, 3), new ChainSettings { Filter = MipFilter.Lanczos, ColourSpace = ColourSpace.Linear }, []),
        new("mitchell_normal_map", () => Normals(16, 8, 4), new ChainSettings { Filter = MipFilter.Mitchell, NormalMap = true }, []),
        new("mixed_levels", () => Bytes(16, 16, 5),
            new ChainSettings
            {
                Filter = MipFilter.CatmullRom,
                LevelFilters = new Dictionary<int, MipFilter> { [2] = MipFilter.Nearest, [4] = MipFilter.BSpline },
                SuppliedLevels = new Dictionary<int, RgbaImage> { [3] = Bytes(2, 2, 6) },
            }, [3]),
        new("gaussian_wide_float", () => Floats(9, 5, 7),
            new ChainSettings
            {
                Filter = MipFilter.Gaussian,
                Edge = EdgeMode.Clamp,
                ColourSpace = ColourSpace.Linear,
                LevelFilters = new Dictionary<int, MipFilter> { [2] = MipFilter.Linear },
            }, []),
        new("single_texel", () => Bytes(1, 1, 8), new ChainSettings(), []),
        // 8-bit storage rounds away small differences, so every filter, sRGB averaging and the normal map also run at float precision.
        new("every_filter_float_kernels", () => Floats(64, 48, 9),
            new ChainSettings
            {
                Filter = MipFilter.Kaiser,
                ColourSpace = ColourSpace.Linear,
                LevelFilters = new Dictionary<int, MipFilter> { [2] = MipFilter.Lanczos, [3] = MipFilter.Mitchell, [4] = MipFilter.CatmullRom, [5] = MipFilter.BSpline },
            }, []),
        new("every_filter_float_srgb_coverage", () => Floats(48, 40, 10),
            new ChainSettings
            {
                Filter = MipFilter.Gaussian,
                AlphaCutoff = 0.5f,
                LevelFilters = new Dictionary<int, MipFilter> { [2] = MipFilter.Linear, [3] = MipFilter.Box, [4] = MipFilter.Nearest },
            }, []),
        new("normal_map_half", () => HalfNormals(24, 16, 11), new ChainSettings { Filter = MipFilter.Lanczos, Edge = EdgeMode.Clamp, NormalMap = true }, []),
    ];

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach (DdsCase ddsCase in Cases)
        {
            DdsImage image = MipChain.BuildDds(ddsCase.Source(), ddsCase.Settings);
            yield return ($"{ddsCase.Name}.dds", DdsFormat.Encode(image.Storage, image.Levels));
            ChainSettings settings = ddsCase.Settings;
            cases.Add(new JsonObject
            {
                ["file"] = $"{ddsCase.Name}.dds",
                ["storage"] = image.Storage.Name(),
                ["levels"] = image.Levels.Count,
                ["filter"] = FilterName(settings.Filter),
                ["level_filters"] = new JsonObject(settings.LevelFilters.OrderBy(entry => entry.Key)
                    .Select(entry => KeyValuePair.Create(entry.Key.ToString(), (JsonNode?)FilterName(entry.Value)))),
                ["edge"] = settings.Edge == EdgeMode.Wrap ? "wrap" : "clamp",
                ["colour_space"] = settings.ColourSpace == ColourSpace.Srgb ? "srgb" : "linear",
                ["normal_map"] = settings.NormalMap,
                ["alpha_cutoff"] = settings.AlphaCutoff is { } cutoff ? (JsonNode)cutoff : null,
                ["supplied_levels"] = new JsonArray([.. ddsCase.SuppliedLevels.Select(level => (JsonNode)level)]),
            });
        }
        var manifest = new JsonObject { ["cases"] = cases };
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n"));
    }

    public static string FilterName(MipFilter filter) => filter switch
    {
        MipFilter.CatmullRom => "catmull-rom",
        MipFilter.BSpline => "b-spline",
        _ => filter.ToString().ToLowerInvariant(),
    };

    private static RgbaImage Bytes(int width, int height, int seed)
    {
        var random = new Random(seed);
        var image = new RgbaImage(width, height);
        for (int index = 0; index < image.Pixels.Length; index++) image.Pixels[index] = random.Next(256) / 255f;
        return image;
    }

    private static RgbaImage BinaryAlpha(int width, int height, int seed)
    {
        var random = new Random(seed);
        RgbaImage image = Bytes(width, height, seed);
        for (int texel = 0; texel < width * height; texel++) image.Pixels[texel * RgbaImage.Channels + 3] = random.NextDouble() < 0.3 ? 1f : 0f;
        return image;
    }

    private static RgbaImage Halves(int width, int height, int seed)
    {
        var random = new Random(seed);
        var image = new RgbaImage(width, height);
        for (int index = 0; index < image.Pixels.Length; index++) image.Pixels[index] = (float)(Half)(random.NextSingle() * 6 - 1);
        return image;
    }

    private static RgbaImage Floats(int width, int height, int seed)
    {
        var random = new Random(seed);
        var image = new RgbaImage(width, height);
        for (int index = 0; index < image.Pixels.Length; index++) image.Pixels[index] = random.NextSingle() * 7.123f;
        return image;
    }

    private static RgbaImage HalfNormals(int width, int height, int seed)
    {
        RgbaImage image = Normals(width, height, seed);
        var random = new Random(seed);
        for (int index = 0; index < image.Pixels.Length; index++)
        {
            if (index % RgbaImage.Channels != 3) image.Pixels[index] = (float)(Half)(image.Pixels[index] + (random.NextSingle() - 0.5f) / 512f);
        }
        return image;
    }

    private static RgbaImage Normals(int width, int height, int seed)
    {
        var random = new Random(seed);
        var image = new RgbaImage(width, height);
        for (int texel = 0; texel < width * height; texel++)
        {
            double x = random.NextDouble() * 2 - 1, y = random.NextDouble() * 2 - 1, z = random.NextDouble() + 0.5;
            double length = Math.Sqrt(x * x + y * y + z * z);
            image.Pixels[texel * 4] = DdsStorages.Quantize((float)(x / length * 0.5 + 0.5), DdsStorage.Bgra8);
            image.Pixels[texel * 4 + 1] = DdsStorages.Quantize((float)(y / length * 0.5 + 0.5), DdsStorage.Bgra8);
            image.Pixels[texel * 4 + 2] = DdsStorages.Quantize((float)(z / length * 0.5 + 0.5), DdsStorage.Bgra8);
            image.Pixels[texel * 4 + 3] = 1f;
        }
        return image;
    }
}
