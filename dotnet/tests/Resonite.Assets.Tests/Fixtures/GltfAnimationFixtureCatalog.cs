using System.Text.Json.Nodes;
using Resonite.Assets.Gltf;

namespace Resonite.Assets.Tests.Fixtures;

// Each case's `animation_NAME.converted.plain.animx` is the output with its listed losses allowed.
public sealed record GltfAnimationCase(string Name, Func<TestGltf> Build, string[] AllowedLosses, bool SubdivideLinearRotations = false);

// Numbers are exact in float32 and cubic steps are 3, so every expected key is worked by hand.
public static class GltfAnimationFixtureCatalog
{
    public static IReadOnlyList<GltfAnimationCase> Cases { get; } =
    [
        new("transforms_linear", TransformsLinear, []),
        new("step_and_cubic", StepAndCubic, []),
        new("morph_weights", MorphWeights, []),
        new("lossy", Lossy, [.. GltfToAnimation.LossNames]),
        // The lossy file with its linear rotation kept as motion: every language writes the same slerp keys.
        new("lossy_subdivided", Lossy, [GltfToAnimation.AnimationPointerChannels, GltfToAnimation.ChannelsWithoutNode], SubdivideLinearRotations: true),
        new("rotation_subdivided", UnevenTurns, [], SubdivideLinearRotations: true),
    ];

    private static JsonObject Channel(int sampler, int? node, string path) =>
        new() { ["sampler"] = sampler, ["target"] = node is int index ? new JsonObject { ["node"] = index, ["path"] = path } : new JsonObject { ["path"] = path } };

    private static JsonObject Sampler(int input, int output, string? interpolation) =>
        interpolation is null ? new JsonObject { ["input"] = input, ["output"] = output } : new JsonObject { ["input"] = input, ["output"] = output, ["interpolation"] = interpolation };

    private static void AddAnimation(TestGltf gltf, string name, JsonArray channels, JsonArray samplers) =>
        gltf.Add("animations", new JsonObject { ["name"] = name, ["channels"] = channels, ["samplers"] = samplers });

