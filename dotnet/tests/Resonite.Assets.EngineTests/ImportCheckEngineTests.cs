#if ENGINE
using Assimp;
using Resonite.Assets.ImportChecks;
using EngineMeshX = Elements.Assets.MeshX;

namespace Resonite.Assets.EngineTests;

// Each import-check fixture imported through the engine's Assimp with the importer's flags, the engine's PreprocessScene
// and its ImportMesh loops, to show the finding the check reports for it is what the engine does.
public class ImportCheckEngineTests
{
    // An access violation, as Windows reports it in the exit code of a process that died of one.
    private const int AccessViolation = unchecked((int)0xC0000005);

    private static string PathOf(string name) => Fixtures.PathOf($"import_checks/{name}.glb");

    private static Scene Import(string name)
    {
        using var context = new AssimpContext { Scale = 1f };
        return context.ImportFile(PathOf(name), GltfEngineTests.ImporterFlags);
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
    public void AnAccessorWithoutDataRefusesTheFile()
    {
        AssimpException refusal = Assert.Throws<AssimpException>(() => Import("morph_normals_without_buffer_view"));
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

    // The second morph target has no targetNames entry: the engine names its blendshape after Assimp's anim mesh, empty.
    [Fact]
    public void AMorphTargetWithoutANameImportsUnnamed() => Assert.Equal(["Open", ""], BlendshapeNames(EngineMesh(Import("unnamed_blendshape"))));

    [Fact]
    public void ADuplicateNameIsRenamed() => Assert.Equal(["Smile", "Smile_"], BlendshapeNames(EngineMesh(Import("duplicate_blendshape_names"))));

    [Fact]
    public void AssimpReadsTheDefaultWeightsTheImportThenIgnores() =>
        Assert.Equal([0.5f, 0f], Import("morph_target_weights").Meshes[0].MeshAnimationAttachments.Select(attachment => attachment.Weight));

    [Fact]
    public void AnUnweightedJointStaysABone() => Assert.Equal(3, EngineMesh(Import("joint_without_weights")).BoneCount);

    // A mesh no skinned node places gets no bones at all, so its vertices weighted to neutral_bone are never bound to it.
    [Fact]
    public void AnUnskinnedMeshGetsNoBones() => Assert.False(Import("neutral_bone_on_unskinned_mesh").Meshes[0].HasBones);

    [Fact]
    public void NeutralBoneArrivesAsABone() => Assert.Contains("neutral_bone", Import("neutral_bone_vertices").Meshes[0].Bones.Select(bone => bone.Name));

    [Fact]
    public void VertexColoursReachTheImporter() => Assert.True(Import("vertex_colours").Meshes[0].HasVertexColors(0));
}
#endif
