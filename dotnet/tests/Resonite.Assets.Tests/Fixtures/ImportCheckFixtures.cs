using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.ImportChecks;

namespace Resonite.Assets.Tests.Fixtures;

public static class ImportCheckFixtures
{
    public const string Directory = "import_checks";
    public const string ManifestName = "cases.json";

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach (ImportCheckCase importCase in ImportCheckFixtureCatalog.Cases)
        {
            yield return ($"{importCase.Name}.glb", importCase.Build().Glb());
            cases.Add(new JsonObject
            {
                ["input"] = $"{importCase.Name}.glb",
                ["imports"] = !importCase.Findings.Keys.Any(GltfImportCheck.Blocking.Contains),
                ["findings"] = new JsonObject(importCase.Findings.OrderBy(finding => finding.Key, StringComparer.Ordinal)
                    .Select(finding => KeyValuePair.Create(finding.Key, (JsonNode?)finding.Value))),
            });
        }
        var manifest = new JsonObject { ["import_vertex_colours"] = false, ["cases"] = cases };
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n"));
    }
}
