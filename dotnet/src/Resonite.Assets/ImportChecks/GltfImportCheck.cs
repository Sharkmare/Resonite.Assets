using System.Text.Json;
using Resonite.Assets.Gltf;
using static Resonite.Assets.Conversion.EngineImport;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;
using static Resonite.Assets.ImportChecks.FindingNames;

namespace Resonite.Assets.ImportChecks;

// The import settings a check is made against, as a loss following from a user's choice is no finding.
public sealed record ImportCheckOptions
{
    // Off as in ModelImportSettings.PBS, and only with it on are vertex colours linearised twice.
    public bool ImportVertexColours { get; init; }

    // Findings a client no longer has because a mod there fixes them, each a known finding id.
    public IReadOnlyCollection<string> FixedFindings { get; init; } = [];

    // Materials the caller requires, with a texture in each slot named (GltfImportCheck.TextureSlots).
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>> ExpectedMaterials { get; init; } = new Dictionary<string, IReadOnlyCollection<string>>();

    // Blendshapes the caller agreed to lose to the import's strip, each a shape name or "mesh/shape".
    public IReadOnlyCollection<string> AcceptedStrips { get; init; } = [];

    // A stripped blendshape whose largest delta component is under this, in mesh units, is also accepted.
    public float AcceptStripsBelow { get; init; }

    // The expected-materials file, a JSON object from material name to the texture slots it must have.
    public static IReadOnlyDictionary<string, IReadOnlyCollection<string>> ReadExpectedMaterials(string path)
    {
        byte[] json = File.ReadAllBytes(path);
        JsonInput.Validate(json);
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{path}: expected materials are a JSON object from material name to an array of texture slots.");
        var expected = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        foreach (JsonProperty material in document.RootElement.EnumerateObject())
        {
            if (material.Value.ValueKind != JsonValueKind.Array || material.Value.EnumerateArray().Any(slot => slot.ValueKind != JsonValueKind.String))
                throw new InvalidDataException($"{path}: material '{material.Name}' needs an array of texture slot names.");
            expected[material.Name] = [.. material.Value.EnumerateArray().Select(slot => slot.GetString()!)];
        }
        return expected;
    }

    internal void RefuseUnknownFindings(IReadOnlyList<string> known, bool sortIds = false)
    {
        IEnumerable<string> unknown = FixedFindings.Where(id => !known.Contains(id));
        if (sortIds)
            unknown = unknown.Order(StringComparer.Ordinal);
        string[] listed = [.. unknown];
        if (listed.Length > 0)
            throw new ArgumentException($"Unknown finding ids: {string.Join(", ", listed)}.", "options");
    }

    internal void RefuseUnusableSettings()
    {
        string[] unknownSlots = [.. ExpectedMaterials.Values.SelectMany(slots => slots).Where(slot => !GltfImportCheck.TextureSlots.Contains(slot)).Distinct()];
        if (unknownSlots.Length > 0)
            throw new ArgumentException($"Unknown texture slots: {string.Join(", ", unknownSlots)}; known are {string.Join(", ", GltfImportCheck.TextureSlots)}.", "options");
        if (!float.IsFinite(AcceptStripsBelow) || AcceptStripsBelow < 0f)
            throw new ArgumentException("AcceptStripsBelow is a distance in mesh units, zero or more.", "options");
    }

    // True for a blendshape the import strips that the caller did not agree to lose.
    internal bool ReportsStrip(float largestDelta, string meshLabel, string shapeName) =>
        largestDelta < GltfImportCheck.BlendshapeKeepThreshold && !(largestDelta < AcceptStripsBelow || AcceptedStrips.Contains(shapeName) || AcceptedStrips.Contains($"{meshLabel}/{shapeName}"));
}

// Names lists what was counted, for the findings whose items have a name a caller acts on.
public sealed record ImportFinding(string Id, int Count)
{
    public IReadOnlyList<string> Names { get; init; } = [];
}

public sealed record ImportCheckReport(IReadOnlyList<ImportFinding> Findings)
{
    public bool ImportsAtAll => !Findings.Any(finding => GltfImportCheck.Blocking.Contains(finding.Id) || BlendImportCheck.FindingIds.Contains(finding.Id));
}

