#if ENGINE
using System.Text.Json;
using Assimp;
using Resonite.Assets.Fbx;
using Resonite.Assets.Meshes;
using Bone = Resonite.Assets.Meshes.Bone;
using EngineMeshX = Elements.Assets.MeshX;
using Mesh = Resonite.Assets.Meshes.Mesh;

namespace Resonite.Assets.EngineTests;

// Imports each FBX that Blender exported the way FrooxEngine.ModelImporter does (see GltfEngineTests) and compares it,
// corner by corner, with the MeshX FbxToMesh wrote to fixtures/fbx; the hand-written ASCII file is compared the same way. The converter names a blendshape after its channel,
// where Assimp names it "channel.shape"; Blender names both after the shape key.
public class FbxEngineTests
{
    public static TheoryData<string> Cases()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Fixtures.PathOf("fbx/conversions.json")));
        return [.. manifest.RootElement.GetProperty("cases").EnumerateArray().Select(entry => entry.GetProperty("input").GetString()!)];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Converter_matches_the_engine_import(string input)
    {
        string path = Fixtures.PathOf($"fbx/{input}");
        Mesh converted = MeshXFormat.Read(Fixtures.PathOf($"fbx/{Path.GetFileNameWithoutExtension(input)}.converted.plain.meshx"));
        string meshName = SingleMeshName(path);

        Mesh engine = GltfEngineTests.EngineImport(path, scene => FindHolder(scene.RootNode, meshName) ?? throw new InvalidOperationException($"No node is named '{meshName}'."));

        GltfEngineTests.AssertSameCorners(converted, engine, engineAlphaIsZero: false, compareTexcoords: true);
        Assert.Equal(converted.Bones.Count, engine.Bones.Count);
        foreach (Bone engineBone in engine.Bones)
        {
            Bone convertedBone = converted.Bones.Single(bone => bone.Name == engineBone.Name);
            GltfEngineTests.AssertClose(GltfEngineTests.Elements(convertedBone.BindPose), GltfEngineTests.Elements(engineBone.BindPose), 1e-6f, $"bind pose of {engineBone.Name}");
        }
        Assert.Equal(converted.BlendShapes.Select(shape => $"{shape.Name}.{shape.Name}"), engine.BlendShapes.Select(shape => shape.Name));
        Assert.Equal(converted.Tangents is not null, engine.Tangents is not null);
    }

    // Blender writes colours as sRGB, the converter keeps them under that profile, and the engine turns them into the
    // linear colours its own import stores: the renderer gets the same colours by either route.
    [Fact]
    public void The_renderer_gets_the_colours_the_import_gives()
    {
        const string Input = "blender_polygons";
        string path = Fixtures.PathOf($"fbx/{Input}.fbx");
        Mesh engine = GltfEngineTests.EngineImport(path, scene => FindHolder(scene.RootNode, SingleMeshName(path))!);
        var loaded = new EngineMeshX(Fixtures.PathOf($"fbx/{Input}.converted.plain.meshx"));

        string[] rendered = [.. loaded.RawColors.Take(loaded.VertexCount)
            .Select(colour => Elements.Core.ColorProfileHelper.ConvertProfile(in colour, loaded.Profile, Renderite.Shared.ColorProfile.Linear))
            .Select(colour => ColourText(colour.r, colour.g, colour.b, colour.a)).Distinct().Order(StringComparer.Ordinal)];
        string[] imported = [.. engine.Colors!.Select(colour => ColourText(colour.R, colour.G, colour.B, colour.A)).Distinct().Order(StringComparer.Ordinal)];

        Assert.Equal(Renderite.Shared.ColorProfile.sRGB, loaded.Profile);
        Assert.Equal(imported, rendered);
    }

    private static string ColourText(float r, float g, float b, float a) => $"{BitConverter.SingleToInt32Bits(r):X8} {BitConverter.SingleToInt32Bits(g):X8} {BitConverter.SingleToInt32Bits(b):X8} {BitConverter.SingleToInt32Bits(a):X8}";

    private static string SingleMeshName(string path)
    {
        FbxDocument document = FbxDocument.Read(path);
        FbxNode model = document.Node("Objects")!.Children.Single(node => node.Name == "Model" && (string)node.Properties[2].Value == "Mesh");
        string full = (string)model.Properties[1].Value;
        return full.Contains('\0') ? full[..full.IndexOf('\0')] : full[(full.IndexOf("::", StringComparison.Ordinal) + 2)..];
    }

    private static Node? FindHolder(Node node, string name) =>
        node.Name == name && node.MeshCount > 0 ? node : node.Children.Select(child => FindHolder(child, name)).FirstOrDefault(found => found is not null);
}
#endif
