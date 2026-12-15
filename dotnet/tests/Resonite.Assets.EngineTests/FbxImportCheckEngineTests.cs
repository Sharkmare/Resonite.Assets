#if ENGINE
using Assimp;
using Resonite.Assets.Fbx;
using Resonite.Assets.ImportChecks;
using EngineMeshX = Elements.Assets.MeshX;

namespace Resonite.Assets.EngineTests;

/// <summary>Each FBX finding's count against what Assimp, PreprocessScene and ImportMesh do to the file.</summary>
public class FbxImportCheckEngineTests
{
    private static string PathOf(string name) => Fixtures.PathOf($"fbx/{name}.fbx");

    private static Scene Import(string name)
    {
        using var context = new AssimpContext { Scale = 1f };
        Scene scene = context.ImportFile(PathOf(name), GltfEngineTests.ImporterFlags);
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        return scene;
    }

    private static IEnumerable<Node> Nodes(Node node) => node.Children.SelectMany(Nodes).Prepend(node);

    private static EngineMeshX EngineMesh(Scene scene) => GltfEngineTests.ImportMesh([.. Enumerable.Range(0, scene.MeshCount)], scene);

    private static string[] ShapeNames(EngineMeshX meshx) => [.. meshx.BlendShapes.Select(shape => shape.Name)];

    private static ImportFinding? Finding(string name, string id) => FbxImportCheck.Check(PathOf(name)).Findings.SingleOrDefault(finding => finding.Id == id);

    [Theory]
    [InlineData("blender_shape_keys")]
    [InlineData("synthetic_mesh")]
    [InlineData("synthetic_blendshape_findings")]
    public void Every_renamed_channel_arrives_as_channel_dot_shape(string name)
    {
        string[] imported = ShapeNames(EngineMesh(Import(name)));
        ImportFinding finding = Finding(name, FbxImportCheck.BlendshapeRenamed)!;

        string[] channels = [.. finding.Names.Select(label => label[(label.IndexOf('/') + 1)..])];
        Assert.DoesNotContain(imported, channels.Contains);
        Assert.All(channels, channel => Assert.Contains(imported, shape => shape.StartsWith(channel + ".", StringComparison.Ordinal)));
        Assert.Equal(imported.Length, finding.Count);
    }

    [Fact]
    public void The_import_renames_a_duplicate_and_strips_a_shape_that_moves_nothing()
    {
        const string Name = "synthetic_blendshape_findings";
        EngineMeshX meshx = EngineMesh(Import(Name));
        string[] before = ShapeNames(meshx);
        meshx.StripEmptyBlendshapes();
        string[] stripped = [.. before.Except(ShapeNames(meshx))];

        Assert.Equal(["Open.Open", "Smile.Smile", "Smile.Smile_", "Still.Still"], before);
        Assert.Equal(before.Count(shape => shape.EndsWith('_') && before.Contains(shape.TrimEnd('_'))), Finding(Name, GltfImportCheck.DuplicateBlendshapeName)!.Count);
        Assert.Equal(stripped.Select(shape => $"Face/{shape}"), Finding(Name, GltfImportCheck.EmptyBlendshapeStripped)!.Names);
    }

    [Fact]
    public void Assimp_and_the_preprocess_keep_the_mirror_of_each_node_the_check_names()
    {
        const string Name = "synthetic_mirrored_nodes";
        string[] mirrored = [.. Nodes(Import(Name).RootNode).Where(node => node.Transform.Determinant() < 0).Select(node => node.Name)];

        Assert.Equal(["Depth Mirror", "Mirror"], mirrored.Order(StringComparer.Ordinal));
        Assert.Equal(mirrored.Order(StringComparer.Ordinal), Finding(Name, GltfImportCheck.NegativeScaleNode)!.Names.Order(StringComparer.Ordinal));
    }

    // LimitBoneWeights keeps the four heaviest of the five influences and renormalises them.
    [Fact]
    public void The_import_drops_the_lightest_of_five_influences_on_the_vertex_the_check_counts()
    {
        const string Name = "synthetic_five_influences";
        EngineMeshX meshx = EngineMesh(Import(Name));
        Elements.Assets.BoneBinding[] trimmed = [.. Enumerable.Range(0, meshx.VertexCount)
            .Select(vertex => meshx.GetVertex(vertex).BoneBinding)
            .Where(binding => binding.weight3 > 0f)];

        Elements.Assets.BoneBinding binding = Assert.Single(trimmed);
        string[] bones = [.. new[] { binding.boneIndex0, binding.boneIndex1, binding.boneIndex2, binding.boneIndex3 }.Select(index => meshx.GetBone(index).Name)];
        Assert.Equal(["Bone 1", "Bone 2", "Bone 3", "Bone 4"], bones);
        Assert.Equal(1f, binding.weight0 + binding.weight1 + binding.weight2 + binding.weight3, 5);
        Assert.Equal(trimmed.Length, Finding(Name, GltfImportCheck.BoneInfluencesOver4)!.Count);
    }

    // The package route writes the PerChannel mesh, so drivers keep the channel names Blender wrote.
    [Fact]
    public void The_converted_mesh_keeps_the_channel_names_the_import_renames()
    {
        const string Name = "blender_shape_keys";
        var converted = new EngineMeshX(Fixtures.PathOf($"fbx/{Name}.converted.plain.meshx"));
        ImportFinding finding = Finding(Name, FbxImportCheck.BlendshapeRenamed)!;

        Assert.Equal(finding.Names.Select(label => label[(label.IndexOf('/') + 1)..]), ShapeNames(converted));
        Assert.DoesNotContain(ShapeNames(EngineMesh(Import(Name))), ShapeNames(converted).Contains);
    }
}
#endif
