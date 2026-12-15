#if ENGINE
using System.Reflection;
using Assimp;
using Elements.Core;
using Resonite.Assets.Gltf;
using Resonite.Assets.ImportChecks;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;
using Bone = Resonite.Assets.Meshes.Bone;
using Mesh = Resonite.Assets.Meshes.Mesh;

namespace Resonite.Assets.EngineTests;

/// How the engine places a node whose transform mirrors: Assimp, PreprocessScene, then ModelImporter.ImportNode's Decompose.
public class NegativeScaleEngineTests
{
    private const string Fixture = "negative_scale_node";
    private const float Tolerance = 1e-5f;

    private static readonly MethodInfo ToEngine = EngineLibraries.FrooxEngine.GetType("FrooxEngine.AssimpExtensions")!
        .GetMethod("ToEngine", BindingFlags.Public | BindingFlags.Static, [typeof(Matrix4x4)])!;

    private static string PathOf(string name) => Fixtures.PathOf($"import_checks/{name}.glb");

    private static Scene Import(PostProcessSteps flags)
    {
        using var context = new AssimpContext { Scale = 1f };
        Scene scene = context.ImportFile(PathOf(Fixture), flags);
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        return scene;
    }

    private static IEnumerable<Node> Nodes(Node node) => node.Children.SelectMany(Nodes).Prepend(node);

    private static float4x4 EngineMatrix(Node node) => (float4x4)ToEngine.Invoke(null, [node.Transform])!;

    // ImportNode: Decompose, then the slot takes the scale, the normalized rotation and the position.
    private static float4x4 SlotMatrix(float4x4 matrix)
    {
        matrix.Decompose(out float3 position, out floatQ rotation, out float3 scale);
        return float4x4.Transform(position, rotation.Normalized, scale);
    }

    private static void AssertClose(float4 expected, float4 actual)
    {
        Assert.True(MathX.Distance(expected, actual) < Tolerance, $"expected {expected}, got {actual}");
    }

    [Fact]
    public void Assimp_and_the_preprocess_keep_the_mirror_the_check_counts()
    {
        Node[] mirrored = [.. Nodes(Import(GltfEngineTests.ImporterFlags).RootNode).Where(node => EngineMatrix(node).Determinant3x3 < 0)];

        Assert.Equal(["Matrix Mirror", "Triangle"], mirrored.Select(node => node.Name).Order(StringComparer.Ordinal));
        ImportFinding finding = Assert.Single(GltfImportCheck.Check(PathOf(Fixture)).Findings, finding => finding.Id == GltfImportCheck.NegativeScaleNode);
        Assert.Equal(mirrored.Length, finding.Count);
    }

    [Fact]
    public void The_slot_of_a_mirrored_node_loses_the_mirror_on_its_X_axis()
    {
        foreach (Node node in Nodes(Import(GltfEngineTests.ImporterFlags).RootNode).Where(node => node.Name is "Matrix Mirror" or "Triangle"))
        {
            float4x4 file = EngineMatrix(node);
            float4x4 slot = SlotMatrix(file);

            Assert.True(slot.Determinant3x3 > 0, node.Name);
            AssertClose(-file.Column0, slot.Column0);
            AssertClose(file.Column1, slot.Column1);
            AssertClose(file.Column2, slot.Column2);
            AssertClose(file.Column3, slot.Column3);
        }
    }

    [Fact]
    public void A_node_that_turns_rather_than_mirrors_keeps_its_transform()
    {
        Node turned = Nodes(Import(GltfEngineTests.ImporterFlags).RootNode).Single(node => node.Name == "Turned");
        float4x4 file = EngineMatrix(turned);
        float4x4 slot = SlotMatrix(file);

        foreach ((float4 expected, float4 actual) in new[] { (file.Column0, slot.Column0), (file.Column1, slot.Column1), (file.Column2, slot.Column2), (file.Column3, slot.Column3) })
            AssertClose(expected, actual);
    }

    [Fact]
    public void A_node_in_no_scene_is_not_imported() =>
        Assert.DoesNotContain("Unplaced", Nodes(Import(GltfEngineTests.ImporterFlags).RootNode).Select(node => node.Name));

