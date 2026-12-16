using System.Text.Json.Nodes;

namespace Resonite.Assets.Unity;

/// <summary>The JSON the command line prints and conformance compares: scalars as strings, keys in file order.</summary>
public static class UnityJson
{
    public static JsonNode Node(UnityYamlNode node) => node switch
    {
        UnityYamlScalar scalar => JsonValue.Create(scalar.Value),
        UnityYamlSequence sequence => new JsonArray([.. sequence.Items.Select(Node)]),
        UnityYamlMapping mapping => Mapping(mapping),
        _ => throw new ArgumentOutOfRangeException(nameof(node)),
    };

    /// <summary>A JSON object cannot repeat a key, so such a mapping is written as {"$entries": [[key, value]]}.</summary>
    public const string RepeatedKeysForm = "$entries";

    private static JsonObject Mapping(UnityYamlMapping mapping)
    {
        if (mapping.HasRepeatedKeys)
            return new JsonObject { [RepeatedKeysForm] = new JsonArray([.. mapping.Entries.Select(entry => (JsonNode)new JsonArray(JsonValue.Create(entry.Key), Node(entry.Value)))]) };
        JsonObject json = [];
        foreach (KeyValuePair<string, UnityYamlNode> entry in mapping.Entries)
            json[entry.Key] = Node(entry.Value);
        return json;
    }

    public static JsonArray Documents(UnityFile file) =>
        [.. file.Documents.Select(document => (JsonNode)new JsonObject
        {
            ["class_id"] = document.ClassId,
            ["file_id"] = document.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["stripped"] = document.Stripped,
            ["type"] = document.TypeName,
            ["fields"] = Node(document.Fields),
        })];

    public static JsonObject Package(UnityPackage package) => new()
    {
        ["icon"] = package.Icon is null ? null : new JsonObject
        {
            ["length"] = package.Icon.Length,
            ["sha256"] = package.Icon.Sha256,
        },
        ["entries"] = new JsonArray([.. package.Entries.Select(entry => (JsonNode)new JsonObject
        {
            ["guid"] = entry.Guid,
            ["path"] = entry.Path,
            ["pathname_extra_lines"] = new JsonArray([.. entry.PathnameExtraLines.Select(line => (JsonNode)JsonValue.Create(line))]),
            ["meta_sha256"] = entry.Meta is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(entry.Meta)),
            ["asset_length"] = entry.HasAsset ? entry.AssetLength : null,
            ["asset_sha256"] = entry.AssetSha256,
            ["preview"] = entry.HasPreview,
            ["apple_double"] = new JsonArray([.. entry.AppleDouble.Select(item => (JsonNode)new JsonObject
            {
                ["member"] = item.Member,
                ["length"] = item.Length,
                ["sha256"] = item.Sha256,
            })]),
        })]),
    };
}
