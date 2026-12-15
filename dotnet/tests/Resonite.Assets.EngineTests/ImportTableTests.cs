#if ENGINE
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elements.Assets;

namespace Resonite.Assets.EngineTests;

public class ImportTableTests
{
    private const string WriteVariable = "RESONITE_ASSETS_WRITE_CATALOG";
    private static readonly string TablePath = Fixtures.RepositoryPathOf("catalog/engine_imports.json");

    [Fact]
    public void Engine_import_table_matches_the_catalog()
    {
        string measured = MeasuredTable().ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n";
        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
            File.WriteAllText(TablePath, measured);

        Assert.Equal(File.ReadAllText(TablePath), measured);
    }

    [Fact]
    public void Native_importers_loaded()
    {
        JsonObject classes = MeasuredTable()["classes"]!.AsObject();

        Assert.Contains("fbx", Extensions(classes, "Model"));
        Assert.Contains("png", Extensions(classes, "Texture"));
    }

    // AssetHelper keeps the table private; it lists Assimp's and FreeImage's formats only once their native libraries load.
    private static JsonObject MeasuredTable()
    {
        var table = (IDictionary)typeof(AssetHelper).GetField("associatedExtensions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var freeCad = new HashSet<string>(FreeCADInterface.SupportedFormats);
        var classes = new JsonObject();
        foreach (AssetClass assetClass in table.Keys.Cast<AssetClass>().OrderBy(assetClass => assetClass.ToString(), StringComparer.Ordinal))
        {
            if (table[assetClass] is not IEnumerable extensions)
                continue;
            var primary = new SortedSet<string>(StringComparer.Ordinal);
            var secondary = new SortedSet<string>(StringComparer.Ordinal);
            foreach (object extension in extensions)
            {
                string name = (string)extension.GetType().GetField("ext")!.GetValue(extension)!;
                bool isPrimary = (bool)extension.GetType().GetField("primary")!.GetValue(extension)!;
                // FreeCAD formats join the model list only on a machine with FreeCAD installed.
                if (assetClass == AssetClass.Model && freeCad.Contains(name))
                    continue;
                (isPrimary ? primary : secondary).Add(name);
            }
            classes[assetClass.ToString()] = new JsonObject
            {
                ["primary"] = new JsonArray([.. primary.Select(name => (JsonNode)name)]),
                ["secondary"] = new JsonArray([.. secondary.Select(name => (JsonNode)name)]),
            };
        }
        return new JsonObject
        {
            ["classes"] = classes,
            ["freecad"] = new JsonArray([.. FreeCADInterface.SupportedFormats.Order(StringComparer.Ordinal).Select(name => (JsonNode)name)]),
        };
    }

    private static IEnumerable<string> Extensions(JsonObject classes, string assetClass)
        => classes[assetClass]!["primary"]!.AsArray().Select(node => node!.GetValue<string>());
}
#endif
