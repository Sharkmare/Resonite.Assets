#if ENGINE
using Assimp;
using Resonite.Assets.ImportChecks;
using EngineMeshX = Elements.Assets.MeshX;

namespace Resonite.Assets.EngineTests;

/// <summary>Each import-check fixture imported through the engine shows the finding the check reports.</summary>
public class ImportCheckEngineTests
{
    // An access violation, as Windows reports it in the exit code of a process that died of one.
    private const int AccessViolation = unchecked((int)0xC0000005);

    private static string PathOf(string name) => Fixtures.PathOf($"import_checks/{name}.glb");

    private static Scene Import(string name) => ImportFile(PathOf(name));

    private static Scene ImportFile(string path)
    {
        using var context = new AssimpContext { Scale = 1f };
        return context.ImportFile(path, GltfEngineTests.ImporterFlags);
    }

    private static EngineMeshX EngineMesh(Scene scene)
    {
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        EngineMeshX meshx = GltfEngineTests.ImportMesh([.. Enumerable.Range(0, scene.MeshCount)], scene);
        meshx.StripEmptyBlendshapes();
        return meshx;
    }

    private static string[] BlendshapeNames(EngineMeshX meshx) => [.. Enumerable.Range(0, meshx.BlendShapeCount).Select(index => meshx.GetBlendShape(index).Name)];

    [Fact]
    public void ACleanFileImports() => Assert.Equal(1, Import("clean_triangle").MeshCount);

    [Fact]
    public void ANegativeTexcoordRefusesTheFile()
    {
        AssimpException refusal = Assert.Throws<AssimpException>(() => Import("negative_texcoord"));
        Assert.Contains("texCoord", refusal.Message);
        Assert.False(GltfImportCheck.Check(PathOf("negative_texcoord")).ImportsAtAll);
    }

    [Fact]
    public void ATexcoordThatIsNotAUintRefusesTheFile()
    {
        AssimpException refusal = Assert.Throws<AssimpException>(() => Import("texcoord_not_uint"));
        Assert.Contains("uint", refusal.Message);
    }