    [Fact]
    public void A_written_mirrored_joint_holds_the_mesh_at_rest_through_the_import()
    {
        string path = WriteSkin(new MeshGltfOptions());

        Assert.DoesNotContain(GltfImportCheck.Check(path).Findings, finding => finding.Id == GltfImportCheck.NegativeScaleNode);
        foreach ((string bone, float4x4 meshSlot, float4x4 skinned) in RestPoses(path))
            foreach ((float4 expected, float4 actual) in Columns(meshSlot, skinned))
                AssertClose(expected, actual);
    }

    [Fact]
    public void Without_the_bake_the_import_misplaces_the_mirrored_joint()
    {
        string path = WriteSkin(new MeshGltfOptions { BakeJointMirrors = false });

        Assert.Equal(1, Assert.Single(GltfImportCheck.Check(path).Findings, finding => finding.Id == GltfImportCheck.NegativeScaleNode).Count);
        (string _, float4x4 meshSlot, float4x4 skinned) = Assert.Single(RestPoses(path), pose => pose.Bone == "Mirrored");
        Assert.Contains(Columns(meshSlot, skinned), pair => MathX.Distance(pair.Expected, pair.Actual) > 0.1f);
    }

    private static (float4 Expected, float4 Actual)[] Columns(float4x4 expected, float4x4 actual) =>
        [(expected.Column0, actual.Column0), (expected.Column1, actual.Column1), (expected.Column2, actual.Column2), (expected.Column3, actual.Column3)];

    // Two joints, one whose bind pose mirrors and turns, each holding half of every vertex.
    private static string WriteSkin(MeshGltfOptions options)
    {
        float turn = MathF.PI / 6;
        var mesh = new Mesh
        {
            Positions = [new Float3(0, 0, 0), new Float3(1, 0, 0), new Float3(0, 1, 0)],
            Normals = [new Float3(0, 0, 1), new Float3(0, 0, 1), new Float3(0, 0, 1)],
            BoneBindings = [.. Enumerable.Repeat(new BoneBinding(0, 1, -1, -1, 0.5f, 0.5f, 0, 0), 3)],
        };
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, [0, 1, 2]));
        mesh.Bones.Add(new Bone("Upright", Float4x4.Identity with { M03 = 0.25f }));
        mesh.Bones.Add(new Bone("Mirrored", new Float4x4(
            -MathF.Cos(turn), -MathF.Sin(turn), 0, 0.5f,
            -MathF.Sin(turn), MathF.Cos(turn), 0, -0.75f,
            0, 0, 2, 0.125f,
            0, 0, 0, 1)));
        string path = Path.Combine(Path.GetTempPath(), $"resonite-assets-mirrored-joint-{options.BakeJointMirrors}-{Environment.ProcessId}.glb");
        File.WriteAllBytes(path, MeshToGltf.Convert(mesh, options).Glb);
        return path;
    }

    // Each bone's slot as ImportNode places it, times its bind pose as ImportMesh sets it: at rest this is the mesh slot.
    private static IEnumerable<(string Bone, float4x4 MeshSlot, float4x4 Skinned)> RestPoses(string path)
    {
        using var context = new AssimpContext { Scale = 1f };
        Scene scene = context.ImportFile(path, GltfEngineTests.ImporterFlags);
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        Node meshNode = Nodes(scene.RootNode).Single(node => node.MeshCount > 0);
        foreach (Assimp.Bone bone in scene.Meshes[0].Bones)
        {
            float4x4 bindPose = (float4x4)ToEngine.Invoke(null, [bone.OffsetMatrix])!;
            yield return (bone.Name, GlobalSlot(meshNode), GlobalSlot(Nodes(scene.RootNode).Single(node => node.Name == bone.Name)) * bindPose);
        }
    }

    private static float4x4 GlobalSlot(Node node) =>
        node.Parent is null ? SlotMatrix(EngineMatrix(node)) : GlobalSlot(node.Parent) * SlotMatrix(EngineMatrix(node));
}
#endif