// What Resonite's model import does to a glTF or glb file, findings in catalog/import_findings.json.
public static class GltfImportCheck
{
    public const string NoScene = "no-scene";
    public const string NegativeTexcoord = "negative-texcoord";
    public const string TexcoordNotUint = "texcoord-not-uint";
    public const string SkinWithoutInverseBindMatrices = "skin-without-inverse-bind-matrices";
    public const string BoneInfluencesOver4 = "bone-influences-over-4";
    public const string EmptyBlendshapeStripped = "empty-blendshape-stripped";
    public const string DuplicateBlendshapeName = "duplicate-blendshape-name";
    public const string MorphTargetWeightsIgnored = "morph-target-weights-ignored";
    public const string VertexColoursLinearisedTwice = "vertex-colours-linearised-twice";
    public const string NeutralBoneVertices = "neutral-bone-vertices";
    public const string AccessorWithoutBufferView = "accessor-without-buffer-view";
    public const string MetallicRoughnessFactorsIgnored = "metallic-roughness-factors-ignored";
    public const string MetallicRoughnessTextureMisread = "metallic-roughness-texture-misread";
    public const string OcclusionTextureIgnored = "occlusion-texture-ignored";
    public const string AlphaModeIgnored = "alpha-mode-ignored";
    public const string DoubleSidedIgnored = "double-sided-ignored";
    public const string UnlitIgnored = "unlit-ignored";
    public const string NormalScaleIgnored = "normal-scale-ignored";
    public const string TextureTransformIgnored = "texture-transform-ignored";
    public const string TextureUvSetIgnored = "texture-uv-set-ignored";
    public const string EmissiveStrengthIgnored = "emissive-strength-ignored";
    public const string MaterialExtensionIgnored = "material-extension-ignored";
    public const string SamplerWrapModeLost = "sampler-wrap-mode-lost";
    public const string SamplerFilterIgnored = "sampler-filter-ignored";
    public const string TextureWithoutImage = "texture-without-image";
    public const string UnnamedBlendshape = "unnamed-blendshape";
    public const string NegativeScaleNode = "negative-scale-node";
    public const string ExpectedMaterialMissing = "expected-material-missing";
    public const string ExpectedTextureMissing = "expected-texture-missing";

    public static IReadOnlyList<string> FindingIds { get; } =
    [
        NoScene, NegativeTexcoord, TexcoordNotUint, SkinWithoutInverseBindMatrices, BoneInfluencesOver4, EmptyBlendshapeStripped, DuplicateBlendshapeName,
        MorphTargetWeightsIgnored, VertexColoursLinearisedTwice, NeutralBoneVertices,
        AccessorWithoutBufferView, MetallicRoughnessFactorsIgnored, MetallicRoughnessTextureMisread, OcclusionTextureIgnored,
        AlphaModeIgnored, DoubleSidedIgnored, UnlitIgnored, NormalScaleIgnored, TextureTransformIgnored, TextureUvSetIgnored,
        EmissiveStrengthIgnored, MaterialExtensionIgnored, SamplerWrapModeLost, SamplerFilterIgnored, TextureWithoutImage,
        UnnamedBlendshape, NegativeScaleNode, ExpectedMaterialMissing, ExpectedTextureMissing,
    ];

    // The material textures the engine maps, by the name of their texture info in glTF without "Texture".
    public static IReadOnlyList<string> TextureSlots { get; } = ["baseColor", "metallicRoughness", "normal", "occlusion", "emissive"];

    public static IReadOnlySet<string> Blocking { get; } = new HashSet<string> { NoScene, NegativeTexcoord, TexcoordNotUint, SkinWithoutInverseBindMatrices, AccessorWithoutBufferView };

    // MeshX.IsValidBlendshapeValue keeps a blendshape when a delta component reaches this, in mesh units.
    internal const float BlendshapeKeepThreshold = 0.001f;

    // The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
    private const string NeutralBoneName = "neutral_bone";

