#if ENGINE
using System.Reflection;
using Resonite.Assets.Compression;
using Resonite.Assets.Gltf;
using EngineMeshX = Elements.Assets.MeshX;
using OurMeshX = Resonite.Assets.Meshes.MeshXFormat;

namespace Resonite.Assets.EngineTests;

// The package route: a glTF converted to MeshX by this library and loaded by the engine's own MeshX code, as a package's
// mesh asset is, so Assimp and ModelImporter never run. Each test is the proof the catalog's package entry names.
public class PackageRouteEngineTests
{
    // The engine strips blendshapes only where a model is imported, where a StaticMesh or SkinnedMeshRenderer inspector
    // button asks for it, and where a renderer is split. A caller anywhere else could be on the path that loads a package's mesh.
    private static readonly string[] StripCallers =
        ["FrooxEngine.ModelImporter", "FrooxEngine.StaticMesh", "FrooxEngine.SkinnedMeshRenderer", "FrooxEngine.MeshRenderer"];

    // Without a colour profile the converter's default is what is loaded.
    private static EngineMeshX Loaded(string fixture, Meshes.ColorProfile? colourProfile = null)
    {
        var options = new GltfMeshOptions { AllowedLosses = GltfToMesh.LossNames };
        if (colourProfile is Meshes.ColorProfile profile)
            options = new GltfMeshOptions { AllowedLosses = GltfToMesh.LossNames, VertexColourProfile = profile };
        GltfMeshConversion conversion = GltfToMesh.Convert(Fixtures.PathOf($"import_checks/{fixture}.glb"), options);
        string path = Path.Combine(Path.GetTempPath(), $"package_route_{fixture}_{Environment.ProcessId}.meshx");
        File.WriteAllBytes(path, OurMeshX.ToArray(conversion.Mesh, AssetEncoding.Plain));
        try
        {
            return new EngineMeshX(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string[] BlendshapeNames(EngineMeshX mesh) =>
        [.. Enumerable.Range(0, mesh.BlendShapeCount).Select(index => mesh.GetBlendShape(index).Name)];

    [Fact]
    public void AFaintBlendshapeSurvivesTheMeshLoad() => Assert.Equal(["Faint", "Edge"], BlendshapeNames(Loaded("faint_blendshape")));

    [Fact]
    public void OnlyImportSplitAndInspectorButtonsStripBlendshapes()
    {
        MethodInfo strip = typeof(EngineMeshX).GetMethod(nameof(EngineMeshX.StripEmptyBlendshapes))!;
        var callers = new SortedSet<string>();
        foreach (Assembly assembly in new[] { EngineLibraries.FrooxEngine, typeof(EngineMeshX).Assembly })
            foreach (Type type in assembly.GetTypes())
                foreach (MethodBase method in DeclaredMethods(type))
                    if (MaterialEngineTests.MembersUsed(method).Contains(strip))
                        callers.Add(TopLevel(type).FullName!);
        Assert.Equal(StripCallers.Order(StringComparer.Ordinal), callers);
    }

    // The engine's MeshX refuses two shapes of one name, so the converter renames the later one as the importer does.
    [Fact]
    public void DuplicateBlendshapeNamesArriveRenamedAsTheImportRenamesThem() =>
        Assert.Equal(["Smile", "Smile_"], BlendshapeNames(Loaded("duplicate_blendshape_names")));

    [Fact]
    public void AnUnnamedBlendshapeStaysUnnamed() => Assert.Equal(["Open", ""], BlendshapeNames(Loaded("unnamed_blendshape")));

    [Fact]
    public void AMorphTargetWithoutABufferViewLoads() => Assert.Equal(["Raise"], BlendshapeNames(Loaded("morph_normals_without_buffer_view")));

    [Fact]
    public void ASkinWithoutInverseBindMatricesLoadsWithIdentityBindPoses()
    {
        EngineMeshX mesh = Loaded("skin_without_inverse_bind_matrices");
        Assert.True(mesh.BoneCount > 0);
        Assert.All(Enumerable.Range(0, mesh.BoneCount), index => Assert.Equal(Elements.Core.float4x4.Identity, mesh.GetBone(index).BindPose));
    }

    // What the renderer is given: FrooxEngine.Mesh uploads with target profile Linear, and MeshBufferGenerator.FillColors
    // converts each colour from the mesh's profile with ConvertProfile.
    private static Elements.Core.color[] RenderedColours(EngineMeshX mesh) =>
        [.. mesh.RawColors.Take(mesh.VertexCount).Select(colour => Elements.Core.ColorProfileHelper.ConvertProfile(in colour, mesh.Profile, Renderite.Shared.ColorProfile.Linear))];

    private static Elements.Core.color[] FileColours()
    {
        using GltfFile file = GltfFile.Read(Fixtures.PathOf("import_checks/vertex_colours.glb"));
        Values.Color[] colours = GltfToMesh.Convert(file, new GltfMeshOptions { AllowedLosses = GltfToMesh.LossNames }).Mesh.Colors!;
        return [.. colours.Select(colour => new Elements.Core.color(colour.R, colour.G, colour.B, colour.A))];
    }

    [Fact]
    public void VertexColoursReachTheRendererAsTheFileHoldsThem()
    {
        EngineMeshX mesh = Loaded("vertex_colours");
        Assert.Equal(Renderite.Shared.ColorProfile.Linear, mesh.Profile);
        Assert.Equal(FileColours(), RenderedColours(mesh));
    }

    // The override gives what ModelImporter.ImportMesh stores, the file's value read as sRGB and linearised.
    [Fact]
    public void TheSrgbOptionGivesTheImportsDoubleConversion()
    {
        EngineMeshX mesh = Loaded("vertex_colours", Meshes.ColorProfile.sRGB);
        Elements.Core.color[] imported = [.. FileColours().Select(colour => new Elements.Core.colorX(colour.r, colour.g, colour.b, colour.a).LinearColor)];
        Assert.Equal(imported, RenderedColours(mesh));
        Assert.NotEqual(FileColours(), imported);
    }

    [Fact]
    public void AMeshWhoseMaterialNamesANegativeTexCoordLoads() => Assert.True(Loaded("negative_texcoord").VertexCount > 0);

    private static IEnumerable<MethodBase> DeclaredMethods(Type type)
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        return type.GetMethods(Declared).Where(method => !method.IsAbstract).Cast<MethodBase>().Concat(type.GetConstructors(Declared));
    }

    private static Type TopLevel(Type type) => type.DeclaringType is null ? type : TopLevel(type.DeclaringType);
}
#endif
