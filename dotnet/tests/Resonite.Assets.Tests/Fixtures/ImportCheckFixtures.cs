using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.ImportChecks;

namespace Resonite.Assets.Tests.Fixtures;

public static class ImportCheckFixtures
{
    public const string Directory = "import_checks";
    public const string ManifestName = "cases.json";
    public const string ExpectedMaterialsSuffix = ".expected_materials.json";

    // The command's exit codes a case can expect beside 0: the engine refuses the file, or a --fail-on finding was reported.
    private const int Refused = 3;
    private const int Flagged = 4;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n" };

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        var cases = new JsonArray();
        foreach (ImportCheckCase importCase in ImportCheckFixtureCatalog.Cases)
        {
            yield return ($"{importCase.Name}.glb", importCase.Build().Glb());
            var options = new JsonObject();
            if (importCase.Options.AcceptedStrips.Length > 0)
                options["accept_strips"] = Strings(importCase.Options.AcceptedStrips);
            if (importCase.Options.AcceptStripsBelow > 0f)
                options["accept_strips_below"] = importCase.Options.AcceptStripsBelow;
            if (importCase.Options.ExpectedMaterials is { } expected)
            {
                string file = $"{importCase.Name}{ExpectedMaterialsSuffix}";
                yield return (file, Encoding.UTF8.GetBytes(new JsonObject(expected.OrderBy(material => material.Key, StringComparer.Ordinal)
                    .Select(material => KeyValuePair.Create(material.Key, (JsonNode?)Strings(material.Value)))).ToJsonString(Indented) + "\n"));
                options["expect_materials"] = file;
            }
            if (importCase.Options.FailOn.Length > 0)
                options["fail_on"] = Strings(importCase.Options.FailOn);
            bool imports = !importCase.Findings.Keys.Any(GltfImportCheck.Blocking.Contains);
            var entry = new JsonObject
            {
                ["name"] = importCase.Name,
                ["input"] = $"{importCase.Name}.glb",
                ["options"] = options,
                ["imports"] = imports,
                ["exit"] = !imports ? Refused : importCase.Findings.Keys.Any(importCase.Options.FailOn.Contains) ? Flagged : 0,
                ["findings"] = new JsonObject(importCase.Findings.OrderBy(finding => finding.Key, StringComparer.Ordinal)
                    .Select(finding => KeyValuePair.Create(finding.Key, (JsonNode?)finding.Value))),
            };
            if (importCase.Names.Count > 0)
                entry["names"] = new JsonObject(importCase.Names.OrderBy(names => names.Key, StringComparer.Ordinal)
                    .Select(names => KeyValuePair.Create(names.Key, (JsonNode?)Strings(names.Value))));
            cases.Add(entry);
        }
        var manifest = new JsonObject { ["import_vertex_colours"] = false, ["cases"] = cases };
        yield return (ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString(Indented) + "\n"));
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)value)]);
}
