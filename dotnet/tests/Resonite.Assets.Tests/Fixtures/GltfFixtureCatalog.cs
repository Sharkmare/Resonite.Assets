using System.Text.Json.Nodes;
using Resonite.Assets.Gltf;

namespace Resonite.Assets.Tests.Fixtures;

// `fixtures/gltf/NAME.converted.plain.meshx` is GltfToMesh's output with the listed losses allowed.
public sealed record GltfCase(string Name, Func<TestGltf> Build, string[] AllowedLosses, string? MeshName = null);

public static class GltfFixtureCatalog
{
    public static IReadOnlyList<GltfCase> Cases { get; } =
    [
        new("quad_attributes", QuadAttributes, []),
        new("normalized_texcoords", NormalizedTexcoords, [GltfToMesh.UvFlipRounding]),
        new("colours_normalized", ColoursNormalized, []),
        new("skinned", Skinned, []),
        new("six_influences", () => SixInfluences(withMatrices: true), [GltfToMesh.BoneInfluencesOver4]),
        new("skin_without_inverse_bind_matrices", () => SixInfluences(withMatrices: false), [GltfToMesh.BoneInfluencesOver4]),
        new("morph_targets", MorphTargets, []),
        new("primitives", Primitives, []),
        new("lossy", Lossy, [.. GltfToMesh.LossNames]),
        new("scene_parts", SceneParts, [], MeshName: "Second"),
    ];

    // Also written in the other two containers, each converting to the same MeshX as its `.glb`.
    public static IReadOnlyList<string> ContainerVariants { get; } = ["quad_attributes"];

    // Files every language must refuse as invalid data, each one rule broken in a valid case.
    public static IReadOnlyList<(string Name, Func<byte[]> Build)> Malformed { get; } =
    [
        ("short_normal", () => Changed(QuadAttributes(), gltf => Accessor(gltf, Attribute(gltf, "NORMAL"))["count"] = 3)),
        ("short_morph_target", () => Changed(MorphTargets(), gltf => Accessor(gltf, (int)Primitive(gltf)["targets"]![0]!["POSITION"]!)["count"] = 3)),
        ("huge_count", () => Changed(QuadAttributes(), gltf => Accessor(gltf, Attribute(gltf, "POSITION"))["count"] = 2_000_000_000)),
        ("view_past_buffer", () => Changed(QuadAttributes(), gltf => gltf.Array("bufferViews")[0]!["byteLength"] = (int)gltf.Array("bufferViews")[0]!["byteLength"]! + 4096)),
        ("missing_buffer", () => Changed(QuadAttributes(), gltf => gltf.Array("bufferViews")[0]!["buffer"] = 7)),
        ("joints_scalar", () => Changed(Skinned(), gltf => Accessor(gltf, Attribute(gltf, "JOINTS_0"))["type"] = "SCALAR")),
        ("joint_past_int_range", () => Changed(Skinned(), gltf => Attributes(gltf)["JOINTS_0"] =
            gltf.Integers(TestGltf.UnsignedInt, [0, 0, 0, 0, 4294967295, 1, 0, 0, 0, 1, 2, 0, 2, 1, 0, 0], "VEC4"))),
        ("infinite_weight", () => Changed(Skinned(), gltf => Attributes(gltf)["WEIGHTS_0"] =
            gltf.Floats([1, 0, 0, 0, float.PositiveInfinity, 0.5f, 0, 0, 0.2f, 0.3f, 0.5f, 0, 0.6f, 0.4f, 0, 0], "VEC4"))),
        ("short_inverse_bind_matrices", () => Changed(Skinned(), gltf => Accessor(gltf, (int)gltf.Array("skins")[0]!["inverseBindMatrices"]!)["count"] = 2)),
        ("sparse_past_count", () => Changed(MorphTargets(), gltf => Accessor(gltf, (int)Primitive(gltf)["targets"]![1]!["POSITION"]!)["sparse"]!["count"] = 5)),
        ("chunk_past_end", () =>
        {
            byte[] glb = QuadAttributes().Glb();
            BitConverter.TryWriteBytes(glb.AsSpan(12), 0x7FFFFF00u);
            return glb;
        }),
    ];