    private static readonly (string Extension, string[] Slots)[] ExtensionTextureSlots =
    [
        ("KHR_materials_pbrSpecularGlossiness", ["diffuseTexture", "specularGlossinessTexture"]),
        ("KHR_materials_specular", ["specularTexture", "specularColorTexture"]),
        ("KHR_materials_clearcoat", ["clearcoatTexture", "clearcoatRoughnessTexture", "clearcoatNormalTexture"]),
        ("KHR_materials_sheen", ["sheenColorTexture", "sheenRoughnessTexture"]),
        ("KHR_materials_transmission", ["transmissionTexture"]),
        ("KHR_materials_volume", ["thicknessTexture"]),
    ];

    // PBS_Metallic.OnAwake sets Metallic 0 and Smoothness 0.25, which the PBS mapper never changes.
    private const float EngineMetallic = 0f;
    private const float EngineRoughness = 0.75f;

    private const int RepeatWrap = 10497;
    private const int NearestFilter = 9728;
    private const string UnlitExtension = "KHR_materials_unlit";
    private const string EmissiveStrengthExtension = "KHR_materials_emissive_strength";
    private const string TextureTransformExtension = "KHR_texture_transform";

    private static readonly string[] SkinningAttributes = ["JOINTS_0", "WEIGHTS_0"];

    public static ImportCheckReport Check(string path, ImportCheckOptions? options = null)
    {
        using GltfFile file = GltfFile.Read(path);
        return Check(file, options);
    }

    public static ImportCheckReport Check(GltfFile file, ImportCheckOptions? options = null)
    {
        options ??= new ImportCheckOptions();
        options.RefuseUnknownFindings(FindingIds);
        options.RefuseUnusableSettings();

        var counts = FindingIds.ToDictionary(id => id, _ => 0);
        var names = FindingIds.ToDictionary(id => id, _ => new List<string>());
        counts[NoScene] = DefaultScene(file) is null ? 1 : 0;
        SortedSet<int> imported = ImportedNodes(file);
        CheckTexcoords(file, imported, counts, names);
        counts[SkinWithoutInverseBindMatrices] = Enumerable.Range(0, file.Count("skins"))
            .Count(index => !file.Item("skins", index).TryGetProperty("inverseBindMatrices", out _));
        CheckAccessorData(file, counts, names);
        SortedSet<int> meshes = DrawnMeshes(file, imported);
        var neutral = new NeutralBones(file, imported);
        foreach (int mesh in meshes)
            CheckMesh(file, mesh, neutral, options, counts, names);
        SortedSet<int> materials = DrawnMaterials(file, meshes);
        foreach (int material in materials)
        {
            CheckMaterial(file, material, counts);
            foreach (string slot in TextureSlots.Where(slot => TextureOf(file.Item("materials", material), slot) is JsonElement info && !HasImage(file, info)))
                Name(counts, names, TextureWithoutImage, $"{MaterialLabel(file, material)}/{slot}");
        }
        foreach (int node in imported.Where(node => Mirrors(file.Item("nodes", node), $"nodes[{node}]")))
            Name(counts, names, NegativeScaleNode, Label(file.Item("nodes", node), node));
        CheckExpectedMaterials(file, materials, options, counts, names);

        ImportFinding[] findings = [.. FindingIds
            .Where(id => counts[id] > 0 && !options.FixedFindings.Contains(id))
            .Select(id => new ImportFinding(id, counts[id]) { Names = names[id] })];
        return new ImportCheckReport(findings);
    }

    private static void CheckExpectedMaterials(GltfFile file, SortedSet<int> drawn, ImportCheckOptions options, Dictionary<string, int> counts, Dictionary<string, List<string>> names)
    {
        foreach ((string material, IReadOnlyCollection<string> slots) in options.ExpectedMaterials.OrderBy(expected => expected.Key, StringComparer.Ordinal))
        {
            int? found = drawn
                .Select(index => (int?)index)
                .FirstOrDefault(index => file.Item("materials", index!.Value).TryGetProperty("name", out JsonElement name) && name.GetString() == material);
            if (found is not int index)
            {
                Name(counts, names, ExpectedMaterialMissing, material);
                continue;
            }
            foreach (string slot in TextureSlots.Where(slots.Contains).Where(slot => TextureOf(file.Item("materials", index), slot) is null))
                Name(counts, names, ExpectedTextureMissing, $"{material}/{slot}");
        }
    }

