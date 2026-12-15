using Resonite.Assets.ImportChecks;
#if ENGINE
using Assimp;
#endif

namespace Resonite.Assets.EngineTests;

// The engine's .blend route on the fixtures in fixtures/blend: Assimp's own .blend reader, which the engine uses when it
// finds no Blender, and Blender's export with the engine's script, whose glb the engine then imports.
public class BlendEngineTests
{
    private static string Blend(string name) => Fixtures.PathOf($"blend/{name}.blend");

#if ENGINE
    [Theory]
    [InlineData("textured_triangle", "BLENDER magic bytes are missing"), InlineData("shape_keys", "BLENDER magic bytes are missing"),
     InlineData("uncompressed_triangle", "Expected TYPE field")]
    public void AssimpRefusesTheFilesBlenderWrites(string name, string reason)
    {
        using var context = new AssimpContext { Scale = 1f };
        AssimpException refusal = Assert.Throws<AssimpException>(() => context.ImportFile(Blend(name), GltfEngineTests.ImporterFlags));
        Assert.Contains(reason, refusal.Message);
    }
#endif

#if ENGINE && BLENDER
    private static readonly string Blender = BlenderLocator.Find(new BlendCheckOptions().ClientDirectory)!;

    [Theory]
    // Blender's default material: roughness 0.5, and backface culling off, which exports as doubleSided.
    [InlineData("textured_triangle", "metallic-roughness-factors-ignored,double-sided-ignored")]
    [InlineData("textured_without_uv", "metallic-roughness-factors-ignored,double-sided-ignored")]
    [InlineData("shape_keys", "empty-blendshape-stripped")]
    [InlineData("rigid_shape_key", "accessor-without-buffer-view")]
    [InlineData("not_a_blend", "blend-export-failed")]
    public void TheCheckReportsWhatTheEnginesExportGives(string name, string findings)
    {
        BlendImportReport report = BlendImportCheck.Check(Blend(name));
        Assert.Equal(Blender, report.Blender);
        Assert.Equal(findings.Split(','), report.Report.Findings.Select(found => found.Id));
    }

    private static T WithExport<T>(string name, Func<string, T> use)
    {
        string folder = Directory.CreateTempSubdirectory("resonite-assets-export-").FullName;
        try
        {
            string glb = Path.Combine(folder, $"{name}.glb");
            Assert.Equal(0, BlendImportCheck.ExportToGlb(Blender, Blend(name), glb, TimeSpan.FromMinutes(5)));
            return use(glb);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheEngineImportsTheExportAndStripsTheFaintShape()
    {
        string[] names = WithExport("shape_keys", glb =>
        {
            using var context = new AssimpContext { Scale = 1f };
            Scene scene = context.ImportFile(glb, GltfEngineTests.ImporterFlags);
            GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
            var meshx = GltfEngineTests.ImportMesh([.. Enumerable.Range(0, scene.MeshCount)], scene);
            meshx.StripEmptyBlendshapes();
            return Enumerable.Range(0, meshx.BlendShapeCount).Select(index => meshx.GetBlendShape(index).Name).ToArray();
        });
        Assert.Equal(["Clear"], names);
    }

    [Fact]
    public void TheEngineRefusesTheExportOfARigidShapeKey()
    {
        string message = WithExport("rigid_shape_key", glb =>
        {
            using var context = new AssimpContext { Scale = 1f };
            return Assert.Throws<AssimpException>(() => context.ImportFile(glb, GltfEngineTests.ImporterFlags)).Message;
        });
        Assert.Contains("data is null", message);
    }
#else
    [Fact(Skip = "No Blender where the engine looks for one, or no Resonite install; the export tests need both.")]
    public void Blender_export() { }
#endif
}