    // Numbers that are not plain ASCII digits below the channel count make each a custom attribute.
    public static IReadOnlyList<string> OddAttributeNames { get; } = ["TEXCOORD_+0", "TEXCOORD_\u00B2", "TEXCOORD_--1", "TEXCOORD_ 0", "TEXCOORD_01", "JOINTS_0x"];

    public static TestGltf OddAttributes()
    {
        TestGltf gltf = QuadAttributes();
        int texcoord = Attribute(gltf, "TEXCOORD_0");
        foreach (string name in OddAttributeNames)
            Attributes(gltf)[name] = texcoord;
        return gltf;
    }

    private static byte[] Changed(TestGltf gltf, Action<TestGltf> change)
    {
        change(gltf);
        return gltf.Glb();
    }

    private static JsonObject Primitive(TestGltf gltf) => (JsonObject)gltf.Array("meshes")[0]!["primitives"]![0]!;

    private static JsonObject Attributes(TestGltf gltf) => (JsonObject)Primitive(gltf)["attributes"]!;

    private static int Attribute(TestGltf gltf, string name) => (int)Attributes(gltf)[name]!;

    private static JsonObject Accessor(TestGltf gltf, int index) => (JsonObject)gltf.Array("accessors")[index]!;

    internal static TestGltf QuadAttributes()
    {
        var gltf = new TestGltf();
        int[] positionAndNormal = gltf.Interleaved(4,
            ([0, 0, 0, 1, 0, 0, 1, 1, 0.25f, 0, 1, -0.5f], "VEC3"),
            ([0, 0, 1, 0, 0.6f, 0.8f, 0, 0, 1, 0.28f, 0, 0.96f], "VEC3"));
        int tangent = gltf.Floats([1, 0, 0, 1, 0, 0.8f, -0.6f, -1, 1, 0, 0, 1, 0.96f, 0, -0.28f, -1], "VEC4");
        int texcoord0 = gltf.Floats([0, 0, 1, 0, 1, 1, 1e-7f, 0.3f], "VEC2");
        int color = gltf.Floats([0.2f, 0.5f, 0.8f, 1, 1, 0, 0, 0.5f, 0, 0.04f, 0.0031f, 0.25f, 1, 1, 1, 0], "VEC4");
        int indices = gltf.Integers(TestGltf.UnsignedByte, [0, 1, 2, 0, 2, 3], "SCALAR");
        AddMesh(gltf, "Quad", new JsonObject
        {
            ["attributes"] = new JsonObject
            {
                ["POSITION"] = positionAndNormal[0],
                ["NORMAL"] = positionAndNormal[1],
                ["TANGENT"] = tangent,
                ["TEXCOORD_0"] = texcoord0,
                ["COLOR_0"] = color,
            },
            ["indices"] = indices,
        });
        return gltf;
    }

