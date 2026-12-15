#if ENGINE
using System.Reflection;
using System.Reflection.Emit;
using Assimp;

namespace Resonite.Assets.EngineTests;

// The material findings in two halves. Each fixture imported through the engine's Assimp shows what reaches the engine's
// material mapper; the mapper's own IL shows which of it the engine reads.
public class MaterialEngineTests
{
    private const string AssimpNamespace = "Assimp";

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    private static Material MaterialOf(string name, int primitive = 0)
    {
        using var context = new AssimpContext { Scale = 1f };
        Scene scene = context.ImportFile(Fixtures.PathOf($"import_checks/{name}.glb"), GltfEngineTests.ImporterFlags);
        return scene.Materials[scene.Meshes[primitive].MaterialIndex];
    }

    // A texture with no source gives the mapper no base colour slot, so the material imports without its map.
    [Fact]
    public void ATextureWithoutAnImageReachesTheMapperAsNoTexture() =>
        Assert.DoesNotContain(Slots(MaterialOf("texture_without_image")), slot => slot.TextureType is TextureType.Diffuse or TextureType.BaseColor && slot.FilePath is { Length: > 0 });

    // The control: the same material with its image keeps the slot, so the test above can fail.
    [Fact]
    public void ATextureWithAnImageReachesTheMapper() =>
        Assert.Contains(Slots(MaterialOf("expected_materials")), slot => slot.TextureType is TextureType.Diffuse or TextureType.BaseColor && slot.FilePath is { Length: > 0 });

    private static MaterialProperty Property(Material material, string key) =>
        material.GetAllProperties().Single(property => property.Name == key);

    private static TextureSlot[] Slots(Material material) =>
        [.. material.GetAllMaterialTextures().Where(slot => !string.IsNullOrEmpty(slot.FilePath))];

    [Fact]
    public void TheDefaultFactorsReachTheMapperAsOne()
    {
        Material material = MaterialOf("default_pbr_factors");
        Assert.Equal(1f, Property(material, "$mat.metallicFactor").GetFloatValue());
        Assert.Equal(1f, Property(material, "$mat.roughnessFactor").GetFloatValue());
    }

    [Fact]
    public void AMetallicRoughnessTextureArrivesAsMetalnessAndRoughnessOfOneImage()
    {
        TextureSlot[] slots = Slots(MaterialOf("metallic_roughness_texture"));
        string metalness = Assert.Single(slots, slot => slot.TextureType == TextureType.Metalness).FilePath;
        Assert.Equal(metalness, Assert.Single(slots, slot => slot.TextureType == TextureType.Roughness).FilePath);
    }

    [Fact]
    public void AnOcclusionTextureArrivesAsALightmap()
    {
        TextureSlot[] slots = Slots(MaterialOf("occlusion_texture"));
        Assert.Contains(slots, slot => slot.TextureType == TextureType.Lightmap);
        Assert.DoesNotContain(slots, slot => slot.TextureType is TextureType.Ambient or TextureType.AmbientOcclusion);
    }

    [Fact]
    public void TheAlphaModesReachTheMapper() => Assert.Equal(
        ["BLEND", "MASK", "OPAQUE"],
        Enumerable.Range(0, 3).Select(primitive => Property(MaterialOf("alpha_modes", primitive), "$mat.gltf.alphaMode").GetStringValue()));

    [Fact]
    public void DoubleSidedReachesTheMapper() => Assert.Equal([1], Property(MaterialOf("double_sided"), "$mat.twosided").RawData);

    [Fact]
    public void UnlitReachesTheMapper() => Assert.Equal([1], Property(MaterialOf("unlit"), "$mat.gltf.unlit").RawData);

    [Fact]
    public void TheNormalScaleReachesTheMapper() => Assert.Equal(0.5f,
        MaterialOf("normal_scale").GetAllProperties().Single(property => property.Name == "$tex.scale" && property.TextureType == TextureType.Normals).GetFloatValue());

    [Fact]
    public void TheTextureTransformReachesTheMapper() =>
        Assert.Contains(MaterialOf("texture_transform").GetAllProperties(), property => property.Name == "$tex.uvtrafo");

    [Fact]
    public void TheSecondUvSetReachesTheMapper() =>
        Assert.Equal(1, Assert.Single(Slots(MaterialOf("second_uv_set")), slot => slot.TextureType == TextureType.Diffuse).UVIndex);

