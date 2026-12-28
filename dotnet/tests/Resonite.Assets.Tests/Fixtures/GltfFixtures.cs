using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Tests.Fixtures;

public static class GltfFixtures
{
    public const string ManifestName = "cases.json";
    public const string FloatTextName = "float_text.json";
    private const int RandomFloatSamples = 4000;
    private const uint SampleSeed = 0x9E3779B9;

    // The text every language must write these floats as in glb JSON, from `float.ToString("R")`.
    private static string FloatText()
    {
        var samples = new List<float> { 0f, -0f, float.Epsilon, -float.Epsilon, float.MaxValue, float.MinValue, 1.17549435e-38f, 16777216f, 123456789f };
        for (int exponent = -45; exponent <= 38; exponent++)
        {
            float power = float.Parse($"1e{exponent}", CultureInfo.InvariantCulture);
            samples.AddRange([power, MathF.BitDecrement(power), MathF.BitIncrement(power), -power]);
        }
        uint state = SampleSeed;
        while (samples.Count < RandomFloatSamples)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            float value = BitConverter.UInt32BitsToSingle(state);
            if (float.IsFinite(value))
                samples.Add(value);
        }
        var entries = samples.Select(value => new JsonArray($"{BitConverter.SingleToUInt32Bits(value):X8}", value.ToString("R", CultureInfo.InvariantCulture)));
        return new JsonArray([.. entries]).ToJsonString();
    }

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach (GltfCase gltfCase in GltfFixtureCatalog.Cases)
        {
            byte[] glb = gltfCase.Build().Glb();
            GltfMeshConversion conversion = Convert(glb, gltfCase);
            yield return ($"{gltfCase.Name}.glb", glb);
            yield return ($"{gltfCase.Name}.converted.plain.meshx", MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
            yield return ($"{gltfCase.Name}.written.glb", MeshToGltf.Convert(conversion.Mesh, new MeshGltfOptions { AllowedLosses = MeshToGltf.LossNames }).Glb);
            cases.Add(new JsonObject
            {
                ["input"] = $"{gltfCase.Name}.glb",
                ["output"] = $"{gltfCase.Name}.converted.plain.meshx",
                ["mesh"] = gltfCase.MeshName,
                ["allow"] = new JsonArray([.. gltfCase.AllowedLosses.Select(name => (JsonNode)name)]),
                ["losses"] = new JsonObject(conversion.Losses.Select(loss => KeyValuePair.Create(loss.Name, (JsonNode?)loss.Count))),
                ["warnings"] = conversion.Warnings.Count,
            });
        }

        var unused = new JsonArray();
        foreach (UnusedVertexCase unusedCase in GltfFixtureCatalog.UnusedVertices)
        {
            byte[] glb = unusedCase.Build().Glb();
            GltfMeshConversion conversion = GltfToMesh.Convert(GltfFile.Read(new MemoryStream(glb), baseDirectory: null),
                new GltfMeshOptions { AllowedLosses = unusedCase.AllowedLosses, LeaveOutUnusedVertices = true });
            yield return ($"{unusedCase.Name}.glb", glb);
            yield return ($"{unusedCase.Name}.unused.plain.meshx", MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
            unused.Add(new JsonObject
            {
                ["input"] = $"{unusedCase.Name}.glb",
                ["output"] = $"{unusedCase.Name}.unused.plain.meshx",
                ["allow"] = new JsonArray([.. unusedCase.AllowedLosses.Select(name => (JsonNode)name)]),
                ["losses"] = new JsonObject(conversion.Losses.Select(loss => KeyValuePair.Create(loss.Name, (JsonNode?)loss.Count))),
                ["warnings"] = conversion.Warnings.Count,
                ["left_out"] = conversion.UnusedVerticesLeftOut,
            });
        }

        var containers = new JsonArray();
        foreach (string name in GltfFixtureCatalog.ContainerVariants)
        {
            TestGltf gltf = GltfFixtureCatalog.Cases.Single(gltfCase => gltfCase.Name == name).Build();
            (byte[] json, byte[] binary) = gltf.Separate($"{name}.bin");
            yield return ($"{name}.gltf", json);
            yield return ($"{name}.bin", binary);
            yield return ($"{name}.embedded.gltf", gltf.Embedded());
            containers.Add(new JsonObject { ["input"] = $"{name}.gltf", ["same_as"] = $"{name}.glb" });
            containers.Add(new JsonObject { ["input"] = $"{name}.embedded.gltf", ["same_as"] = $"{name}.glb" });
        }

        var malformed = new JsonArray();
        foreach ((string name, Func<byte[]> build) in GltfFixtureCatalog.Malformed)
        {
            yield return ($"malformed/{name}.glb", build());
            malformed.Add(new JsonObject { ["input"] = $"malformed/{name}.glb", ["error"] = "invalid_data" });
        }

        byte[] odd = GltfFixtureCatalog.OddAttributes().Glb();
        yield return ("odd/attribute_names.glb", odd);
        GltfMeshConversion oddConversion = GltfToMesh.Convert(GltfFile.Read(new MemoryStream(odd), baseDirectory: null),
            new GltfMeshOptions { AllowedLosses = [GltfToMesh.CustomAttributes] });
        var named = new JsonArray(new JsonObject
        {
            ["input"] = "odd/attribute_names.glb",
            ["allow"] = new JsonArray(GltfToMesh.CustomAttributes),
            ["losses"] = new JsonObject(oddConversion.Losses.Select(loss => KeyValuePair.Create(loss.Name, (JsonNode?)loss.Count))),
        });

        var animations = new JsonArray();
        foreach (GltfAnimationCase animationCase in GltfAnimationFixtureCatalog.Cases)
        {
            byte[] glb = animationCase.Build().Glb();
            GltfAnimationConversion conversion = ConvertAnimation(glb, animationCase);
            yield return ($"animation_{animationCase.Name}.glb", glb);
            yield return ($"animation_{animationCase.Name}.converted.plain.animx", AnimXFormat.ToArray(conversion.Animation, AssetEncoding.Plain));
            animations.Add(new JsonObject
            {
                ["input"] = $"animation_{animationCase.Name}.glb",
                ["output"] = $"animation_{animationCase.Name}.converted.plain.animx",
                ["allow"] = new JsonArray([.. animationCase.AllowedLosses.Select(name => (JsonNode)name)]),
                ["subdivide_linear_rotations"] = animationCase.SubdivideLinearRotations,
                ["added_rotation_keys"] = conversion.AddedRotationKeys,
                ["losses"] = new JsonObject(conversion.Losses.Select(loss => KeyValuePair.Create(loss.Name, (JsonNode?)loss.Count))),
                ["warnings"] = conversion.Warnings.Count,
                ["targets"] = new JsonArray([.. conversion.Targets.Select(target => (JsonNode)new JsonObject
                {
                    ["node"] = target.NodeIndex,
                    ["name"] = target.NodeName,
                    ["path"] = target.Path.ToString().ToLowerInvariant(),
                    ["morph_target"] = target.MorphTargetIndex,
                    ["morph_name"] = target.MorphTargetName,
                })]),
            });
        }

        var manifest = new JsonObject { ["cases"] = cases, ["containers"] = containers, ["malformed"] = malformed, ["attribute_names"] = named, ["animations"] = animations,
            ["unused_vertices"] = unused };
        yield return (FloatTextName, Encoding.UTF8.GetBytes(FloatText() + "\n"));
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n"));
    }

    public static GltfAnimationConversion ConvertAnimation(byte[] glb, GltfAnimationCase animationCase)
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
        return GltfToAnimation.Convert(file, new GltfAnimationOptions { AllowedLosses = animationCase.AllowedLosses, SubdivideLinearRotations = animationCase.SubdivideLinearRotations });
    }

    public static GltfMeshConversion Convert(byte[] glb, GltfCase gltfCase)
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
        return GltfToMesh.Convert(file, new GltfMeshOptions { MeshName = gltfCase.MeshName, AllowedLosses = gltfCase.AllowedLosses });
    }
}