    private static TestGltf NormalizedTexcoords()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0], "VEC3", withBounds: true);
        int texcoord0 = gltf.Integers(TestGltf.UnsignedShort, [0, 65535, 32768, 0, 65535, 65535, 1, 2], "VEC2", normalized: true);
        int texcoord1 = gltf.Integers(TestGltf.UnsignedByte, [0, 255, 128, 0, 255, 255, 1, 2], "VEC2", normalized: true);
        int indices = gltf.Integers(TestGltf.UnsignedByte, [0, 1, 2, 0, 2, 3], "SCALAR");
        AddMesh(gltf, "Quantized", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["TEXCOORD_0"] = texcoord0, ["TEXCOORD_1"] = texcoord1 },
            ["indices"] = indices,
        });
        return gltf;
    }

    private static TestGltf ColoursNormalized()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", withBounds: true);
        int color = gltf.Integers(TestGltf.UnsignedByte, [255, 0, 0, 0, 128, 0, 10, 20, 255], "VEC3", normalized: true);
        AddMesh(gltf, "Triangle", new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = position, ["COLOR_0"] = color } });
        return gltf;
    }

    internal static TestGltf Skinned()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 0, 1, 0, 0.5f, 1.5f, 0.25f, 0, 2, 0], "VEC3", withBounds: true);
        int normal = gltf.Floats([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1], "VEC3");
        int joints = gltf.Integers(TestGltf.UnsignedByte, [0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 2, 0, 2, 1, 0, 0], "VEC4");
        int weights = gltf.Floats([1, 0, 0, 0, 0.5f, 0.5f, 0, 0, 0.2f, 0.3f, 0.5f, 0, 0.6f, 0.4f, 0, 0], "VEC4");
        int indices = gltf.Integers(TestGltf.UnsignedShort, [0, 1, 2, 1, 3, 2], "SCALAR");
        int inverseBindMatrices = gltf.Floats(
        [
            .. Translation(0, 0, 0),
            .. Translation(0, -1, 0),
            .. RotationYThenTranslation(ThirtyDegreesCosine, ThirtyDegreesSine, -0.25f, -1.5f, 0.5f),
        ], "MAT4");
        int hips = gltf.Add("nodes", new JsonObject { ["name"] = "Hips", ["children"] = new JsonArray(1) });
        gltf.Add("nodes", new JsonObject { ["name"] = "Spine", ["translation"] = new JsonArray(0, 1, 0), ["children"] = new JsonArray(2) });
        gltf.Add("nodes", new JsonObject { ["translation"] = new JsonArray(0.25f, 0.5f, -0.5f) });
        int skin = gltf.Add("skins", new JsonObject { ["joints"] = new JsonArray(0, 1, 2), ["inverseBindMatrices"] = inverseBindMatrices, ["skeleton"] = hips });
        AddMesh(gltf, "Body", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["JOINTS_0"] = joints, ["WEIGHTS_0"] = weights },
            ["indices"] = indices,
        }, skin, extraRoots: [hips]);
        return gltf;
    }

    internal static TestGltf SixInfluences(bool withMatrices)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", withBounds: true);
        int joints0 = gltf.Integers(TestGltf.UnsignedShort, [5, 1, 2, 3, 0, 1, 2, 3, 4, 6, 0, 0], "VEC4");
        int weights0 = gltf.Floats([0.05f, 0.25f, 0.2f, 0.1f, 0.25f, 0.25f, 0.25f, 0.25f, 0.7f, 0.3f, 0, 0], "VEC4");
        int joints1 = gltf.Integers(TestGltf.UnsignedShort, [4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], "VEC4");
        int weights1 = gltf.Floats([0.1f, 0.3f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], "VEC4");
        int[] jointNodes = [.. Enumerable.Range(0, 7).Select(joint => gltf.Add("nodes", new JsonObject { ["name"] = $"Joint {joint}" }))];
        var skinObject = new JsonObject { ["joints"] = new JsonArray([.. jointNodes.Select(node => (JsonNode)node)]) };
        // glTF makes inverseBindMatrices optional, but the Assimp build Resonite ships crashes without them.
        if (withMatrices)
            skinObject["inverseBindMatrices"] = gltf.Floats([.. Enumerable.Range(0, 7).SelectMany(joint => Translation(0, -0.5f * joint, 0.125f * joint))], "MAT4");
        int skin = gltf.Add("skins", skinObject);
        AddMesh(gltf, "Many Influences", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["JOINTS_0"] = joints0, ["WEIGHTS_0"] = weights0, ["JOINTS_1"] = joints1, ["WEIGHTS_1"] = weights1 },
        }, skin, extraRoots: jointNodes);
        return gltf;
    }

    internal static TestGltf MorphTargets()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0], "VEC3", withBounds: true);
        int normal = gltf.Floats([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1], "VEC3");
        int tangent = gltf.Floats([1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, -1, 1, 0, 0, 1], "VEC4");
        int indices = gltf.Integers(TestGltf.UnsignedShort, [0, 1, 2, 0, 2, 3], "SCALAR");
        int smilePosition = gltf.Floats([0, 0.1f, 0, 0.2f, 0, 0.05f, -0.3f, 0.125f, 0, 0, 0, 0], "VEC3", withBounds: true);
        int smileNormal = gltf.Floats([0, 0.6f, -0.2f, 0, 0, 0, 0.1f, 0, -0.005f, 0, 0, 0], "VEC3");
        int blinkPosition = gltf.Sparse(4, "VEC3", [1, 3], [0, -0.25f, 0, 0.5f, 0, -0.75f]);
        int blinkTangent = gltf.Floats([0, 0.1f, 0, 0, 0, 0, 0, 0, 0.2f, -0.1f, 0, 0], "VEC3");
        int mesh = AddMesh(gltf, "Face", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["TANGENT"] = tangent },
            ["indices"] = indices,
            ["targets"] = new JsonArray(
                new JsonObject { ["POSITION"] = smilePosition, ["NORMAL"] = smileNormal },
                new JsonObject { ["POSITION"] = blinkPosition, ["TANGENT"] = blinkTangent }),
        });
        ((JsonObject)gltf.Array("meshes")[mesh]!)["extras"] = new JsonObject { ["targetNames"] = new JsonArray("Smile", "Blink") };
        return gltf;
    }

    private static TestGltf Primitives()
    {
        var gltf = new TestGltf();
        int shared = gltf.Floats([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0], "VEC3", withBounds: true);
        int sharedFirst = gltf.Integers(TestGltf.UnsignedInt, [0, 1, 2], "SCALAR");
        int sharedSecond = gltf.Integers(TestGltf.UnsignedInt, [0, 2, 3], "SCALAR");
        int strip = gltf.Floats([0, 0, 1, 1, 0, 1, 0, 1, 1, 1, 1, 1, 0, 2, 1], "VEC3", withBounds: true);
        int fan = gltf.Floats([0, 0, 2, 1, 0, 2, 1, 1, 2, 0, 1, 2, -1, 0.5f, 2], "VEC3", withBounds: true);
        int points = gltf.Floats([5, 5, 5, 6, 5, 5, 7, 5, 5], "VEC3", withBounds: true);
        int pointIndices = gltf.Integers(TestGltf.UnsignedByte, [2, 0, 1, 0], "SCALAR");
        int unindexed = gltf.Floats([0, 0, 3, 1, 0, 3, 0, 1, 3], "VEC3", withBounds: true);
        AddMesh(gltf, "Parts",
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = shared }, ["indices"] = sharedFirst },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = strip }, ["mode"] = 5 },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = shared }, ["indices"] = sharedSecond },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = fan }, ["mode"] = 6 },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = points }, ["indices"] = pointIndices, ["mode"] = 0 },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = unindexed } });
        return gltf;
    }

    internal static TestGltf Lossy()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", withBounds: true);
        int color0 = gltf.Floats([1, 0, 0, 0, 1, 0, 0, 0, 1], "VEC3");
        int color1 = gltf.Floats([0, 0, 0, 1, 1, 1, 0.5f, 0.5f, 0.5f], "VEC3");
        int temperature = gltf.Floats([20, 21, 22], "SCALAR");
        int joints = gltf.Integers(TestGltf.UnsignedByte, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], "VEC4");
        int weights = gltf.Floats([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], "VEC4");
        int targetPosition = gltf.Floats([0, 0, 0.5f, 0, 0, 0, 0, 0, 0], "VEC3", withBounds: true);
        int targetTexcoord = gltf.Floats([0.1f, 0, 0, 0, 0, 0], "VEC2");
        int line = gltf.Floats([0, 0, 0, 1, 1, 1], "VEC3", withBounds: true);
        int lineTarget = gltf.Floats([0, 0, 0.25f, 0, 0, 0], "VEC3", withBounds: true);
        AddMesh(gltf, "Lossy",
            new JsonObject
            {
                ["attributes"] = new JsonObject { ["POSITION"] = position, ["COLOR_0"] = color0, ["COLOR_1"] = color1, ["_TEMPERATURE"] = temperature, ["JOINTS_0"] = joints, ["WEIGHTS_0"] = weights },
                ["targets"] = new JsonArray(new JsonObject { ["POSITION"] = targetPosition, ["TEXCOORD_0"] = targetTexcoord }),
            },
            new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = line }, ["mode"] = 1, ["targets"] = new JsonArray(new JsonObject { ["POSITION"] = lineTarget }) });
        return gltf;
    }

    private static TestGltf SceneParts()
    {
        var gltf = new TestGltf();
        int first = gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", withBounds: true);
        int second = gltf.Floats([0, 0, 0, 0, 0, 1, 0, 1, 0, 2, 2, 2], "VEC3", withBounds: true);
        int secondIndices = gltf.Integers(TestGltf.UnsignedShort, [0, 1, 2, 0, 3, 1], "SCALAR");
        gltf.Add("materials", new JsonObject { ["name"] = "Red", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = new JsonArray(1, 0, 0, 1) } });
        gltf.Add("materials", new JsonObject { ["name"] = "Blue", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = new JsonArray(0, 0, 1, 1) } });
        gltf.Add("cameras", new JsonObject { ["type"] = "perspective", ["perspective"] = new JsonObject { ["yfov"] = 1, ["znear"] = 0.1 } });
        int firstMesh = gltf.Add("meshes", new JsonObject { ["name"] = "First", ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = first }, ["material"] = 0 }) });
        int secondMesh = gltf.Add("meshes", new JsonObject
        {
            ["name"] = "Second",
            ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = second }, ["indices"] = secondIndices, ["material"] = 1 }),
        });
        int child = gltf.Add("nodes", new JsonObject { ["name"] = "Second Holder", ["mesh"] = secondMesh, ["translation"] = new JsonArray(0, 3, 0) });
        int parent = gltf.Add("nodes", new JsonObject { ["name"] = "Root", ["mesh"] = firstMesh, ["children"] = new JsonArray(child) });
        int camera = gltf.Add("nodes", new JsonObject { ["name"] = "Camera", ["camera"] = 0 });
        gltf.Root["scene"] = 0;
        gltf.Root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(parent, camera) });
        return gltf;
    }

    internal static int AddMesh(TestGltf gltf, string name, params JsonObject[] primitives) => AddMesh(gltf, name, primitives, skin: null, extraRoots: []);

    internal static int AddMesh(TestGltf gltf, string name, JsonObject primitive, int skin, int[] extraRoots) => AddMesh(gltf, name, [primitive], skin, extraRoots);

    internal static int AddMesh(TestGltf gltf, string name, JsonObject[] primitives, int? skin, int[] extraRoots)
    {
        int mesh = gltf.Add("meshes", new JsonObject { ["name"] = name, ["primitives"] = new JsonArray([.. primitives]) });
        var node = new JsonObject { ["name"] = name, ["mesh"] = mesh };
        if (skin is int skinIndex)
            node["skin"] = skinIndex;
        int nodeIndex = gltf.Add("nodes", node);
        gltf.Root["scene"] = 0;
        gltf.Root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray([.. extraRoots.Append(nodeIndex).Select(root => (JsonNode)root)]) });
        return mesh;
    }

    private static float[] Translation(float x, float y, float z) => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1];

    // Written out, since MathF.Cos and MathF.Sin can differ in the last bit between platforms.
    private const float ThirtyDegreesCosine = 0.8660254f;
    private const float ThirtyDegreesSine = 0.5f;

    // Column-major: the rotation about Y applied first, then the translation.
    private static float[] RotationYThenTranslation(float cosine, float sine, float x, float y, float z)
    {
        return [cosine, 0, -sine, 0, 0, 1, 0, 0, sine, 0, cosine, 0, x, y, z, 1];
    }
}