    // Every node is a scene root, so the file is one the engine's importer takes.
    private static TestGltf WithScene(TestGltf gltf)
    {
        gltf.Root["scene"] = 0;
        gltf.Root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray([.. Enumerable.Range(0, gltf.Array("nodes").Count).Select(index => (JsonNode)index)]) });
        return gltf;
    }

    private static JsonObject Node(string? name) => name is null ? new JsonObject() : new JsonObject { ["name"] = name };

    internal static TestGltf TransformsLinear()
    {
        var gltf = new TestGltf();
        gltf.Add("nodes", new JsonObject { ["name"] = "Arm", ["translation"] = new JsonArray(0, 0, 0) });
        gltf.Add("nodes", Node(null));
        int times = gltf.Floats([0, 0.5f, 1], "SCALAR", withBounds: true);
        int translation = gltf.Floats([1, 2, 3, 2, 4, 6, 3, 0, -3], "VEC3");
        int scale = gltf.Floats([1, 1, 1, 2, 2, 2, 1, 1, 1], "VEC3");
        int stepTimes = gltf.Floats([0, 2], "SCALAR", withBounds: true);
        int turn = gltf.Floats([0, 0, 0, 1, 1, 0, 0, 0], "VEC4");
        AddAnimation(gltf, "Wave",
            new JsonArray(Channel(0, 0, "translation"), Channel(1, 0, "scale"), Channel(2, 1, "rotation")),
            new JsonArray(Sampler(times, translation, null), Sampler(times, scale, "LINEAR"), Sampler(stepTimes, turn, "STEP")));
        return WithScene(gltf);
    }

    internal static TestGltf StepAndCubic()
    {
        var gltf = new TestGltf();
        gltf.Add("nodes", Node("Spline"));
        gltf.Add("nodes", Node("Stepper"));
        int splineTimes = gltf.Floats([0, 3, 6], "SCALAR", withBounds: true);
        // Each key is in-tangent, value, out-tangent: the first in and the last out are not used.
        int spline = gltf.Floats([
            9, 9, 9, 0, 0, 0, 1, 2, 3,
            2, 2, 2, 3, 6, 9, 0, 0, -3,
            1, 0, 0, 6, 0, 0, 9, 9, 9], "VEC3");
        int turnTimes = gltf.Floats([0, 3], "SCALAR", withBounds: true);
        int turn = gltf.Floats([
            0, 0, 0, 0, 0, 0, 0, 1, 3, 0, 0, 0,
            0, 3, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0], "VEC4");
        int stepTimes = gltf.Floats([0, 1, 2], "SCALAR", withBounds: true);
        int steps = gltf.Floats([0, 0, 0, 1, 0, 0, 1, 1, 0], "VEC3");
        AddAnimation(gltf, "Curves",
            new JsonArray(Channel(0, 0, "translation"), Channel(1, 0, "rotation"), Channel(2, 1, "translation")),
            new JsonArray(Sampler(splineTimes, spline, "CUBICSPLINE"), Sampler(turnTimes, turn, "CUBICSPLINE"), Sampler(stepTimes, steps, "STEP")));
        return WithScene(gltf);
    }

    internal static TestGltf MorphWeights()
    {
        var gltf = new TestGltf();
        int positions = gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3", withBounds: true);
        int smile = gltf.Floats([0, 0, 0.5f, 0, 0, 0.5f, 0, 0, 0.5f], "VEC3");
        int blink = gltf.Floats([0, 0.25f, 0, 0, 0.25f, 0, 0, 0.25f, 0], "VEC3");
        gltf.Add("meshes", new JsonObject
        {
            ["name"] = "Head",
            ["primitives"] = new JsonArray(new JsonObject
            {
                ["attributes"] = new JsonObject { ["POSITION"] = positions },
                ["targets"] = new JsonArray(new JsonObject { ["POSITION"] = smile }, new JsonObject { ["POSITION"] = blink }),
            }),
            ["extras"] = new JsonObject { ["targetNames"] = new JsonArray("Smile", "Blink") },
        });
        gltf.Add("nodes", new JsonObject { ["name"] = "Face", ["mesh"] = 0 });
        gltf.Add("nodes", new JsonObject { ["name"] = "Face Cubic", ["mesh"] = 0 });
        int times = gltf.Floats([0, 2], "SCALAR", withBounds: true);
        int weights = gltf.Floats([0, 1, 1, 0.5f], "SCALAR");
        int cubicTimes = gltf.Floats([0, 3], "SCALAR", withBounds: true);
        // Per key the in-tangents of every target, then the values, then the out-tangents.
        int cubic = gltf.Floats([
            9, 9, 0, 0, 3, 6,
            3, 0, 1, 0.5f, 9, 9], "SCALAR");
        AddAnimation(gltf, "Expression",
            new JsonArray(Channel(0, 0, "weights"), Channel(1, 1, "weights")),
            new JsonArray(Sampler(times, weights, null), Sampler(cubicTimes, cubic, "CUBICSPLINE")));
        return WithScene(gltf);
    }

    internal static TestGltf Lossy()
    {
        var gltf = new TestGltf();
        gltf.Add("nodes", Node("Dial"));
        int times = gltf.Floats([0, 1, 2], "SCALAR", withBounds: true);
        // The second key is the first turned 60 degrees, the third is the second with every sign flipped.
        int turns = gltf.Floats([0, 0, 0, 1, 0.5f, 0.5f, 0.5f, 0.5f, -0.5f, -0.5f, -0.5f, -0.5f], "VEC4");
        int moves = gltf.Floats([0, 0, 0, 1, 1, 1, 2, 2, 2], "VEC3");
        AddAnimation(gltf, "Turn",
            new JsonArray(Channel(0, 0, "rotation"), Channel(1, null, "translation"), Channel(1, 0, "pointer")),
            new JsonArray(Sampler(times, turns, null), Sampler(times, moves, null)));
        return WithScene(gltf);
    }

    // Key times float32 cannot hold exactly and two turns of different size.
    internal static TestGltf UnevenTurns()
    {
        var gltf = new TestGltf();
        gltf.Add("nodes", Node("Dial"));
        int times = gltf.Floats([0.1f, 0.7f, 2.3f], "SCALAR", withBounds: true);
        int turns = gltf.Floats([0, 0, 0, 1, 0, 0.6f, 0, 0.8f, 0.8f, 0, 0, 0.6f], "VEC4");
        AddAnimation(gltf, "Uneven", new JsonArray(Channel(0, 0, "rotation")), new JsonArray(Sampler(times, turns, null)));
        return WithScene(gltf);
    }
}
