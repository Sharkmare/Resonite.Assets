using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public class FixtureTests
{
    public static TheoryData<string> GeneratedFiles() => [.. FixtureFiles.Generate().Select(file => file.RelativePath)];

    [Theory]
    [MemberData(nameof(GeneratedFiles))]
    public void Checked_in_fixture_matches_what_the_catalog_generates(string relativePath)
    {
        byte[] generated = FixtureFiles.Generate().Single(file => file.RelativePath == relativePath).Bytes;
        string path = FixtureFiles.PathOf(relativePath);
        if (Environment.GetEnvironmentVariable(FixtureFiles.WriteVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, generated);
        }
        Assert.True(File.Exists(path), $"Missing fixture {relativePath}; run the tests with {FixtureFiles.WriteVariable}=1.");
        Assert.Equal(generated, File.ReadAllBytes(path));
    }

    [Theory]
    [MemberData(nameof(GeneratedFiles))]
    public void Every_encoding_decodes_to_the_plain_fixture(string relativePath)
    {
        string path = FixtureFiles.PathOf(relativePath);
        string[] parts = Path.GetFileName(relativePath).Split('.');
        switch (Path.GetExtension(relativePath))
        {
            case ".meshx":
                byte[] meshPlain = File.ReadAllBytes(PlainSibling(path, parts));
                Mesh mesh = MeshXFormat.Read(path);
                // As in the engine, reading a MeshX stops at a vertex count of zero.
                if (mesh.VertexCount > 0)
                    Assert.Equal(meshPlain, MeshXFormat.ToArray(mesh, AssetEncoding.Plain));
                break;
            case ".animx":
                byte[] animationPlain = File.ReadAllBytes(PlainSibling(path, parts));
                Assert.Equal(animationPlain, AnimXFormat.ToArray(AnimXFormat.Read(path), AssetEncoding.Plain));
                break;
            case ".animj":
                byte[] imported = File.ReadAllBytes(Path.ChangeExtension(path, ".imported.plain.animx"));
                Assert.Equal(imported, AnimXFormat.ToArray(AnimJFormat.Read(path), AssetEncoding.Plain));
                break;
            case ".brson" or ".lz4bson" or ".7zbson" or ".frdt":
                byte[] bson = File.ReadAllBytes(Path.ChangeExtension(path, ".bson"));
                Assert.Equal(bson, Bson.Write(DataTreeFile.Read(path)));
                break;
            case ".json" when relativePath.StartsWith("datatree/", StringComparison.Ordinal):
                Assert.Equal(File.ReadAllBytes(Path.ChangeExtension(path, ".bson")), Bson.Write(DataTreeJson.Parse(File.ReadAllBytes(path))));
                break;
        }
    }

    private static string PlainSibling(string path, string[] parts)
        => Path.Combine(Path.GetDirectoryName(path)!, $"{string.Join('.', parts[..^2])}.plain.{parts[^1]}");
}
