using System.Text.Json.Nodes;
using Resonite.Assets.Cli;
using Resonite.Assets.Textures;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public sealed class CommandLineTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("resonite-assets-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("meshx/full_static.lzma.meshx", "out.meshx", "meshx/full_static.plain.meshx")]
    [InlineData("meshx/skinned_blendshapes.lz4.meshx", "out.meshx", "meshx/skinned_blendshapes.plain.meshx")]
    [InlineData("animx/curve_all_types.lzma.animx", "out.animx", "animx/curve_all_types.plain.animx")]
    [InlineData("animj/curve_interpolations.animj", "out.animx", "animj/curve_interpolations.imported.plain.animx")]
    [InlineData("datatree/every_value_kind.7zbson", "out.bson", "datatree/every_value_kind.bson")]
    [InlineData("datatree/every_value_kind.json", "out.bson", "datatree/every_value_kind.bson")]
    public void Convert_to_plain_writes_the_plain_fixture(string input, string output, string expected)
    {
        string target = Path.Combine(_folder, output);

        string[] encoding = Path.GetExtension(output) == ".bson" ? [] : ["--encoding", "plain"];
        Assert.Equal(CommandLine.Succeeded, Run(["convert", Fixture(input), target, .. encoding]));
        Assert.Equal(File.ReadAllBytes(Fixture(expected)), File.ReadAllBytes(target));
    }

    [Fact]
    public void Data_tree_file_takes_its_compression_from_the_extension()
    {
        string target = Path.Combine(_folder, "out.lz4bson");

        Assert.Equal(CommandLine.Succeeded, Run("convert", Fixture("datatree/every_value_kind.json"), target));
        Assert.Equal(File.ReadAllBytes(Fixture("datatree/every_value_kind.lz4bson")), File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData("convert", "a.meshx", "b.animx")]
    [InlineData("convert", "a.meshx", "b.meshx", "--encoding", "zip")]
    [InlineData("convert", "a.txt", "b.meshx")]
    [InlineData("convert", "a.bson", "b.json", "--encoding", "lz4")]
    [InlineData("convert", "a.animx", "b.animj", "--encoding", "plain")]
    [InlineData("package", "tree", "a.resonitepackage", "b.meshx")]
    [InlineData("unknown")]
    public void Misuse_exits_with_the_usage_code(params string[] args)
    {
        Assert.Equal(CommandLine.Misused, Run(args));
    }

    [Fact]
    public void Unreadable_input_fails_with_a_message()
    {
        string garbage = Path.Combine(_folder, "garbage.animx");
        File.WriteAllBytes(garbage, [1, 2, 3, 4]);
        var errors = new StringWriter();

        Assert.Equal(CommandLine.Failed, CommandLine.Run(["info", garbage], TextWriter.Null, errors));
        Assert.NotEmpty(errors.ToString());
    }

    [Theory]
    [InlineData("{\"a\": ")]
    [InlineData("{\"a\": 1, \"a\": 2}")]
    [InlineData("[1, 2]")]
    public void Malformed_typed_json_fails_with_a_message(string json)
    {
        string input = Path.Combine(_folder, "bad.json");
        File.WriteAllText(input, json);
        var errors = new StringWriter();

        Assert.Equal(CommandLine.Failed, CommandLine.Run(["convert", input, Path.Combine(_folder, "out.bson")], TextWriter.Null, errors));
        Assert.NotEmpty(errors.ToString());
    }

    [Fact]
    public void Failed_write_leaves_no_file_behind()
    {
        // 1e39 overflows to infinity on read, which AnimJ has no way to write.
        string input = Path.Combine(_folder, "infinite.animj");
        File.WriteAllText(input, """
            {"name": "", "globalDuration": 0, "tracks": [{"trackType": "Discrete", "valueType": "float",
              "data": {"node": "N", "property": "P", "keyframes": [{"time": 0, "value": 1e39}]}}]}
            """);
        string target = Path.Combine(_folder, "out.animj");

        Assert.Equal(CommandLine.Failed, Run("convert", input, target));
        Assert.Equal([input], Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("clean_triangle.glb", CommandLine.Succeeded, "{\n  \"imports\": true,\n  \"findings\": {}\n}\n")]
    [InlineData("negative_texcoord.glb", ModelCheck.Refused, "{\n  \"imports\": false,\n  \"findings\": {\n    \"negative-texcoord\": 1\n  },\n  \"names\": {\n    \"negative-texcoord\": [\n      \"Textured/baseColor\"\n    ]\n  }\n}\n")]
    public void Check_prints_the_report_and_exits_3_when_the_file_would_not_import(string model, int exitCode, string report)
    {
        var output = new StringWriter();

        Assert.Equal(exitCode, CommandLine.Run(["check", Fixture($"import_checks/{model}")], output, TextWriter.Null));
        Assert.Equal(report, output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Check_leaves_out_a_finding_a_mod_fixes()
    {
        var output = new StringWriter();

        Assert.Equal(CommandLine.Succeeded,
            CommandLine.Run(["check", Fixture("import_checks/negative_texcoord.glb"), "--fixed", "negative-texcoord,blend-export-failed"], output, TextWriter.Null));
        Assert.Contains("\"findings\": {}", output.ToString());
    }

    [Theory]
    [InlineData("check", "a.txt")]
    [InlineData("check", "a.glb", "--fixed", "no-such-finding")]
    [InlineData("check", "a.glb", "--blender", "blender.exe")]
    [InlineData("check", "a.glb", "--fixed")]
    public void Check_misuse_exits_with_the_usage_code_before_the_model_is_opened(params string[] args) =>
        Assert.Equal(CommandLine.Misused, Run(args));

    [Fact]
    public void Image_to_dds_writes_the_chain_the_library_builds_and_decode_reads_it_back()
    {
        string target = Path.Combine(_folder, "out.dds");
        string source = Fixture("pngsuite/basn6a08.png");

        Assert.Equal(CommandLine.Succeeded, Run("image", "to-dds", source, target, "--filter", "kaiser", "--alpha-cutoff", "0.5"));

        RgbaImage levelZero = PngFormat.Read(File.ReadAllBytes(source)).Pixels.ToRgbaImage();
        DdsImage expected = MipChain.BuildDds(levelZero, new ChainSettings { Filter = MipFilter.Kaiser, AlphaCutoff = 0.5f });
        Assert.Equal(DdsStorage.Bgra8, expected.Storage);
        Assert.Equal(DdsFormat.Encode(expected.Storage, expected.Levels), File.ReadAllBytes(target));

        var output = new StringWriter();
        Assert.Equal(CommandLine.Succeeded, CommandLine.Run(["image", "decode", target], output, TextWriter.Null));
        JsonNode description = JsonNode.Parse(output.ToString())!;
        Assert.Equal("dds", description["format"]!.GetValue<string>());
        Assert.Equal("bgra8", description["storage"]!.GetValue<string>());
        Assert.Equal(DdsFormat.MipSizes(32, 32).Count, description["levels"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("--filter", "sinc")]
    [InlineData("--alpha-cutoff", "0")]
    [InlineData("--alpha-cutoff", "1.5")]
    [InlineData("--edge")]
    [InlineData("--sharpen", "2")]
    public void Image_to_dds_with_a_bad_option_is_misused_and_writes_nothing(params string[] options)
    {
        string target = Path.Combine(_folder, "out.dds");

        Assert.Equal(CommandLine.Misused, Run(["image", "to-dds", Fixture("pngsuite/basn6a08.png"), target, .. options]));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Image_to_dds_refuses_a_storage_too_small_for_the_image_and_writes_nothing()
    {
        string target = Path.Combine(_folder, "out.dds");

        Assert.Equal(CommandLine.Failed, Run("image", "to-dds", Fixture("pngsuite/basn6a16.png"), target, "--storage", "bgra8"));
        Assert.False(File.Exists(target));
    }

    private static int Run(params string[] args) => CommandLine.Run(args, TextWriter.Null, TextWriter.Null);

    private static string Fixture(string relativePath) => Path.Combine(FixtureFiles.Root, relativePath);

    [Theory]
    [InlineData("trns_rgb.png", PixelLayout.Rgba)]
    [InlineData("trns_gray4.png", PixelLayout.GrayAlpha)]
    public void Image_to_png_applies_the_transparent_colour(string name, PixelLayout layout)
    {
        string target = Path.Combine(_folder, "keyed.png");

        Assert.Equal(CommandLine.Succeeded, Run("image", "to-png", Fixture($"number_edges/images/{name}"), target));

        PixelImage written = PngFormat.Read(File.ReadAllBytes(target)).Pixels;
        Assert.Equal(layout, written.Layout);
        Assert.Contains((byte)0, written.Samples.Where((_, at) => at % written.Channels == written.Channels - 1));
    }
}