    // Assimp imports the scene the file names, scene 0 when it names none, and refuses a file without it.
    private static int? DefaultScene(GltfFile file)
    {
        if (Child(file.Root, "scenes") is not { ValueKind: JsonValueKind.Array } scenes)
            return null;
        double scene = 0;
        if (file.Root.TryGetProperty("scene", out JsonElement named))
        {
            if (!IsUint(named))
                return null;
            scene = named.GetDouble();
        }
        return scene < scenes.GetArrayLength() ? (int)scene : null;
    }

    private static SortedSet<int> ImportedNodes(GltfFile file)
    {
        var found = new SortedSet<int>();
        if (DefaultScene(file) is not int scene)
            return found;
        var pending = new Stack<int>(Indices(Child(file.Item("scenes", scene), "nodes")));
        while (pending.TryPop(out int node))
            if (found.Add(node))
                foreach (int child in Indices(Child(file.Item("nodes", node), "children")))
                    pending.Push(child);
        return found;
    }

    private static IEnumerable<int> Indices(JsonElement? array) =>
        array is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Select(item => item.GetInt32()) : [];

    // float4x4.Decompose rebuilds X from Y and Z, so a 3x3 part with negative determinant loses a mirror.
    private static bool Mirrors(JsonElement node, string where)
    {
        if (Child(node, "matrix") is { ValueKind: JsonValueKind.Array } matrix)
        {
            double[] m = [.. matrix.EnumerateArray().Select((value, at) => Narrowable(value, $"{where}.matrix[{at}]"))];
            return m[0] * (m[5] * m[10] - m[6] * m[9]) - m[4] * (m[1] * m[10] - m[2] * m[9]) + m[8] * (m[1] * m[6] - m[2] * m[5]) < 0;
        }
        return Child(node, "scale") is { ValueKind: JsonValueKind.Array } scale && scale.EnumerateArray().Select((value, at) => Narrowable(value, $"{where}.scale[{at}]")).Aggregate(1.0, (product, value) => product * value) < 0;
    }

    private static JsonElement? TextureOf(JsonElement material, string slot)
    {
        JsonElement owner = material;
        if (slot is "baseColor" or "metallicRoughness" && !material.TryGetProperty("pbrMetallicRoughness", out owner))
            return null;
        return owner.TryGetProperty(slot + "Texture", out JsonElement info) && info.ValueKind == JsonValueKind.Object ? info : null;
    }

    // A texture with no source leaves the import nothing to load, which glTF allows only via an extension.
    private static bool HasImage(GltfFile file, JsonElement info) =>
        info.TryGetProperty("index", out JsonElement index) && file.Item("textures", (int)index.GetDouble()).TryGetProperty("source", out _);

    private static string MaterialLabel(GltfFile file, int material) => Label(file.Item("materials", material), material);

    private static string Label(JsonElement element, int index) =>
        element.TryGetProperty("name", out JsonElement name) && name.GetString() is { Length: > 0 } text ? text : index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void CheckAccessorData(GltfFile file, Dictionary<string, int> counts, Dictionary<string, List<string>> names)
    {
        var empty = new HashSet<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((int accessor, string use) in AccessorUses(file))
        {
            if (file.Item("accessors", accessor) is var found && (found.TryGetProperty("bufferView", out _) || found.TryGetProperty("sparse", out _)))
                continue;
            empty.Add(accessor);
            if (seen.Add(use))
                names[AccessorWithoutBufferView].Add(use);
        }
        counts[AccessorWithoutBufferView] = empty.Count;
    }

