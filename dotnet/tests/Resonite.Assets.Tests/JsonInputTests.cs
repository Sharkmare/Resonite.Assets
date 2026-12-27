using System.Text.Json;
using Resonite.Assets.Animations;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Gltf;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public class JsonInputTests
{
    private static string FixtureFolder => Path.Combine(FixtureFiles.Root, "json_input");

    public static TheoryData<string, int> Cases()
    {
        var cases = new TheoryData<string, int>();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureFolder, "cases.json")));
        foreach (JsonElement entry in document.RootElement.GetProperty("cases").EnumerateArray())
            cases.Add(entry.GetProperty("file").GetString()!, entry.GetProperty("exit").GetInt32());
        return cases;
    }

    private static void Read(string name, byte[] file)
    {
        if (name.StartsWith("datatree_")) DataTreeJson.Parse(file);
        else if (name.StartsWith("animj_")) AnimJFormat.Parse(file);
        else GltfFile.Read(new MemoryStream(file), baseDirectory: null).Dispose();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Every_reader_refuses_what_the_others_refuse_and_accepts_the_controls(string name, int exit)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(FixtureFolder, name));
        if (exit == 0) Read(name, file);
        // The JSON reader refuses bad text too, so only the type shows the input check ran.
        else if (name.Contains("surrogate") || name.Contains("utf8") || name.Contains("byte_order")) Assert.Throws<InvalidDataException>(() => Read(name, file));
        // A value the tree cannot take is refused with what its conversion throws.
        else Assert.True(Assert.ThrowsAny<Exception>(() => Read(name, file)) is InvalidDataException or FormatException or ArgumentException or InvalidOperationException or JsonException);
    }
}
