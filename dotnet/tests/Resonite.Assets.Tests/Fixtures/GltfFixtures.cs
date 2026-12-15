using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Compression;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Tests.Fixtures;

public static class GltfFixtures
{
    public const string ManifestName = "cases.json";

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach (GltfCase gltfCase in GltfFixtureCatalog.Cases)
        {
            byte[] glb = gltfCase.Build().Glb();
            GltfMeshConversion conversion = Convert(glb, gltfCase);
            yield return ($"{gltfCase.Name}.glb", glb);
            yield return ($"{gltfCase.Name}.converted.plain.meshx", MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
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

        var manifest = new JsonObject { ["cases"] = cases, ["containers"] = containers, ["malformed"] = malformed, ["attribute_names"] = named };
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n"));
    }

    public static GltfMeshConversion Convert(byte[] glb, GltfCase gltfCase)
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
        return GltfToMesh.Convert(file, new GltfMeshOptions { MeshName = gltfCase.MeshName, AllowedLosses = gltfCase.AllowedLosses });
    }
}