    private static IEnumerable<(int Accessor, string Use)> AccessorUses(GltfFile file)
    {
        for (int index = 0; index < file.Count("meshes"); index++)
        {
            JsonElement mesh = file.Item("meshes", index);
            string[] shapeNames = GltfToMesh.TargetNames(mesh);
            foreach (JsonElement primitive in mesh.GetProperty("primitives").EnumerateArray())
            {
                string material = primitive.TryGetProperty("material", out JsonElement named) ? MaterialLabel(file, named.GetInt32()) : "no material";
                string owner = $"{Label(mesh, index)}/{material}";
                foreach (JsonProperty attribute in primitive.GetProperty("attributes").EnumerateObject())
                    yield return (attribute.Value.GetInt32(), $"{owner}/{attribute.Name}");
                if (primitive.TryGetProperty("indices", out JsonElement indices))
                    yield return (indices.GetInt32(), $"{owner}/indices");
                if (!primitive.TryGetProperty("targets", out JsonElement targets))
                    continue;
                int shape = 0;
                foreach (JsonElement target in targets.EnumerateArray())
                {
                    string shapeName = shape < shapeNames.Length && shapeNames[shape].Length > 0 ? shapeNames[shape] : shape.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    foreach (JsonProperty attribute in target.EnumerateObject())
                        yield return (attribute.Value.GetInt32(), $"{owner}/{shapeName}/{attribute.Name}");
                    shape++;
                }
            }
        }
    }

    // Assimp reads texCoord only in these places, and refuses the file for anything but a uint there.
    private static void CheckTexcoords(GltfFile file, SortedSet<int> imported, Dictionary<string, int> counts, Dictionary<string, List<string>> names)
    {
        foreach (int index in MaterialsAssimpReads(file, imported))
        {
            JsonElement material = file.Item("materials", index);
            foreach ((string slot, JsonElement info) in ReadTextureInfos(file, material))
            {
                if (Child(info, "texCoord") is not { } coordinate || IsUint(coordinate))
                    continue;
                bool negative = coordinate.ValueKind == JsonValueKind.Number && coordinate.GetDouble() < 0;
                Name(counts, names, negative ? NegativeTexcoord : TexcoordNotUint, $"{Label(material, index)}/{slot}");
            }
        }
    }

