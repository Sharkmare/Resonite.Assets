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
// corner by corner, with the conversion FbxToMesh gives in its PerShapeAsImported layout, which splits and names the
// blendshapes as the import does. The fixtures hold the PerChannel conversion; the two differ only in their blendshapes.
public class FbxEngineTests
{
    // The import drops this file's only blendshape (see The_import_drops_a_shape_without_normals); the rest is compared.
    private const string ShapeWithoutNormals = "synthetic_shape_without_normals.fbx";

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
        Mesh converted = FbxToMesh.Convert(path, new FbxMeshOptions { AllowedLosses = FbxToMesh.LossNames, BlendShapeLayout = FbxBlendShapeLayout.PerShapeAsImported }).Mesh;
        Mesh fixture = MeshXFormat.Read(Fixtures.PathOf($"fbx/{Path.GetFileNameWithoutExtension(input)}.converted.plain.meshx"));
        Assert.Equal(fixture.Positions, converted.Positions);
        if (input == ShapeWithoutNormals)
            converted.BlendShapes.Clear();
        string meshName = SingleMeshName(path);

        Mesh engine = GltfEngineTests.EngineImport(path, scene => FindHolder(scene.RootNode, meshName) ?? throw new InvalidOperationException($"No node is named '{meshName}'."));

        GltfEngineTests.AssertSameCorners(converted, engine, engineAlphaIsZero: false, compareTexcoords: true);
        Assert.Equal(converted.Bones.Count, engine.Bones.Count);
        foreach (Bone engineBone in engine.Bones)
        {
            Bone convertedBone = converted.Bones.Single(bone => bone.Name == engineBone.Name);
            GltfEngineTests.AssertClose(GltfEngineTests.Elements(convertedBone.BindPose), GltfEngineTests.Elements(engineBone.BindPose), 1e-6f, $"bind pose of {engineBone.Name}");
        }
        Assert.Equal(converted.BlendShapes.Select(shape => shape.Name), engine.BlendShapes.Select(shape => shape.Name));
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

    // The import makes a blendshape of every shape in a channel, each a single frame at weight 1, so a channel's
    // in-between shape becomes a shape of its own and the channel's weight no longer passes through it.
    [Fact]
    public void The_import_splits_an_in_between_shape_into_a_shape_of_its_own()
    {
        string path = Fixtures.PathOf("fbx/synthetic_in_between.fbx");
        Mesh engine = GltfEngineTests.EngineImport(path, scene => FindHolder(scene.RootNode, SingleMeshName(path))!);

        Assert.Equal(["Smile.Half", "Smile.Full"], engine.BlendShapes.Select(shape => shape.Name));
        Assert.All(engine.BlendShapes, shape => Assert.Equal(1f, Assert.Single(shape.Frames).Weight));
    }

    // Assimp's ShapeGeometry reads Indexes, Vertices and Normals together and skips a shape that lacks any of them.
    [Fact]
    public void The_import_drops_a_shape_without_normals()
    {
        string path = Fixtures.PathOf($"fbx/{ShapeWithoutNormals}");
        Mesh engine = GltfEngineTests.EngineImport(path, scene => FindHolder(scene.RootNode, SingleMeshName(path))!);

        Assert.Empty(engine.BlendShapes);
    }

    [Fact]
    public void A_shape_without_normals_reaches_the_engine_mesh()
    {
        var loaded = new EngineMeshX(Fixtures.PathOf($"fbx/{Path.GetFileNameWithoutExtension(ShapeWithoutNormals)}.converted.plain.meshx"));

        Elements.Assets.BlendShape shape = Assert.Single(loaded.BlendShapes);
        Assert.Equal("Blink", shape.Name);
        Assert.False(shape.HasNormals);
        Assert.Equal(-0.5f, shape[0].GetPositionDelta(2).y);
    }

    // The converted MeshX keeps the channel as one blendshape, and the engine hands every frame with its weight to the
    // renderer.
    [Fact]
    public void In_between_frames_reach_the_renderer_with_their_weights()
    {
        var loaded = new EngineMeshX(Fixtures.PathOf("fbx/synthetic_in_between.converted.plain.meshx"));
        var buffer = new Renderite.Shared.MeshBuffer();

        Elements.Assets.MeshBufferGenerator.EnsureValidBlendshapeLayout(loaded, buffer);

        Assert.Equal(["Smile"], loaded.BlendShapes.Select(shape => shape.Name));
        Assert.Equal([(0, 0, 0.4f), (0, 1, 1f)], buffer.BlendshapeBuffers.Select(frame => (frame.blendshapeIndex, frame.frameIndex, frame.frameWeight)));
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
