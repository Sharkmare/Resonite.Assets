using System.Text.Json;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.ImportChecks;

// The import settings a check is made against, where one decides whether a defect shows. A loss that follows only from a
// setting the user chose is not a finding.
public sealed class ImportCheckOptions
{
    // Off, as in the PBS preset (ModelImportSettings.PBS); only with it on are vertex colours linearised twice.
    public bool ImportVertexColours { get; init; }

    // Findings a client no longer has, because a mod there fixes them; each must be a known finding id.
    public IReadOnlyCollection<string> FixedFindings { get; init; } = [];
}

public sealed record ImportFinding(string Id, int Count);

public sealed record ImportCheckReport(IReadOnlyList<ImportFinding> Findings)
{
    public bool ImportsAtAll => !Findings.Any(finding => GltfImportCheck.Blocking.Contains(finding.Id) || BlendImportCheck.FindingIds.Contains(finding.Id));
}

// What Resonite's model import does to a glTF or glb file, found from the file alone. Every finding is described,
// with its engine source and who is responsible, in catalog/import_findings.json.
public static class GltfImportCheck
{
    public const string NegativeTexcoord = "negative-texcoord";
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

    public static IReadOnlyList<string> FindingIds { get; } =
    [
        NegativeTexcoord, SkinWithoutInverseBindMatrices, BoneInfluencesOver4, EmptyBlendshapeStripped, DuplicateBlendshapeName,
        MorphTargetWeightsIgnored, VertexColoursLinearisedTwice, NeutralBoneVertices,
        AccessorWithoutBufferView, MetallicRoughnessFactorsIgnored, MetallicRoughnessTextureMisread, OcclusionTextureIgnored,
        AlphaModeIgnored, DoubleSidedIgnored, UnlitIgnored, NormalScaleIgnored, TextureTransformIgnored, TextureUvSetIgnored,
        EmissiveStrengthIgnored, MaterialExtensionIgnored, SamplerWrapModeLost, SamplerFilterIgnored,
    ];

    public static IReadOnlySet<string> Blocking { get; } = new HashSet<string> { NegativeTexcoord, SkinWithoutInverseBindMatrices, AccessorWithoutBufferView };

    // MeshX.IsValidBlendshapeValue: a blendshape survives when some delta component reaches this, in mesh units.
    private const float BlendshapeKeepThreshold = 0.001f;

    // The joint Blender's glTF exporter adds at the armature root for vertices with no usable weight.
    private const string NeutralBoneName = "neutral_bone";

    private const int SlotCount = 4;

    // PBS_Metallic.OnAwake sets Metallic 0 and Smoothness 0.25, and the engine's PBS material mapper never changes them.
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
        string[] unknown = [.. options.FixedFindings.Where(id => !FindingIds.Contains(id))];
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown finding ids: {string.Join(", ", unknown)}.", nameof(options));

        var counts = FindingIds.ToDictionary(id => id, _ => 0);
        counts[NegativeTexcoord] = Enumerable.Range(0, file.Count("materials")).Sum(index => NegativeTexcoords(file.Item("materials", index)));
        counts[SkinWithoutInverseBindMatrices] = Enumerable.Range(0, file.Count("skins"))
            .Count(index => !file.Item("skins", index).TryGetProperty("inverseBindMatrices", out _));
        counts[AccessorWithoutBufferView] = PrimitiveAccessors(file)
            .Count(index => file.Item("accessors", index) is var accessor && !accessor.TryGetProperty("bufferView", out _) && !accessor.TryGetProperty("sparse", out _));
        for (int mesh = 0; mesh < file.Count("meshes"); mesh++)
            CheckMesh(file, mesh, options, counts);
        foreach (int material in UsedMaterials(file))
            CheckMaterial(file, file.Item("materials", material), counts);

