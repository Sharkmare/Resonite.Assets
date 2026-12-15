using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Compression;
using Resonite.Assets.Fbx;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Tests.Fixtures;

// The meshes FbxToMesh makes of the files Blender exported (fixtures/fbx/export_blender_fixtures.py) and of the ASCII
// file written by hand. The inputs are kept as committed; only the converted meshes and their manifest are written here.
public static class FbxFixtures
{
    public const string ManifestName = "conversions.json";

    public static readonly (string Name, string[] AllowedLosses)[] Inputs =
    [
        ("blender_polygons", []),
        ("blender_skinned", []),
        ("blender_shape_keys", []),
        ("blender_tangents", []),
        ("synthetic_mesh", [FbxToMesh.ColourSetsBeyondFirst, FbxToMesh.LinePolygons]),
        ("synthetic_in_between", []),
        ("synthetic_shape_without_normals", []),
    ];

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach ((string name, string[] allowedLosses) in Inputs)
        {
            FbxMeshConversion conversion = FbxToMesh.Convert(Path.Combine(FixtureFiles.Root, "fbx", $"{name}.fbx"), new FbxMeshOptions { AllowedLosses = allowedLosses });
            yield return ($"{name}.converted.plain.meshx", MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
            cases.Add(new JsonObject
            {
                ["input"] = $"{name}.fbx",
                ["output"] = $"{name}.converted.plain.meshx",
                ["allow"] = new JsonArray([.. allowedLosses.Select(loss => (JsonNode)loss)]),
                ["losses"] = new JsonObject(conversion.Losses.Select(loss => KeyValuePair.Create(loss.Name, (JsonNode?)loss.Count))),
                ["warnings"] = conversion.Warnings.Count,
            });
        }
        var manifest = new JsonObject { ["cases"] = cases };
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n"));
    }
}