    // Spelling counts: 0 and -0 are uints to the reader, 0.0 and 1e0 are not.
    private static bool IsUint(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && (value.GetRawText() == "-0" || uint.TryParse(value.GetRawText(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));

    private static IEnumerable<(string Slot, JsonElement Info)> ReadTextureInfos(GltfFile file, JsonElement material)
    {
        foreach (string slot in TextureSlots)
            if (TextureOf(material, slot) is JsonElement info)
                yield return (slot, info);
        string[] used = Child(file.Root, "extensionsUsed") is { ValueKind: JsonValueKind.Array } list
            ? [.. list.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)]
            : [];
        foreach ((string extension, string[] slots) in ExtensionTextureSlots)
        {
            if (!used.Contains(extension) || Child(Child(material, "extensions"), extension) is not { } owner)
                continue;
            foreach (string slot in slots)
                if (Child(owner, slot) is { ValueKind: JsonValueKind.Object } info)
                    yield return ($"{extension}.{slot}", info);
        }
    }

    // Assimp reads the default scene, every skin's joints and every animated node, with their children.
    private static SortedSet<int> MaterialsAssimpReads(GltfFile file, SortedSet<int> imported)
    {
        var pending = new Stack<int>(imported);
        for (int skin = 0; skin < file.Count("skins"); skin++)
            foreach (int joint in Indices(Child(file.Item("skins", skin), "joints")))
                pending.Push(joint);
        for (int animation = 0; animation < file.Count("animations"); animation++)
            if (Child(file.Item("animations", animation), "channels") is { ValueKind: JsonValueKind.Array } channels)
                foreach (JsonElement channel in channels.EnumerateArray())
                    if (Child(Child(channel, "target"), "node") is { ValueKind: JsonValueKind.Number } target)
                        pending.Push(target.GetInt32());
        var reached = new HashSet<int>();
        var materials = new SortedSet<int>();
        while (pending.TryPop(out int index))
        {
            if (!reached.Add(index))
                continue;
            JsonElement node = file.Item("nodes", index);
            foreach (int child in Indices(Child(node, "children")))
                pending.Push(child);
            if (Child(node, "mesh") is not { } mesh)
                continue;
            foreach (JsonElement primitive in file.Item("meshes", mesh.GetInt32()).GetProperty("primitives").EnumerateArray())
                if (primitive.TryGetProperty("material", out JsonElement material))
                    materials.Add(material.GetInt32());
        }
        return materials;
    }

    // ModelImporter.ImportNode builds only what an imported node places.
    private static SortedSet<int> DrawnMeshes(GltfFile file, SortedSet<int> imported)
    {
        var meshes = new SortedSet<int>();
        foreach (int node in imported)
            if (Child(file.Item("nodes", node), "mesh") is { } mesh)
                meshes.Add(mesh.GetInt32());
        return meshes;
    }

    private static SortedSet<int> DrawnMaterials(GltfFile file, SortedSet<int> meshes)
    {
        var materials = new SortedSet<int>();
        foreach (int mesh in meshes)
            foreach (JsonElement primitive in file.Item("meshes", mesh).GetProperty("primitives").EnumerateArray())
                if (primitive.TryGetProperty("material", out JsonElement material))
                    materials.Add(material.GetInt32());
        return materials;
    }

    // ModelImportSettings.PBS reads only a glTF material's base and emissive colours and texture slots.
    private static void CheckMaterial(GltfFile file, int index, Dictionary<string, int> counts)
    {
        JsonElement material = file.Item("materials", index);
        string where = $"materials[{index}]";
        JsonElement? pbr = Child(material, "pbrMetallicRoughness");
        JsonElement? extensions = Child(material, "extensions");
        bool unlit = extensions is { } present && present.TryGetProperty(UnlitExtension, out _);
        (string Path, JsonElement Info)[] textures = [.. TextureInfos(material, where)];
        List<int> samplers = [];
        foreach ((string path, JsonElement info) in textures)
        {
            int texture = GltfFile.Int32Of(info.GetProperty("index"), $"{path}.index");
            if (file.Item("textures", texture).TryGetProperty("sampler", out JsonElement sampler))
                samplers.Add(GltfFile.Int32Of(sampler, $"textures[{texture}].sampler"));
        }

        float metallic = unlit ? EngineMetallic : Number(pbr, "metallicFactor", 1, $"{where}.pbrMetallicRoughness");
        float roughness = unlit ? EngineRoughness : Number(pbr, "roughnessFactor", 1, $"{where}.pbrMetallicRoughness");
        Count(counts, MetallicRoughnessFactorsIgnored, metallic != EngineMetallic || roughness != EngineRoughness);
        Count(counts, MetallicRoughnessTextureMisread, Child(pbr, "metallicRoughnessTexture") is not null);
        Count(counts, OcclusionTextureIgnored, Child(material, "occlusionTexture") is not null);
        Count(counts, AlphaModeIgnored, Child(material, "alphaMode")?.GetString() is "BLEND" or "MASK");
        Count(counts, DoubleSidedIgnored, Child(material, "doubleSided")?.ValueKind == JsonValueKind.True);
        Count(counts, UnlitIgnored, unlit);
        Count(counts, NormalScaleIgnored, Number(Child(material, "normalTexture"), "scale", 1, $"{where}.normalTexture") != 1);
        Count(counts, TextureTransformIgnored, textures.Any(texture => Child(Child(texture.Info, "extensions"), TextureTransformExtension) is not null));
        Count(counts, TextureUvSetIgnored, textures.Count(texture => Number(texture.Info, "texCoord", 0, texture.Path) > 0) > 0);
        Count(counts, EmissiveStrengthIgnored, Number(Child(extensions, EmissiveStrengthExtension), "emissiveStrength", 1, $"{where}.extensions.{EmissiveStrengthExtension}") != 1);
        Count(counts, MaterialExtensionIgnored, extensions?.EnumerateObject().Any(extension => extension.Name is not (UnlitExtension or EmissiveStrengthExtension)) == true);
        (float WrapS, float WrapT, float Filter)[] modes = [.. samplers.Select(sampler => (
            Number(file.Item("samplers", sampler), "wrapS", RepeatWrap, $"samplers[{sampler}]"),
            Number(file.Item("samplers", sampler), "wrapT", RepeatWrap, $"samplers[{sampler}]"),
            Number(file.Item("samplers", sampler), "magFilter", 0, $"samplers[{sampler}]")))];
        Count(counts, SamplerWrapModeLost, modes.Any(mode => mode.WrapS != RepeatWrap || mode.WrapT != RepeatWrap));
        Count(counts, SamplerFilterIgnored, modes.Any(mode => mode.Filter == NearestFilter));
    }

    private static void Count(Dictionary<string, int> counts, string id, bool found)
    {
        if (found)
            counts[id]++;
    }

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out JsonElement child) ? child : null;