        ImportFinding[] findings = [.. FindingIds
            .Where(id => counts[id] > 0 && !options.FixedFindings.Contains(id))
            .Select(id => new ImportFinding(id, counts[id]))];
        return new ImportCheckReport(findings);
    }

    // Each accessor a mesh primitive reads: its attributes, its indices and its morph targets.
    private static SortedSet<int> PrimitiveAccessors(GltfFile file)
    {
        var accessors = new SortedSet<int>();
        for (int mesh = 0; mesh < file.Count("meshes"); mesh++)
        {
            foreach (JsonElement primitive in file.Item("meshes", mesh).GetProperty("primitives").EnumerateArray())
            {
                accessors.UnionWith(primitive.GetProperty("attributes").EnumerateObject().Select(attribute => attribute.Value.GetInt32()));
                if (primitive.TryGetProperty("indices", out JsonElement indices))
                    accessors.Add(indices.GetInt32());
                if (primitive.TryGetProperty("targets", out JsonElement targets))
                    foreach (JsonElement target in targets.EnumerateArray())
                        accessors.UnionWith(target.EnumerateObject().Select(attribute => attribute.Value.GetInt32()));
            }
        }
        return accessors;
    }

    // Every texture reference in a material, its extensions included, is an object holding "index"; one with a
    // negative texCoord makes Assimp refuse the file.
    private static int NegativeTexcoords(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Sum(property =>
            property.Name == "texCoord" && property.Value.ValueKind == JsonValueKind.Number && property.Value.GetDouble() < 0
                ? 1
                : NegativeTexcoords(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Sum(NegativeTexcoords),
        _ => 0,
    };

    // The engine imports a material only when a mesh uses it (ModelImporter.ImportMaterial per mesh MaterialIndex).
    private static SortedSet<int> UsedMaterials(GltfFile file)
    {
        var materials = new SortedSet<int>();
        for (int mesh = 0; mesh < file.Count("meshes"); mesh++)
            foreach (JsonElement primitive in file.Item("meshes", mesh).GetProperty("primitives").EnumerateArray())
                if (primitive.TryGetProperty("material", out JsonElement material))
                    materials.Add(material.GetInt32());
        return materials;
    }

    // What ModelImportSettings.PBS, the import dialog's default material, does with a glTF material: it reads the base
    // and emissive colours and maps the texture slots by type, and reads nothing else Assimp hands it.
    private static void CheckMaterial(GltfFile file, JsonElement material, Dictionary<string, int> counts)
    {
        JsonElement? pbr = Child(material, "pbrMetallicRoughness");
        JsonElement? extensions = Child(material, "extensions");
        bool unlit = extensions is { } present && present.TryGetProperty(UnlitExtension, out _);
        JsonElement[] textures = [.. TextureInfos(material)];
        int[] samplers = [.. textures
            .Select(texture => file.Item("textures", texture.GetProperty("index").GetInt32()))
            .Where(texture => texture.TryGetProperty("sampler", out _))
            .Select(texture => texture.GetProperty("sampler").GetInt32())];

        Count(counts, MetallicRoughnessFactorsIgnored, !unlit
            && (Number(pbr, "metallicFactor", 1) != EngineMetallic || Number(pbr, "roughnessFactor", 1) != EngineRoughness));
        Count(counts, MetallicRoughnessTextureMisread, Child(pbr, "metallicRoughnessTexture") is not null);
        Count(counts, OcclusionTextureIgnored, Child(material, "occlusionTexture") is not null);
        Count(counts, AlphaModeIgnored, Child(material, "alphaMode")?.GetString() is "BLEND" or "MASK");
        Count(counts, DoubleSidedIgnored, Child(material, "doubleSided")?.ValueKind == JsonValueKind.True);
        Count(counts, UnlitIgnored, unlit);
        Count(counts, NormalScaleIgnored, Number(Child(material, "normalTexture"), "scale", 1) != 1);
        Count(counts, TextureTransformIgnored, textures.Any(texture => Child(Child(texture, "extensions"), TextureTransformExtension) is not null));
        Count(counts, TextureUvSetIgnored, textures.Any(texture => Number(texture, "texCoord", 0) > 0));
        Count(counts, EmissiveStrengthIgnored, Number(Child(extensions, EmissiveStrengthExtension), "emissiveStrength", 1) != 1);
        Count(counts, MaterialExtensionIgnored, extensions?.EnumerateObject().Any(extension => extension.Name is not (UnlitExtension or EmissiveStrengthExtension)) == true);
        Count(counts, SamplerWrapModeLost, samplers.Any(sampler =>
            Number(file.Item("samplers", sampler), "wrapS", RepeatWrap) != RepeatWrap || Number(file.Item("samplers", sampler), "wrapT", RepeatWrap) != RepeatWrap));
        Count(counts, SamplerFilterIgnored, samplers.Any(sampler => Number(file.Item("samplers", sampler), "magFilter", 0) == NearestFilter));
    }

    private static void Count(Dictionary<string, int> counts, string id, bool found)
    {
        if (found)
            counts[id]++;
    }

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out JsonElement child) ? child : null;

    // Compared in single precision, as Assimp hands the engine a float.
    private static float Number(JsonElement? parent, string name, float fallback) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Number } number ? (float)number.GetDouble() : fallback;

    // Every texture reference in a material: an object under a key ending in "Texture" that holds an index, at any depth,
    // so the textures of material extensions count too.
    private static IEnumerable<JsonElement> TextureInfos(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.Name.EndsWith("Texture", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("index", out _))
                yield return property.Value;
            foreach (JsonElement nested in TextureInfos(property.Value))
                yield return nested;
        }
    }

    private static void CheckMesh(GltfFile file, int meshIndex, ImportCheckOptions options, Dictionary<string, int> counts)
    {
        JsonElement mesh = file.Item("meshes", meshIndex);
        foreach (JsonElement primitive in mesh.GetProperty("primitives").EnumerateArray())
        {
            JsonElement attributes = primitive.GetProperty("attributes");
            int vertices = file.AccessorCount(attributes.GetProperty("POSITION").GetInt32());
            if (options.ImportVertexColours && attributes.TryGetProperty("COLOR_0", out _))
                counts[VertexColoursLinearisedTwice] += vertices;
            counts[NeutralBoneVertices] += NeutralBoneWeightedVertices(file, primitive, attributes);
        }
        if (mesh.TryGetProperty("weights", out JsonElement weights))
            counts[MorphTargetWeightsIgnored] += weights.EnumerateArray().Count(weight => weight.GetDouble() != 0);

        GltfMeshConversion conversion = GltfToMesh.Convert(file, new GltfMeshOptions { MeshIndex = meshIndex, AllowedLosses = GltfToMesh.LossNames });
        counts[BoneInfluencesOver4] += conversion.Losses.FirstOrDefault(loss => loss.Name == GltfToMesh.BoneInfluencesOver4)?.Count ?? 0;
        counts[EmptyBlendshapeStripped] += conversion.Mesh.BlendShapes.Count(shape => !SurvivesStrip(conversion.Mesh, shape));
        counts[DuplicateBlendshapeName] += conversion.Mesh.BlendShapes.Count - conversion.Mesh.BlendShapes.Select(shape => shape.Name).Distinct(StringComparer.Ordinal).Count();
    }

    private static int NeutralBoneWeightedVertices(GltfFile file, JsonElement primitive, JsonElement attributes)
    {
        if (!SkinningAttributes.All(name => attributes.TryGetProperty(name, out _)) || NeutralJoint(file) is not int neutral)
            return 0;
        uint[] joints = file.ReadUnsigned(attributes.GetProperty("JOINTS_0").GetInt32());
        float[] weights = file.ReadFloats(attributes.GetProperty("WEIGHTS_0").GetInt32());
        int vertices = joints.Length / SlotCount, found = 0;
        for (int vertex = 0; vertex < vertices; vertex++)
            if (Enumerable.Range(0, SlotCount).Any(slot => joints[vertex * SlotCount + slot] == neutral && weights[vertex * SlotCount + slot] > 0f))
                found++;
        return found;
    }

    // The joint index of the node named neutral_bone in the first skin that lists it.
    private static int? NeutralJoint(GltfFile file)
    {
        for (int skin = 0; skin < file.Count("skins"); skin++)
        {
            JsonElement[] joints = [.. file.Item("skins", skin).GetProperty("joints").EnumerateArray()];
            for (int joint = 0; joint < joints.Length; joint++)
                if (file.Item("nodes", joints[joint].GetInt32()).TryGetProperty("name", out JsonElement name) && name.GetString() == NeutralBoneName)
                    return joint;
        }
        return null;
    }

    // MeshX.StripEmptyBlendshapes on the deltas ModelImporter.ImportMesh computes: Assimp stores each morphed position
    // and normal as base plus delta; the importer subtracts the base position, and takes the difference of the two
    // normals each normalized. Assimp drops TANGENT targets, so tangents never keep a shape.
    private static bool SurvivesStrip(Mesh mesh, BlendShape shape)
    {
        foreach (BlendShapeFrame frame in shape.Frames)
        {
            Float3[] positions = frame.DensePositions(mesh.VertexCount);
            Float3[]? normals = shape.HasNormals ? frame.DenseNormals(mesh.VertexCount) : null;
            for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
            {
                Float3 basePosition = mesh.Positions[vertex];
                if (Reaches(Subtract(Add(basePosition, positions[vertex]), basePosition)))
                    return true;
                if (normals is not null && mesh.Normals is not null)
                {
                    Float3 baseNormal = mesh.Normals[vertex];
                    if (Reaches(Subtract(Normalized(Add(baseNormal, normals[vertex])), Normalized(baseNormal))))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool Reaches(Float3 delta) =>
        MathF.Max(MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Y)), MathF.Abs(delta.Z)) >= BlendshapeKeepThreshold;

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
