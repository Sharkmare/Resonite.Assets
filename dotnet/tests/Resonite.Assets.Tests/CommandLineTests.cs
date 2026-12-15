using Resonite.Assets.Cli;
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

    private static int Run(params string[] args) => CommandLine.Run(args, TextWriter.Null, TextWriter.Null);

    private static string Fixture(string relativePath) => Path.Combine(FixtureFiles.Root, relativePath);
}
