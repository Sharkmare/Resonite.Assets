using System.Globalization;

namespace Resonite.Assets.Unity;

/// <summary>A pair of numbers kept as written, a texture's tiling or offset.</summary>
public sealed record UnityMaterialVector(string X, string Y);

/// <summary>A texture slot: its texture, a null reference when the slot is empty, and its tiling and offset.</summary>
public sealed record UnityMaterialTexture(string Name, UnityReference Texture, UnityMaterialVector Scale, UnityMaterialVector Offset);

/// <summary>A float or int property, its value kept as written.</summary>
public sealed record UnityMaterialNumber(string Name, string Value);

/// <summary>A color or vector property, its four components kept as written.</summary>
public sealed record UnityMaterialColor(string Name, string R, string G, string B, string A);

/// <summary>A Material document (class 21) and its saved properties, none interpreted.</summary>
public sealed class UnityMaterial
{
    public const int MaterialClassId = 21;
    public const int NoCustomRenderQueue = -1;

    public string Name { get; private init; } = "";

    public UnityReference? Shader { get; private init; }

    public UnityReference? Parent { get; private init; }

    public IReadOnlyList<string> Keywords { get; private init; } = [];

    public IReadOnlyList<string> InvalidKeywords { get; private init; } = [];

    public int CustomRenderQueue { get; private init; } = NoCustomRenderQueue;

    public int LightmapFlags { get; private init; }

    public bool DoubleSidedGi { get; private init; }

    public bool EnableInstancingVariants { get; private init; }