    // Each spelling alone, so one refusal cannot stand in for another.
    [Theory]
    [InlineData("0", false)]
    [InlineData("-0", false)]
    [InlineData("4294967295", false)]
    [InlineData("0.0", true)]
    [InlineData("1.5", true)]
    [InlineData("-1", true)]
    [InlineData("1e0", true)]
    [InlineData("\"0\"", true)]
    [InlineData("true", true)]
    [InlineData("null", true)]
    [InlineData("4294967296", true)]
    public void TheCheckRefusesExactlyTheSpellingsAssimpRefuses(string spelling, bool refused)
    {
        string path = Path.Combine(Path.GetTempPath(), $"texcoord-{Guid.NewGuid():N}.gltf");
        try
        {
            File.WriteAllText(path, TexturedTriangle(spelling));
            Assert.Equal(refused, Record.Exception(() => ImportFile(path)) is AssimpException);
            Assert.Equal(refused, !GltfImportCheck.Check(path).ImportsAtAll);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Text, because a parsed number would lose the spelling under test.
    private static string TexturedTriangle(string spelling)
    {
        byte[] positions = new byte[36];
        System.Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, positions, 0, positions.Length);
        const string Template = """
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
             "buffers":[{"byteLength":36,"uri":"data:application/octet-stream;base64,POSITIONS"}],
             "bufferViews":[{"buffer":0,"byteLength":36}],
             "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}],
             "images":[{"uri":"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="}],
             "textures":[{"source":0}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0},"material":0}]}],
             "materials":[{"name":"Textured","pbrMetallicRoughness":{"baseColorTexture":{"index":0,"texCoord":SPELLING}}}]}
            """;
        return Template.Replace("POSITIONS", Convert.ToBase64String(positions)).Replace("SPELLING", spelling);
    }

    // Places Assimp never reads, which must neither refuse the file nor be reported.
    [Fact]
    public void ATexcoordAssimpNeverReadsDoesNotRefuseTheFile()
    {
        Assert.Equal(1, Import("texcoord_unread").MeshCount);
        Assert.True(GltfImportCheck.Check(PathOf("texcoord_unread")).ImportsAtAll);
    }

    [Fact]
    public void ATexcoordOnAMaterialOnlyAnAnimatedNodeDrawsRefusesTheFile()
    {
        Assert.Throws<AssimpException>(() => Import("texcoord_on_an_animated_node"));
        Assert.False(GltfImportCheck.Check(PathOf("texcoord_on_an_animated_node")).ImportsAtAll);
    }

    [Theory]
    [InlineData("\"scene\":0,\"scenes\":[{\"nodes\":[0]}],", false)]
    [InlineData("\"scenes\":[{\"nodes\":[0]}],", false)]
    [InlineData("\"scene\":-0,\"scenes\":[{}],", false)]
    [InlineData("\"scene\":0,\"scenes\":[{\"nodes\":[]}],", false)]
    [InlineData("", true)]
    [InlineData("\"scene\":0,", true)]
    [InlineData("\"scenes\":[],", true)]
    [InlineData("\"scenes\":null,", true)]
    [InlineData("\"scenes\":{},", true)]
    [InlineData("\"scene\":1,\"scenes\":[{}],", true)]
    [InlineData("\"scene\":-1,\"scenes\":[{}],", true)]
    [InlineData("\"scene\":0.0,\"scenes\":[{}],", true)]
    [InlineData("\"scene\":1e0,\"scenes\":[{},{}],", true)]
    [InlineData("\"scene\":\"0\",\"scenes\":[{}],", true)]
    [InlineData("\"scene\":null,\"scenes\":[{}],", true)]
    public void TheCheckRefusesExactlyTheScenesAssimpRefuses(string members, bool refused)
    {
        string path = Path.Combine(Path.GetTempPath(), $"scene-{Guid.NewGuid():N}.gltf");
        try
        {
            File.WriteAllText(path, TexturedTriangle("0").Replace("\"scene\":0,\"scenes\":[{\"nodes\":[0]}],", members));
            Assert.Equal(refused, Record.Exception(() => ImportFile(path)) is AssimpException);
            Assert.Equal(refused, !GltfImportCheck.Check(path).ImportsAtAll);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AMaterialOfAMeshOutsideTheSceneReachesNoImportedNode()
    {
        Scene scene = Import("material_of_an_undrawn_mesh");
        IEnumerable<string> drawn = Tree(scene.RootNode).SelectMany(node => node.MeshIndices).Select(mesh => scene.Materials[scene.Meshes[mesh].MaterialIndex].Name);
        Assert.DoesNotContain("Undrawn", drawn);
    }

    [Fact]
    public void BlendshapesOfAMeshOutsideTheSceneReachNoImportedNode()
    {
        Scene scene = Import("blendshapes_of_an_undrawn_mesh");
        Assert.All(Tree(scene.RootNode).SelectMany(node => node.MeshIndices), mesh => Assert.Empty(scene.Meshes[mesh].MeshAnimationAttachments));
    }

    private static IEnumerable<Node> Tree(Node node) => node.Children.SelectMany(Tree).Prepend(node);

    [Theory]
    [InlineData("morph_normals_without_buffer_view")]
    [InlineData("shape_key_on_a_loose_vertex")]
    [InlineData("shape_key_missing_a_small_material")]
    public void AnAccessorWithoutDataRefusesTheFile(string name)
    {
        AssimpException refusal = Assert.Throws<AssimpException>(() => Import(name));
        Assert.Contains("data is null", refusal.Message);
    }

    [Fact]
    public void ASkinWithoutInverseBindMatricesCrashesTheProcess()
    {
        Assert.Equal(0, AssimpChild.ExitCodeOf(PathOf("influences_over_four"), GltfEngineTests.ImporterFlags));
        Assert.Equal(AccessViolation, AssimpChild.ExitCodeOf(PathOf("skin_without_inverse_bind_matrices"), GltfEngineTests.ImporterFlags));
    }

    [Fact]
    public void TheStripRemovesOnlyTheShapeUnderTheThreshold() => Assert.Equal(["Edge"], BlendshapeNames(EngineMesh(Import("faint_blendshape"))));

    // The second morph target has no targetNames entry, so the engine names its blendshape empty.
    [Fact]
    public void AMorphTargetWithoutANameImportsUnnamed() => Assert.Equal(["Open", ""], BlendshapeNames(EngineMesh(Import("unnamed_blendshape"))));

    [Fact]
    public void ADuplicateNameIsRenamed() => Assert.Equal(["Smile", "Smile_"], BlendshapeNames(EngineMesh(Import("duplicate_blendshape_names"))));

    [Fact]
    public void AssimpReadsTheDefaultWeightsTheImportThenIgnores() =>
        Assert.Equal([0.5f, 0f], Import("morph_target_weights").Meshes[0].MeshAnimationAttachments.Select(attachment => attachment.Weight));

    [Fact]
    public void AnUnweightedJointStaysABone() => Assert.Equal(3, EngineMesh(Import("joint_without_weights")).BoneCount);

    // A mesh no skinned node places gets no bones, so its neutral_bone weights are never bound.
    [Fact]
    public void AnUnskinnedMeshGetsNoBones() => Assert.False(Import("neutral_bone_on_unskinned_mesh").Meshes[0].HasBones);

    [Fact]
    public void NeutralBoneArrivesAsABone() => Assert.Contains("neutral_bone", Import("neutral_bone_vertices").Meshes[0].Bones.Select(bone => bone.Name));

    [Fact]
    public void VertexColoursReachTheImporter() => Assert.True(Import("vertex_colours").Meshes[0].HasVertexColors(0));
}
#endif
