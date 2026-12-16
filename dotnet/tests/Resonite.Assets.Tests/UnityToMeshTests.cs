using System.Text.Json.Nodes;
using Resonite.Assets.Meshes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Unity;

namespace Resonite.Assets.Tests;

/// <summary>The Unity-made meshes converted to the library Mesh and held to hand-worked outlines.</summary>
public class UnityToMeshTests
{
    private const double Tolerance = 1e-6;

    private static JsonNode Manifest() => JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf("unity/cases.json")))!;

    public static TheoryData<int> Conversions() => [.. Enumerable.Range(0, Manifest()["mesh_conversions"]!.AsArray().Count)];

    public static TheoryData<int> Refusals() => [.. Enumerable.Range(0, Manifest()["mesh_conversion_refusals"]!.AsArray().Count)];

    public static TheoryData<int> BonePathCases() => [.. Enumerable.Range(0, Manifest()["bone_path_cases"]!.AsArray().Count)];

    private static UnityMeshOptions OptionsOf(JsonNode options) => new()
    {
        BoneNames = options["bone_names"]?.AsArray().Select(name => name!.GetValue<string>()).ToArray(),
        VertexColourProfile = options["vertex_colour_profile"]?.GetValue<string>() == "sRGB" ? ColorProfile.sRGB : ColorProfile.Linear,
    };

    private static Mesh Convert(JsonNode entry) =>
        UnityToMesh.Convert(UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + entry["file"]!.GetValue<string>())), OptionsOf(entry["options"]!));

    private static JsonArray Floats(params float[] values) => [.. values.Select(value => (JsonNode)JsonValue.Create(value))];

    private static JsonArray? Rows<T>(T[]? rows, Func<T, float[]> parts) => rows is null ? null : [.. rows.Select(row => (JsonNode)Floats(parts(row)))];

    private static JsonObject Summary(Mesh mesh) => new()
    {
        ["positions"] = Rows(mesh.Positions, p => [p.X, p.Y, p.Z]),
        ["normals"] = Rows(mesh.Normals, p => [p.X, p.Y, p.Z]),
        ["tangents"] = Rows(mesh.Tangents, p => [p.X, p.Y, p.Z, p.W]),
        ["colors"] = Rows(mesh.Colors, c => [c.R, c.G, c.B, c.A]),
        ["color_profile"] = mesh.ColorProfile.ToString(),
        ["uv_channels"] = new JsonArray([.. mesh.UvChannels.Select(channel => (JsonNode)new JsonObject { ["dimension"] = channel.Dimension, ["values"] = Floats(channel.Values) })]),
        ["bone_bindings"] = mesh.BoneBindings is null ? null : new JsonArray([.. mesh.BoneBindings.Select(binding => (JsonNode)new JsonObject
        {
            ["bone_indices"] = new JsonArray(binding.BoneIndex0, binding.BoneIndex1, binding.BoneIndex2, binding.BoneIndex3),
            ["weights"] = Floats(binding.Weight0, binding.Weight1, binding.Weight2, binding.Weight3),
        })]),
        ["submeshes"] = new JsonArray([.. mesh.Submeshes.Select(submesh => (JsonNode)new JsonObject { ["topology"] = submesh!.Topology.ToString(), ["indices"] = new JsonArray([.. submesh.Indices.Select(index => (JsonNode)index)]) })]),
        ["bones"] = new JsonArray([.. mesh.Bones.Select(bone => (JsonNode)new JsonObject
        {
            ["name"] = bone.Name,
            ["bind_pose"] = Floats(bone.BindPose.M00, bone.BindPose.M01, bone.BindPose.M02, bone.BindPose.M03, bone.BindPose.M10, bone.BindPose.M11, bone.BindPose.M12, bone.BindPose.M13,
                bone.BindPose.M20, bone.BindPose.M21, bone.BindPose.M22, bone.BindPose.M23, bone.BindPose.M30, bone.BindPose.M31, bone.BindPose.M32, bone.BindPose.M33),
        })]),
        ["blend_shapes"] = new JsonArray([.. mesh.BlendShapes.Select(shape => (JsonNode)new JsonObject
        {
            ["name"] = shape.Name, ["storage"] = shape.Storage.ToString(), ["has_normals"] = shape.HasNormals, ["has_tangents"] = shape.HasTangents,
            ["frames"] = new JsonArray([.. shape.Frames.Select(frame => (JsonNode)new JsonObject
            {
                ["weight"] = frame.Weight,
                ["ranges"] = new JsonArray([.. frame.Ranges!.Select(range => (JsonNode)new JsonArray(range.DataIndex, range.StartVertex, range.Length))]),
                ["position_deltas"] = Rows(frame.PositionDeltas, p => [p.X, p.Y, p.Z]),
            })]),
        })]),
    };

    private static double Number(JsonNode node) => double.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static void AssertClose(JsonNode? actual, JsonNode? expected, string where)
    {
        switch (expected)
        {
            case null:
                Assert.Null(actual);
                break;
            case JsonObject wanted:
                Assert.Equal(wanted.Select(pair => pair.Key).Order(), ((JsonObject)actual!).Select(pair => pair.Key).Order());
                foreach (var pair in wanted)
                    AssertClose(actual![pair.Key], pair.Value, $"{where}.{pair.Key}");
                break;
            case JsonArray wantedItems:
                var items = Assert.IsType<JsonArray>(actual);
                Assert.True(items.Count == wantedItems.Count, $"{where}: {items.Count} entries, expected {wantedItems.Count}");
                for (int at = 0; at < wantedItems.Count; at++)
                    AssertClose(items[at], wantedItems[at], $"{where}[{at}]");
                break;
            default:
                if (expected.GetValueKind() is System.Text.Json.JsonValueKind.Number)
                    Assert.True(Math.Abs(Number(actual!) - Number(expected)) <= Tolerance, $"{where}: {actual}, expected {expected}");
                else
                    Assert.True(expected.ToJsonString() == actual!.ToJsonString(), $"{where}: {actual}, expected {expected}");
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Conversions))]
    public void A_unity_mesh_converts_to_the_library_mesh_worked_out_by_hand(int position)
    {
        JsonNode entry = Manifest()["mesh_conversions"]![position]!;
        AssertClose(Summary(Convert(entry)), entry["mesh"], entry["file"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(Conversions))]
    public void A_converted_mesh_survives_a_meshx_round_trip(int position)
    {
        Mesh mesh = Convert(Manifest()["mesh_conversions"]![position]!);
        using var stream = new MemoryStream();
        MeshXFormat.Write(stream, mesh);
        stream.Position = 0;
        AssertClose(Summary(MeshXFormat.Read(stream)), Summary(mesh), "round trip");
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void A_unity_mesh_the_library_cannot_hold_is_refused_by_name(int position)
    {
        JsonNode entry = Manifest()["mesh_conversion_refusals"]![position]!;
        var refused = Assert.Throws<InvalidDataException>(() => Convert(entry));
        Assert.Contains(entry["message"]!.GetValue<string>(), refused.Message);
    }

    [Fact]
    public void A_path_hashes_to_the_number_unity_wrote()
    {
        foreach (var pair in Manifest()["unity_written_path_hashes"]!.AsObject())
            Assert.Equal(pair.Value!.GetValue<uint>(), UnityBonePaths.HashPath(pair.Key));
    }

    [Theory]
    [MemberData(nameof(BonePathCases))]
    public void Bone_names_come_from_the_candidate_paths_that_hash_to_the_stored_hashes(int position)
    {
        JsonNode entry = Manifest()["bone_path_cases"]![position]!;
        UnityMesh mesh = UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + entry["file"]!.GetValue<string>()));
        string[] candidates = [.. entry["candidates"]!.AsArray().Select(path => path!.GetValue<string>())];
        if (entry["paths"] is JsonArray paths)
            Assert.Equal(paths.Select(path => path?.GetValue<string>()), UnityBonePaths.Resolve(mesh, candidates));
        if (entry["refusal"] is JsonNode refusal)
            Assert.Contains(refusal.GetValue<string>(), Assert.Throws<InvalidDataException>(() => UnityBonePaths.BoneNames(mesh, candidates)).Message);
        else
            Assert.Equal(entry["names"]!.AsArray().Select(name => name!.GetValue<string>()), UnityBonePaths.BoneNames(mesh, candidates));
    }

    [Fact]
    public void A_skeleton_gives_its_paths_from_every_ancestor_down()
    {
        var description = UnityHumanDescription.ReadFile(FixtureFiles.PathOf("unity/legacy/Human.fbx.meta"));
        Assert.Equal(["Character", "Character/Hips", "Hips"], UnityBonePaths.SkeletonPaths(description).Order());
    }

    [Fact]
    public void A_scene_gives_the_paths_of_its_objects_from_every_ancestor_down()
    {
        JsonNode scene = Manifest()["scenes"]!.AsArray().Single(entry => entry!["asset"]!.GetValue<string>().EndsWith("Main.unity"))!;
        UnityProject project = UnityProject.FromPackages(UnityPackage.Read(FixtureFiles.PathOf("unity/" + scene["package"]!.GetValue<string>()), UnityPackageAssetBytes.TextSerialized));
        UnitySceneGraph graph = UnitySceneGraph.ResolvePath(project, scene["asset"]!.GetValue<string>());
        string[] whole = [.. scene["objects"]!.AsArray().Select(outline => outline!["path"]!.GetValue<string>()), .. scene["attached_to_models"]!.AsArray().Select(attached => attached!["path"]!.GetValue<string>())];
        string[] expected = [.. whole.SelectMany(path => UnityBonePaths.SuffixPaths(path.Split('/'))).Order()];
        Assert.Equal(expected, UnityBonePaths.ScenePaths(graph).Order());
    }
}
