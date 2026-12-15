using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Resonite.Assets.Fbx;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

// fixtures/fbx is written by build_fbx_fixtures.py, which writes each outline from the same spec as the file.
public class FbxTests
{
    private static JsonNode Manifest() => JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf("fbx/cases.json")))!;

    public static TheoryData<string> CaseInputs() => [.. Manifest()["cases"]!.AsArray().Select(entry => entry!["input"]!.GetValue<string>())];

    public static TheoryData<string> MalformedInputs() => [.. Manifest()["malformed"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    [Theory]
    [MemberData(nameof(CaseInputs))]
    public void The_node_tree_matches_the_outline_it_was_written_from(string input)
    {
        JsonNode entry = Manifest()["cases"]!.AsArray().Single(candidate => candidate!["input"]!.GetValue<string>() == input)!;
        FbxDocument document = FbxDocument.Read(FixtureFiles.PathOf($"fbx/{input}"));
        JsonNode expected = JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf($"fbx/{entry["outline"]!.GetValue<string>()}")))!;

        Assert.Equal(entry["binary"]!.GetValue<bool>(), document.IsBinary);
        Assert.Equal(entry["version"]!.GetValue<int>(), document.Version);
        Assert.Equal(expected.ToJsonString(), Outline(document.Nodes).ToJsonString());
    }

    [Theory]
    [MemberData(nameof(MalformedInputs))]
    public void A_malformed_file_is_refused(string input) =>
        Assert.Throws<InvalidDataException>(() => FbxDocument.Read(FixtureFiles.PathOf($"fbx/{input}")));

    [Fact]
    public void A_compressed_array_that_claims_more_than_deflate_can_hold_is_refused()
    {
        byte[] bytes = File.ReadAllBytes(FixtureFiles.PathOf("fbx/binary_7400.fbx"));
        int vertices = bytes.AsSpan().IndexOf("Vertices"u8) + "Vertices".Length + 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(vertices), 400_000_000);
        Assert.Throws<InvalidDataException>(() => FbxDocument.Read(bytes));
    }

    [Theory]
    [InlineData("Node: 1 {")]
    [InlineData("Node: *3 {\n a: 1,2\n}")]
    [InlineData("Node: \"open")]
    [InlineData("Node 1")]
    public void Malformed_ascii_is_refused(string text) =>
        Assert.Throws<InvalidDataException>(() => FbxDocument.Read(System.Text.Encoding.UTF8.GetBytes(text)));

    [Theory]
    [InlineData("NaN", "S:NaN")]
    [InlineData("Infinity", "S:Infinity")]
    [InlineData("1.", "D:3ff0000000000000")]
    [InlineData("-", "S:-")]
    [InlineData("1.2.3", "S:1.2.3")]
    [InlineData("2e", "S:2e")]
    [InlineData("+5", "L:5")]
    public void Ascii_numbers_follow_one_grammar(string word, string expected) =>
        Assert.Equal(expected, Token(FbxDocument.Read(System.Text.Encoding.UTF8.GetBytes($"Node: {word}\n")).Nodes[0].Properties[0]));

    private static JsonArray Outline(IReadOnlyList<FbxNode> nodes) =>
        [.. nodes.Select(node => (JsonNode)new JsonObject
        {
            ["name"] = node.Name,
            ["properties"] = new JsonArray([.. node.Properties.Select(property => (JsonNode)JsonValue.Create(Token(property))!)]),
            ["children"] = Outline(node.Children),
        })];

    private static string Token(FbxProperty property) => property.Value switch
    {
        float value => $"F:{BitConverter.SingleToUInt32Bits(value):x8}",
        double value => $"D:{BitConverter.DoubleToUInt64Bits(value):x16}",
        bool value => $"C:{(value ? 1 : 0)}",
        string value => $"S:{value}",
        byte[] value => $"R:{Convert.ToHexStringLower(value)}",
        float[] values => ArrayToken(property.Type, values.Length, values.SelectMany(value => BitConverter.GetBytes(value))),
        double[] values => ArrayToken(property.Type, values.Length, values.SelectMany(value => BitConverter.GetBytes(value))),
        long[] values => ArrayToken(property.Type, values.Length, values.SelectMany(value => BitConverter.GetBytes(value))),
        int[] values => ArrayToken(property.Type, values.Length, values.SelectMany(value => BitConverter.GetBytes(value))),
        bool[] values => ArrayToken(property.Type, values.Length, values.Select(value => (byte)(value ? 1 : 0))),
        _ => $"{property.Type}:{property.Value}",
    };

    private static string ArrayToken(char type, int length, IEnumerable<byte> littleEndian) =>
        $"{type}[{length}]:{Convert.ToHexStringLower(SHA256.HashData([.. littleEndian]))}";
}