    // Compared in single precision, as Assimp hands the engine a float.
    private static float Number(JsonElement? parent, string name, float fallback, string where) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Number } number ? (float)Narrowable(number, $"{where}.{name}") : fallback;

    private static double Narrowable(JsonElement number, string where)
    {
        double value = number.GetDouble();
        float narrowed = (float)value;
        if (float.IsFinite(narrowed))
            return value;
        throw new InvalidDataException($"{where} is {number.GetRawText()}, which does not fit a 32-bit float.");
    }

    // Texture references at any depth under keys ending in "Texture", so material extensions count too.
    private static IEnumerable<(string Path, JsonElement Info)> TextureInfos(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.Name.EndsWith("Texture", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("index", out _))
                yield return ($"{path}.{property.Name}", property.Value);
            foreach ((string, JsonElement) nested in TextureInfos(property.Value, $"{path}.{property.Name}"))
                yield return nested;
        }
    }

    private static void CheckMesh(GltfFile file, int meshIndex, NeutralBones neutral, ImportCheckOptions options, Dictionary<string, int> counts, Dictionary<string, List<string>> names)
    {
        JsonElement mesh = file.Item("meshes", meshIndex);
        foreach (JsonElement primitive in mesh.GetProperty("primitives").EnumerateArray())
        {
            JsonElement attributes = primitive.GetProperty("attributes");
            int vertices = file.AccessorCount(attributes.GetProperty("POSITION").GetInt32());
            if (options.ImportVertexColours && attributes.TryGetProperty("COLOR_0", out _))
                counts[VertexColoursLinearisedTwice] += vertices;
            counts[NeutralBoneVertices] += NeutralBoneWeightedVertices(file, neutral.JointsOf(meshIndex), attributes);
        }
        if (mesh.TryGetProperty("weights", out JsonElement weights))
            counts[MorphTargetWeightsIgnored] += weights.EnumerateArray()
                .Select((weight, at) => Narrowable(weight, $"meshes[{meshIndex}].weights[{at}]"))
                .Count(weight => weight != 0);

        GltfMeshConversion conversion = GltfToMesh.Convert(file, new GltfMeshOptions { MeshIndex = meshIndex, AllowedLosses = GltfToMesh.LossNames });
        counts[BoneInfluencesOver4] += conversion.Losses.FirstOrDefault(loss => loss.Name == GltfToMesh.BoneInfluencesOver4)?.Count ?? 0;
        string meshLabel = Label(mesh, meshIndex);
        foreach (BlendShape shape in conversion.Mesh.BlendShapes)
        {
            if (options.ReportsStrip(LargestDelta(conversion.Mesh, shape), meshLabel, shape.Name))
                Name(counts, names, EmptyBlendshapeStripped, $"{meshLabel}/{shape.Name}");
        }
        counts[UnnamedBlendshape] += conversion.Mesh.BlendShapes.Count(shape => shape.Name.Length == 0);
        // The conversion renames duplicates as the import does, so a changed name was a duplicate in the file.
        string[] fileNames = GltfToMesh.TargetNames(mesh);
        counts[DuplicateBlendshapeName] += conversion.Mesh.BlendShapes
            .Where((shape, index) => shape.Name != (index < fileNames.Length ? fileNames[index] : "")).Count();
    }

    private static int NeutralBoneWeightedVertices(GltfFile file, IReadOnlySet<int> neutral, JsonElement attributes)
    {
        if (!SkinningAttributes.All(name => attributes.TryGetProperty(name, out _)) || neutral.Count == 0)
            return 0;
        uint[] joints = file.ReadUnsigned(attributes.GetProperty("JOINTS_0").GetInt32());
        float[] weights = file.ReadFloats(attributes.GetProperty("WEIGHTS_0").GetInt32());
        int vertices = joints.Length / SlotCount, found = 0;
        for (int vertex = 0; vertex < vertices; vertex++)
            if (Enumerable.Range(0, SlotCount).Any(slot => neutral.Contains((int)joints[vertex * SlotCount + slot]) && weights[vertex * SlotCount + slot] > 0f))
                found++;
        return found;
    }

    // neutral_bone's joint indices in the skins that place each mesh (docs/formats/gltf.md).
    private sealed class NeutralBones
    {
        private readonly GltfFile file;
        private readonly Dictionary<int, List<int>> skinsOfMesh = [];
        private readonly Dictionary<int, HashSet<int>> jointsOfMesh = [];
        private readonly Dictionary<int, int[]> jointsOfSkin = [];

        public NeutralBones(GltfFile file, SortedSet<int> imported)
        {
            this.file = file;
            foreach (int index in imported)
            {
                JsonElement node = file.Item("nodes", index);
                if (Child(node, "mesh") is not { } mesh || Child(node, "skin") is not { } skin)
                    continue;
                if (!skinsOfMesh.TryGetValue(mesh.GetInt32(), out List<int>? skins))
                    skinsOfMesh[mesh.GetInt32()] = skins = [];
                skins.Add(skin.GetInt32());
            }
        }

        public HashSet<int> JointsOf(int meshIndex)
        {
            if (jointsOfMesh.TryGetValue(meshIndex, out HashSet<int>? found))
                return found;
            found = [];
            foreach (int skin in skinsOfMesh.GetValueOrDefault(meshIndex) ?? [])
                found.UnionWith(NamedJoints(skin));
            jointsOfMesh[meshIndex] = found;
            return found;
        }

        private int[] NamedJoints(int skin)
        {
            if (jointsOfSkin.TryGetValue(skin, out int[]? named))
                return named;
            JsonElement[] joints = [.. file.Item("skins", skin).GetProperty("joints").EnumerateArray()];
            named = [.. Enumerable.Range(0, joints.Length).Where(joint =>
                file.Item("nodes", joints[joint].GetInt32()).TryGetProperty("name", out JsonElement name) && name.GetString() == NeutralBoneName)];
            jointsOfSkin[skin] = named;
            return named;
        }
    }

    // The largest delta MeshX.StripEmptyBlendshapes measures on import deltas (docs/formats/gltf.md).
    internal static float LargestDelta(Mesh mesh, BlendShape shape)
    {
        float largest = 0f;
        foreach (BlendShapeFrame frame in shape.Frames)
        {
            Float3[] positions = frame.DensePositions(mesh.VertexCount);
            Float3[]? normals = shape.HasNormals ? frame.DenseNormals(mesh.VertexCount) : null;
            for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
            {
                Float3 basePosition = mesh.Positions[vertex];
                largest = Larger(largest, LargestComponent(Subtract(Add(basePosition, positions[vertex]), basePosition)));
                if (normals is not null && mesh.Normals is not null)
                {
                    Float3 baseNormal = mesh.Normals[vertex];
                    largest = Larger(largest, LargestComponent(Subtract(Normalized(Add(baseNormal, normals[vertex])), Normalized(baseNormal))));
                }
            }
        }
        return largest;
    }

    // A NaN never reaches the engine's threshold, so it never becomes the largest.
    private static float Larger(float largest, float value) => value > largest ? value : largest;

    // MathX.Max of three values, whose answer for a NaN depends on which axis holds it.
    private static float LargestComponent(Float3 delta)
    {
        float x = MathF.Abs(delta.X), y = MathF.Abs(delta.Y), z = MathF.Abs(delta.Z);
        return y > x ? (y > z ? y : z) : (x > z ? x : z);
    }

    private static Float3 Add(Float3 left, Float3 right) => new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);

    private static Float3 Subtract(Float3 left, Float3 right) => new(left.X - right.X, left.Y - right.Y, left.Z - right.Z);

    // float3.Normalized: zero stays zero, anything else is scaled by 1 / sqrt(x*x + y*y + z*z).
    private static Float3 Normalized(Float3 value)
    {
        if (value == default)
            return value;
        float scale = 1f / MathF.Sqrt(value.X * value.X + value.Y * value.Y + value.Z * value.Z);
        return new Float3(value.X * scale, value.Y * scale, value.Z * scale);
    }
}