    public IReadOnlyList<string> DisabledShaderPasses { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string>> StringTags { get; private init; } = [];

    public IReadOnlyList<UnityMaterialTexture> Textures { get; private init; } = [];

    public IReadOnlyList<UnityMaterialNumber> Floats { get; private init; } = [];

    public IReadOnlyList<UnityMaterialNumber> Ints { get; private init; } = [];

    public IReadOnlyList<UnityMaterialColor> Colors { get; private init; } = [];

    public static UnityMaterial ReadFile(string path) => Read(UnityFile.Read(path), Path.GetFileName(path));

    /// <summary>The one Material document of a file, such as a .mat.</summary>
    public static UnityMaterial Read(UnityFile file, string source = "file")
    {
        UnityDocument[] materials = [.. file.Documents.Where(document => document.ClassId == MaterialClassId)];
        if (materials.Length == 0)
            throw new InvalidDataException($"{source}: holds no Material document (class 21).");
        if (materials.Length > 1)
            throw new InvalidDataException($"{source}: holds {materials.Length} Material documents, expected one.");
        return FromDocument(materials[0], source);
    }

    public static UnityMaterial FromDocument(UnityDocument document, string source = "file")
    {
        if (document.Stripped)
            throw new InvalidDataException($"{source}: the Material document is stripped, a stand-in for an object from a prefab source.");
        UnityYamlNode fields = document.Fields;
        UnityYamlNode? saved = fields["m_SavedProperties"];
        return new UnityMaterial
        {
            Name = Text(fields["m_Name"], "m_Name", source) ?? "",
            Shader = Reference(fields["m_Shader"], "m_Shader", source),
            Parent = Reference(fields["m_Parent"], "m_Parent", source),
            Keywords = fields["m_ValidKeywords"] is not null
                ? Scalars(fields["m_ValidKeywords"], "m_ValidKeywords", source)
                : ShaderKeywords(fields["m_ShaderKeywords"], source),
            InvalidKeywords = Scalars(fields["m_InvalidKeywords"], "m_InvalidKeywords", source),
            CustomRenderQueue = Integer(fields["m_CustomRenderQueue"], "m_CustomRenderQueue", NoCustomRenderQueue, source),
            LightmapFlags = Integer(fields["m_LightmapFlags"], "m_LightmapFlags", 0, source),
            DoubleSidedGi = Flag(fields["m_DoubleSidedGI"], "m_DoubleSidedGI", source),
            EnableInstancingVariants = Flag(fields["m_EnableInstancingVariants"], "m_EnableInstancingVariants", source),
            DisabledShaderPasses = Scalars(fields["disabledShaderPasses"], "disabledShaderPasses", source),
            StringTags = StringTagMap(fields["stringTagMap"], source),
            Textures = [.. Section(saved, "m_TexEnvs", source).Select(entry => Texture(entry.Name, entry.Value, source))],
            Floats = [.. Section(saved, "m_Floats", source).Select(entry => Number(entry.Name, entry.Value, source))],
            Ints = [.. Section(saved, "m_Ints", source).Select(entry => Number(entry.Name, entry.Value, source))],
            Colors = [.. Section(saved, "m_Colors", source).Select(entry => Color(entry.Name, entry.Value, source))],
        };
    }

    /// <summary>One-key mappings, first and second pairs, or Unity 4 data entries.</summary>
    private static List<(string Name, UnityYamlNode Value)> Section(UnityYamlNode? saved, string section, string source)
    {
        UnityYamlNode? node = saved?[section];
        List<(string, UnityYamlNode)> entries = [];
        string refusal = $"{source}: m_SavedProperties.{section} is neither a list of one-key mappings or first and second pairs, nor Unity 4's repeated data entries.";
        switch (node)
        {
            case null:
                break;
            case UnityYamlScalar { Value: "" }:
                break;
            case UnityYamlSequence sequence:
                foreach (UnityYamlNode item in sequence.Items)
                {
                    if (item is UnityYamlMapping { Entries.Count: 1 } single)
                        entries.Add((single.Entries[0].Key, single.Entries[0].Value));
                    else if (item is UnityYamlMapping { Entries.Count: 2 } pair && pair["first"]?["name"]?.Text is string name && pair["second"] is UnityYamlNode second)
                        entries.Add((name, second));
                    else
                        throw new InvalidDataException(refusal);
                }
                break;
            case UnityYamlMapping mapping:
                foreach (KeyValuePair<string, UnityYamlNode> entry in mapping.Entries)
                {
                    if (entry.Key != "data" || entry.Value["first"]?["name"]?.Text is not string name || entry.Value["second"] is not UnityYamlNode value)
                        throw new InvalidDataException(refusal);
                    entries.Add((name, value));
                }
                break;
            default:
                throw new InvalidDataException(refusal);
        }
        return entries;
    }

    private static UnityMaterialTexture Texture(string name, UnityYamlNode value, string source)
    {
        string refusal = $"{source}: the texture slot '{name}' lacks m_Texture as a reference, or m_Scale or m_Offset as two numbers.";
        UnityReference texture = UnityReference.From(value["m_Texture"]) ?? throw new InvalidDataException(refusal);
        return new UnityMaterialTexture(name, texture, Vector(value["m_Scale"], refusal), Vector(value["m_Offset"], refusal));
    }

    private static UnityMaterialVector Vector(UnityYamlNode? node, string refusal) =>
        node?["x"]?.Text is string x && node["y"]?.Text is string y ? new UnityMaterialVector(x, y) : throw new InvalidDataException(refusal);

    private static UnityMaterialNumber Number(string name, UnityYamlNode value, string source) =>
        value.Text is string text ? new UnityMaterialNumber(name, text) : throw new InvalidDataException($"{source}: the value of '{name}' is not a scalar.");

    private static UnityMaterialColor Color(string name, UnityYamlNode value, string source) =>
        value["r"]?.Text is string r && value["g"]?.Text is string g && value["b"]?.Text is string b && value["a"]?.Text is string a
            ? new UnityMaterialColor(name, r, g, b, a)
            : throw new InvalidDataException($"{source}: the color '{name}' lacks r, g, b or a.");

    private static string? Text(UnityYamlNode? node, string field, string source) =>
        node is null ? null : node.Text ?? throw new InvalidDataException($"{source}: {field} is not text.");

    private static UnityReference? Reference(UnityYamlNode? node, string field, string source) =>
        node is null ? null : UnityReference.From(node) ?? throw new InvalidDataException($"{source}: {field} is not a reference.");

    private static int Integer(UnityYamlNode? node, string field, int absent, string source)
    {
        if (node is null)
            return absent;
        return node.Text is string text && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw new InvalidDataException($"{source}: {field} is not an integer.");
    }

    private static bool Flag(UnityYamlNode? node, string field, string source) =>
        Integer(node, field, 0, source) switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidDataException($"{source}: {field} is not 0 or 1."),
        };

    private static IReadOnlyList<string> Scalars(UnityYamlNode? node, string field, string source)
    {
        switch (node)
        {
            case null:
            case UnityYamlScalar { Value: "" }:
                return [];
            case UnityYamlSequence sequence when sequence.Items.All(item => item is UnityYamlScalar):
                return [.. sequence.Items.Select(item => item.Text!)];
            default:
                throw new InvalidDataException($"{source}: {field} is not a list of text.");
        }
    }

    /// <summary>The keywords older files write as one space-separated string, and some as a list.</summary>
    private static IReadOnlyList<string> ShaderKeywords(UnityYamlNode? node, string source) =>
        node is UnityYamlSequence
            ? Scalars(node, "m_ShaderKeywords", source)
            : [.. (Text(node, "m_ShaderKeywords", source) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    private static IReadOnlyList<KeyValuePair<string, string>> StringTagMap(UnityYamlNode? node, string source)
    {
        switch (node)
        {
            case null:
            case UnityYamlScalar { Value: "" }:
                return [];
            case UnityYamlMapping mapping when mapping.Entries.All(entry => entry.Value is UnityYamlScalar):
                return [.. mapping.Entries.Select(entry => new KeyValuePair<string, string>(entry.Key, entry.Value.Text!))];
            default:
                throw new InvalidDataException($"{source}: stringTagMap is not a mapping of text.");
        }
    }
}
