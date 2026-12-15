using System.Text.Json.Nodes;

namespace Resonite.Assets.Tests.Fixtures;

// A file that breaks one import rule each, with the findings the import check must report for it with vertex colours off.
public sealed record ImportCheckCase(string Name, Func<TestGltf> Build, IReadOnlyDictionary<string, int> Findings);

public static class ImportCheckFixtureCatalog
{
    // A 1x1 opaque white PNG, so a material has a real embedded image to point at.
    private static readonly byte[] WhitePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public static IReadOnlyList<ImportCheckCase> Cases { get; } =
    [
        new("clean_triangle", CleanTriangle, new Dictionary<string, int>()),
        new("negative_texcoord", NegativeTexcoord, new Dictionary<string, int> { ["negative-texcoord"] = 1 }),
        new("skin_without_inverse_bind_matrices", () => GltfFixtureCatalog.SixInfluences(withMatrices: false),
            new Dictionary<string, int> { ["skin-without-inverse-bind-matrices"] = 1, ["bone-influences-over-4"] = 1 }),
        new("influences_over_four", () => GltfFixtureCatalog.SixInfluences(withMatrices: true), new Dictionary<string, int> { ["bone-influences-over-4"] = 1 }),
        new("faint_blendshape", FaintBlendshape, new Dictionary<string, int> { ["empty-blendshape-stripped"] = 1 }),
        new("duplicate_blendshape_names", DuplicateBlendshapeNames, new Dictionary<string, int> { ["duplicate-blendshape-name"] = 1 }),
        new("morph_target_weights", MorphTargetWeights, new Dictionary<string, int> { ["morph-target-weights-ignored"] = 1 }),
        new("morph_normals_without_buffer_view", MorphNormalsWithoutBufferView, new Dictionary<string, int> { ["accessor-without-buffer-view"] = 1 }),
        new("joint_without_weights", JointWithoutWeights, new Dictionary<string, int>()),
        new("neutral_bone_vertices", NeutralBoneVertices, new Dictionary<string, int> { ["neutral-bone-vertices"] = 2 }),
        new("vertex_colours", GltfFixtureCatalog.QuadAttributes, new Dictionary<string, int>()),
    ];

    private static readonly float[] TrianglePositions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
    private static readonly float[] TriangleNormals = [0, 0, 1, 0, 0, 1, 0, 0, 1];

    private static TestGltf CleanTriangle()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int texcoord = gltf.Floats([0, 0, 1, 0, 0, 1], "VEC2");
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["TEXCOORD_0"] = texcoord },
        });
        return gltf;
    }

    // Blender writes texCoord -1 when a textured material sits on a mesh with no UV map.
    private static TestGltf NegativeTexcoord()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int image = gltf.Image(WhitePixelPng, "image/png");
        int texture = gltf.Add("textures", new JsonObject { ["source"] = image });
        int material = gltf.Add("materials", new JsonObject
        {
            ["name"] = "Textured",
            ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = texture, ["texCoord"] = -1 } },
        });
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["material"] = material,
        });
        return gltf;
    }

    private static TestGltf MorphTriangle(float[][] targetPositions, string[] names, float[]? weights = null)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        var targets = new JsonArray([.. targetPositions.Select(deltas => (JsonNode)new JsonObject { ["POSITION"] = gltf.Floats(deltas, "VEC3", withBounds: true) })]);
        int mesh = GltfFixtureCatalog.AddMesh(gltf, "Face", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["targets"] = targets,
        });
        var meshObject = (JsonObject)gltf.Array("meshes")[mesh]!;
        meshObject["extras"] = new JsonObject { ["targetNames"] = new JsonArray([.. names.Select(name => (JsonNode)name)]) };
        if (weights is not null)
            meshObject["weights"] = new JsonArray([.. weights.Select(weight => (JsonNode)weight)]);
        return gltf;
    }

    // MeshX.IsValidBlendshapeValue keeps a shape only if some delta component reaches 0.001: Faint stays under it, Edge sits on it.
    private static TestGltf FaintBlendshape() => MorphTriangle(
        [[0, 0.0009f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0.001f, 0, 0, 0, 0]],
        ["Faint", "Edge"]);

    private static TestGltf DuplicateBlendshapeNames() => MorphTriangle(
        [[0, 0.25f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0.25f, 0, 0, 0, 0, 0]],
        ["Smile", "Smile"]);

    private static TestGltf MorphTargetWeights() => MorphTriangle(
        [[0, 0.25f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0.25f, 0, 0, 0, 0, 0]],
        ["Open", "Closed"], weights: [0.5f, 0f]);

    // Blender writes the NORMAL of a shape key that leaves every normal unchanged as an accessor holding no data.
    private static TestGltf MorphNormalsWithoutBufferView()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        var target = new JsonObject { ["POSITION"] = gltf.Floats([0, 0, 0, 0, 0.25f, 0, 0, 0, 0], "VEC3", withBounds: true), ["NORMAL"] = gltf.Zeros(3, "VEC3") };
        int mesh = GltfFixtureCatalog.AddMesh(gltf, "Face", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["targets"] = new JsonArray(target),
        });
        ((JsonObject)gltf.Array("meshes")[mesh]!)["extras"] = new JsonObject { ["targetNames"] = new JsonArray("Raise") };
        return gltf;
    }

    private static TestGltf SkinnedTriangle(string[] jointNames, long[] joints, float[] weights)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int jointsAccessor = gltf.Integers(TestGltf.UnsignedByte, joints, "VEC4");
        int weightsAccessor = gltf.Floats(weights, "VEC4");
        int[] nodes = [.. jointNames.Select(name => gltf.Add("nodes", new JsonObject { ["name"] = name }))];
        int matrices = gltf.Floats([.. jointNames.SelectMany(_ => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 })], "MAT4");
        int skin = gltf.Add("skins", new JsonObject { ["joints"] = new JsonArray([.. nodes.Select(node => (JsonNode)node)]), ["inverseBindMatrices"] = matrices });
        GltfFixtureCatalog.AddMesh(gltf, "Body", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["JOINTS_0"] = jointsAccessor, ["WEIGHTS_0"] = weightsAccessor },
        }, skin, extraRoots: nodes);
        return gltf;
    }

    // Spine carries no weight on any vertex. The engine's Assimp still makes a bone for it, so nothing is reported.
    private static TestGltf JointWithoutWeights() => SkinnedTriangle(
        ["Hips", "Spine", "Head"],
        [0, 0, 0, 0, 0, 2, 0, 0, 2, 0, 0, 0],
        [1, 0, 0, 0, 0.5f, 0.5f, 0, 0, 1, 0, 0, 0]);

    // Blender's exporter skins vertices that had no usable weight to a joint it adds at the armature root.
    private static TestGltf NeutralBoneVertices() => SkinnedTriangle(
        ["Hips", "neutral_bone"],
        [0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0],
        [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]);
}
