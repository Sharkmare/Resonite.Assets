using System.Text.Json.Nodes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class DdsTests
{
    private const uint QuietNaN = 0x7FC00000, SignallingNaN = 0x7F802000, NegativeZero = 0x80000000, WidenedHalfNaN = 0x7FC02000;
    private const ushort StoredSignallingNaN = 0x7E01, SignallingHalfNaN = 0x7C01;
    private const int PayloadOffset = 128;

    private static string Folder => Path.Combine(FixtureFiles.Root, "dds");

    public static TheoryData<string> CaseNames() =>
        [.. Manifest().Select(entry => entry!["file"]!.GetValue<string>())];

    private static JsonArray Manifest() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, DdsFixtures.ManifestName)))!["cases"]!.AsArray();

    private static MipFilter ParseFilter(string name) =>
        Enum.GetValues<MipFilter>().Single(filter => DdsFixtures.FilterName(filter) == name);

    private static ChainSettings SettingsOf(JsonNode entry, DdsImage file) => new()
    {
        Filter = ParseFilter(entry["filter"]!.GetValue<string>()),
        LevelFilters = entry["level_filters"]!.AsObject().ToDictionary(pair => int.Parse(pair.Key), pair => ParseFilter(pair.Value!.GetValue<string>())),
        Edge = entry["edge"]!.GetValue<string>() == "wrap" ? EdgeMode.Wrap : EdgeMode.Clamp,
        ColourSpace = entry["colour_space"]!.GetValue<string>() == "srgb" ? ColourSpace.Srgb : ColourSpace.Linear,
        NormalMap = entry["normal_map"]!.GetValue<bool>(),
        AlphaCutoff = entry["alpha_cutoff"]?.GetValue<float>(),
        SuppliedLevels = entry["supplied_levels"]!.AsArray().Select(level => level!.GetValue<int>()).ToDictionary(level => level, level => file.Levels[level]),
    };

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Each_fixture_is_rebuilt_from_its_level_zero_byte_for_byte(string fileName)
    {
        JsonNode entry = Manifest().Single(candidate => candidate!["file"]!.GetValue<string>() == fileName)!;
        byte[] bytes = File.ReadAllBytes(Path.Combine(Folder, fileName));
        DdsImage file = DdsFormat.Decode(bytes);
        Assert.Equal(entry["storage"]!.GetValue<string>(), file.Storage.Name());
        Assert.Equal(entry["levels"]!.GetValue<int>(), file.Levels.Count);

        DdsImage rebuilt = MipChain.BuildDds(file.Levels[0], SettingsOf(entry, file));

        Assert.Equal(file.Storage, rebuilt.Storage);
        Assert.Equal(bytes, DdsFormat.Encode(rebuilt.Storage, rebuilt.Levels));
        Assert.Equal(bytes, DdsFormat.Encode(file.Storage, file.Levels));
    }

    [Fact]
    public void Mip_sizes_follow_the_engine_rule()
    {
        Assert.Equal([new(100, 60), new(50, 30), new(25, 15), new(12, 7), new(6, 3), new(3, 1), new(1, 1)], DdsFormat.MipSizes(100, 60));
        Assert.Equal([new(4, 1), new(2, 1), new(1, 1)], DdsFormat.MipSizes(64, 16).TakeLast(3));
        Assert.Equal([new MipSize(1, 1)], DdsFormat.MipSizes(1, 1));
    }

    [Fact]
    public void A_partial_chain_or_a_wrong_size_is_refused()
    {
        var levels = DdsFormat.MipSizes(8, 8).Select(size => new RgbaImage(size.Width, size.Height)).ToList();
        Assert.Throws<ArgumentException>(() => DdsFormat.Encode(DdsStorage.Bgra8, levels.Take(2).ToList()));
        levels[2] = new RgbaImage(2, 3);
        Assert.Throws<ArgumentException>(() => DdsFormat.Encode(DdsStorage.Bgra8, levels));
    }

    [Fact]
    public void Bgra8_is_stored_blue_first()
    {
        var level = new RgbaImage(1, 1, [10 / 255f, 20 / 255f, 30 / 255f, 40 / 255f]);
        Assert.Equal(new byte[] { 30, 20, 10, 40 }, DdsFormat.Encode(DdsStorage.Bgra8, [level])[^4..]);
    }

    [Fact]
    public void The_smallest_exact_storage_is_chosen_and_a_smaller_request_is_refused()
    {
        var bytes = new RgbaImage(1, 1, [0f, 1f, 128 / 255f, 1f]);
        var halves = new RgbaImage(1, 1, [0.5f, -2f, 1000f, 1f]);
        var floats = new RgbaImage(1, 1, [0.1f, 0f, 0f, 1f]);
        Assert.Equal(DdsStorage.Bgra8, DdsStorages.Choose([bytes]));
        Assert.Equal(DdsStorage.Rgba16F, DdsStorages.Choose([halves]));
        // 128/255 has no exact half, so 8-bit data beside half data needs 32-bit floats.
        Assert.Equal(DdsStorage.Rgba32F, DdsStorages.Choose([bytes, halves]));
        Assert.Equal(DdsStorage.Rgba32F, DdsStorages.Choose([floats]));
        Assert.Equal(DdsStorage.Rgba32F, DdsStorages.Choose([bytes], DdsStorage.Rgba32F));
        Assert.Throws<ArgumentException>(() => DdsStorages.Choose([halves], DdsStorage.Bgra8));
    }

    [Fact]
    public void A_storage_holds_a_value_only_bit_for_bit()
    {
        RgbaImage Pixel(uint bits) => new(1, 1, [BitConverter.UInt32BitsToSingle(bits), 0f, 0f, 1f]);
        Assert.Equal(DdsStorage.Rgba16F, DdsStorages.Choose([Pixel(QuietNaN)]));
        Assert.Equal(DdsStorage.Rgba32F, DdsStorages.Choose([Pixel(SignallingNaN)]));
        Assert.Equal(DdsStorage.Rgba16F, DdsStorages.Choose([Pixel(NegativeZero)]));
        Assert.Equal(DdsStorage.Bgra8, DdsStorages.Choose([Pixel(0)]));
    }

    [Fact]
    public void Half_nan_keeps_its_payload_and_is_made_quiet()
    {
        var level = new RgbaImage(1, 1, [BitConverter.UInt32BitsToSingle(SignallingNaN), 0f, 0f, 1f]);
        byte[] file = DdsFormat.Encode(DdsStorage.Rgba16F, [level]);
        Assert.Equal(StoredSignallingNaN, BitConverter.ToUInt16(file, PayloadOffset));
        BitConverter.TryWriteBytes(file.AsSpan(PayloadOffset), SignallingHalfNaN);
        Assert.Equal(WidenedHalfNaN, BitConverter.SingleToUInt32Bits(DdsFormat.Decode(file).Levels[0].Pixels[0]));
    }

    [Fact]
    public void A_size_whose_payload_overflows_is_refused()
    {
        byte[] file = DdsFormat.Encode(DdsStorage.Rgba32F, [new RgbaImage(1, 1)]);
        BitConverter.TryWriteBytes(file.AsSpan(12), int.MaxValue);
        BitConverter.TryWriteBytes(file.AsSpan(16), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => DdsFormat.Decode(file));
    }

    [Fact]
    public void Compressed_and_dx10_layouts_are_refused_as_unsupported()
    {
        byte[] file = DdsFormat.Encode(DdsStorage.Rgba32F, [new RgbaImage(1, 1)]);
        foreach (string fourCC in new[] { "DXT1", "DX10" })
        {
            byte[] changed = (byte[])file.Clone();
            System.Text.Encoding.ASCII.GetBytes(fourCC).CopyTo(changed, 84);
            Assert.Throws<NotSupportedException>(() => DdsFormat.Decode(changed));
        }
        Assert.Throws<InvalidDataException>(() => DdsFormat.Decode(file[..100]));
        Assert.Throws<InvalidDataException>(() => DdsFormat.Decode(file[..^1]));
    }

    [Fact]
    public void Each_level_uses_its_own_filter()
    {
        RgbaImage image = DdsFormat.Read(Path.Combine(Folder, "box_srgb.dds")).Levels[0];
        var levelFilters = new Dictionary<int, MipFilter> { [2] = MipFilter.Nearest, [3] = MipFilter.Lanczos };
        var mixed = MipChain.Build(image, new ChainSettings { LevelFilters = levelFilters });
        var whole = Enum.GetValues<MipFilter>().ToDictionary(filter => filter, filter => MipChain.Build(image, new ChainSettings { Filter = filter }));
        for (int level = 1; level < mixed.Count; level++)
            Assert.True(mixed[level].SameValues(whole[levelFilters.GetValueOrDefault(level, MipFilter.Box)][level]), $"level {level}");
        Assert.False(mixed[2].SameValues(whole[MipFilter.Box][2]));
        Assert.False(mixed[3].SameValues(whole[MipFilter.Box][3]));
    }

    [Fact]
    public void Box_averages_colour_in_linear_light()
    {
        var checker = new RgbaImage(2, 2);
        for (int channel = 0; channel < 3; channel++) checker[0, 0, channel] = checker[1, 1, channel] = 1f;
        for (int x = 0; x < 2; x++) for (int y = 0; y < 2; y++) checker[x, y, 3] = 1f;
        Assert.Equal(0.5f, MipChain.Build(checker, new ChainSettings { ColourSpace = ColourSpace.Linear })[1][0, 0, 0], 5);
        Assert.Equal((float)MipChain.LinearToSrgb(0.5), MipChain.Build(checker, new ChainSettings())[1][0, 0, 0], 5);
    }

    [Fact]
    public void Box_is_the_exact_area_average_on_odd_sizes()
    {
        var row = new RgbaImage(5, 1);
        for (int x = 0; x < 5; x++) row[x, 0, 0] = x + 1;
        RgbaImage level = MipChain.Resample(row, 2, 1, MipFilter.Box, EdgeMode.Clamp);
        Assert.Equal((1 + 2 + 0.5f * 3) / 2.5f, level[0, 0, 0], 5);
        Assert.Equal((0.5f * 3 + 4 + 5) / 2.5f, level[1, 0, 0], 5);
    }

    [Theory]
    [InlineData(MipFilter.Kaiser)]
    [InlineData(MipFilter.Lanczos)]
    public void Windowed_sinc_stays_inside_the_source_range(MipFilter filter)
    {
        var image = new RgbaImage(32, 32);
        for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x += 4) for (int channel = 0; channel < 4; channel++) image[x, y, channel] = 1f;
        foreach (RgbaImage level in MipChain.Build(image, new ChainSettings { Filter = filter, ColourSpace = ColourSpace.Linear }))
            Assert.All(level.Pixels, value => Assert.InRange(value, 0f, 1f));
    }

    [Fact]
    public void Wrap_reaches_across_the_edge_and_clamp_does_not()
    {
        var image = new RgbaImage(16, 1);
        for (int channel = 0; channel < 4; channel++) image[0, 0, channel] = 1f;
        RgbaImage wrapped = MipChain.Resample(image, 8, 1, MipFilter.Lanczos, EdgeMode.Wrap);
        RgbaImage clamped = MipChain.Resample(image, 8, 1, MipFilter.Lanczos, EdgeMode.Clamp);
        Assert.True(wrapped[7, 0, 0] > clamped[7, 0, 0]);
    }

    [Fact]
    public void Alpha_coverage_is_kept_closer_than_plain_averaging()
    {
        DdsImage file = DdsFormat.Read(Path.Combine(Folder, "kaiser_alpha_coverage.dds"));
        double target = MipChain.AlphaCoverage(MipChain.AlphaChannel(file.Levels[0]), 0.5f);
        var plain = MipChain.Build(file.Levels[0], new ChainSettings { Filter = MipFilter.Kaiser, Edge = EdgeMode.Clamp });
        double keptError = 0, plainError = 0;
        for (int level = 1; level < 4; level++)
        {
            keptError += Math.Abs(MipChain.AlphaCoverage(MipChain.AlphaChannel(file.Levels[level]), 0.5f) - target);
            plainError += Math.Abs(MipChain.AlphaCoverage(MipChain.AlphaChannel(plain[level]), 0.5f) - target);
        }
        Assert.True(keptError < plainError / 2, $"kept {keptError}, plain {plainError}");
    }

    [Fact]
    public void Normal_map_levels_are_unit_vectors()
    {
        DdsImage file = DdsFormat.Read(Path.Combine(Folder, "mitchell_normal_map.dds"));
        foreach (RgbaImage level in file.Levels.Skip(1))
        {
            for (int texel = 0; texel < level.Width * level.Height; texel++)
            {
                double x = level.Pixels[texel * 4] * 2 - 1, y = level.Pixels[texel * 4 + 1] * 2 - 1, z = level.Pixels[texel * 4 + 2] * 2 - 1;
                Assert.InRange(Math.Sqrt(x * x + y * y + z * z), 1 - 0.02, 1 + 0.02);
            }
        }
    }

    [Fact]
    public void A_bad_supplied_level_or_level_filter_is_refused()
    {
        var image = new RgbaImage(16, 16);
        Dictionary<int, RgbaImage>[] supplied = [new() { [2] = new RgbaImage(4, 5) }, new() { [0] = image }, new() { [9] = new RgbaImage(1, 1) }];
        foreach (var levels in supplied)
            Assert.Throws<ArgumentException>(() => MipChain.Build(image, new ChainSettings { SuppliedLevels = levels }));
        foreach (int level in new[] { 0, 5 })
            Assert.Throws<ArgumentException>(() => MipChain.Build(image, new ChainSettings { LevelFilters = new Dictionary<int, MipFilter> { [level] = MipFilter.Nearest } }));
        Assert.Throws<ArgumentException>(() => MipChain.Build(image, new ChainSettings { AlphaCutoff = 1f }));
    }

    [Theory]
    [InlineData(ColourSpace.Srgb, MipFilter.Box, 0, -4f, "channel R is -4")]
    [InlineData(ColourSpace.Srgb, MipFilter.Box, 2, float.NegativeInfinity, "channel B is -infinity")]
    [InlineData(ColourSpace.Linear, MipFilter.Lanczos, 1, float.PositiveInfinity, "channel G is infinity")]
    [InlineData(ColourSpace.Linear, MipFilter.Mitchell, 3, float.NegativeInfinity, "channel A is -infinity")]
    [InlineData(ColourSpace.Linear, MipFilter.Box, 0, -4f, null)]
    [InlineData(ColourSpace.Srgb, MipFilter.Nearest, 0, -4f, null)]
    [InlineData(ColourSpace.Linear, MipFilter.Box, 1, float.PositiveInfinity, null)]
    [InlineData(ColourSpace.Srgb, MipFilter.Lanczos, 0, float.NaN, null)]
    public void A_value_mip_generation_would_change_is_refused_by_texel_and_channel(ColourSpace space, MipFilter filter, int channel, float value, string? named)
    {
        var image = new RgbaImage(4, 4);
        image.Pixels[5 * RgbaImage.Channels + channel] = value;
        var settings = new ChainSettings { ColourSpace = space, Filter = filter };

        if (named is null) Assert.Equal(3, MipChain.Build(image, settings).Count);
        else Assert.Contains($"texel (1, 1) {named}", Assert.Throws<ArgumentException>(() => MipChain.Build(image, settings)).Message);
    }
}