    [Fact]
    public void TheEmissiveStrengthReachesTheMapper() => Assert.Equal(5f, Property(MaterialOf("emissive_strength"), "$mat.emissiveIntensity").GetFloatValue());

    [Fact]
    public void TheNearestFilterReachesTheMapper() => Assert.Contains(
        MaterialOf("sampler_filter").GetAllProperties(), property => property.Name == "$tex.mappingfiltermag" && BitConverter.ToInt32(property.RawData) == 9728);

    // The fixture's sampler clamps U and mirrors V; the shipped Assimp writes no wrap mode for a texture with a sampler.
    [Fact]
    public void TheSamplerWrapModesAreLostBeforeTheEngine()
    {
        TextureSlot slot = Assert.Single(Slots(MaterialOf("sampler_wrap_mode")), slot => slot.TextureType == TextureType.Diffuse);
        Assert.Equal((TextureWrapMode.Wrap, TextureWrapMode.Wrap), (slot.WrapModeU, slot.WrapModeV));
    }

    // Every Assimp member the import dialog's default material path touches: ModelImporter.ImportMaterial, which turns
    // texture slots into texture providers, and the delegates of ModelImportSettings.PBS. Nothing reads twosided,
    // opacity, the glTF alpha mode, the factors, the transform, the UV set or the filter. When an engine update starts
    // reading one of them, this fails and the matching finding has to be looked at again.
    [Fact]
    public void TheMaterialPathReadsOnlyTheseAssimpMembers()
    {
        Type importer = EngineLibraries.FrooxEngine.GetType("FrooxEngine.ModelImporter")!;
        Type settings = EngineLibraries.FrooxEngine.GetType("FrooxEngine.ModelImportSettings")!;
        MethodBase[] methods =
        [
            .. MethodsOf(importer, "ImportMaterial"),
            .. MethodsOf(settings, "<PBS>"),
        ];
        Assert.NotEmpty(methods);
        string[] members = [.. methods
            .SelectMany(MembersUsed)
            .Where(member => member.DeclaringType?.Namespace == AssimpNamespace)
            .Select(member => $"{member.DeclaringType!.Name}.{member.Name}")
            .Distinct()
            .Order(StringComparer.Ordinal)];
        Assert.Equal(
        [
            "Material.GetAllMaterialTextures", "Material.get_ColorDiffuse", "Material.get_ColorEmissive", "Material.get_HasColorDiffuse",
            "Material.get_HasColorEmissive", "Material.get_Name", "Scene.get_Materials", "TextureSlot.FilePath", "TextureSlot.Flags",
            "TextureSlot.TextureType", "TextureSlot.WrapModeU", "TextureSlot.WrapModeV",
        ], members);
    }

    // The methods of a type and of its compiler-made nested types (closures, iterators, async state machines) whose own
    // name or whose nested type's name holds the given text.
    private static IEnumerable<MethodBase> MethodsOf(Type type, string nameText)
    {
        const BindingFlags Everything = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MethodInfo method in type.GetMethods(Everything).Where(method => method.Name.Contains(nameText, StringComparison.Ordinal)))
            yield return method;
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            bool whole = nested.Name.Contains(nameText, StringComparison.Ordinal);
            foreach (MethodBase method in whole ? nested.GetMethods(Everything) : MethodsOf(nested, nameText))
                yield return method;
            if (whole)
                foreach (Type inner in nested.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    foreach (MethodInfo method in inner.GetMethods(Everything))
                        yield return method;
        }
    }

    // Walks the method's IL by the operand size of each opcode and resolves every method, field and token operand.
    internal static IEnumerable<MemberInfo> MembersUsed(MethodBase method)
    {
        byte[] il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        Type[] typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : [];
        Type[] methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : [];
        var members = new List<MemberInfo>();
        int position = 0;
        while (position < il.Length)
        {
            short value = il[position++];
            if (value == 0xFE)
                value = (short)(0xFE00 | il[position++]);
            OpCode code = OpCodesByValue[value];
            if (code.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok)
                members.Add(method.Module.ResolveMember(BitConverter.ToInt32(il, position), typeArguments, methodArguments)!);
            position += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, position),
                _ => 4,
            };
        }
        return members;
    }
}
#endif
