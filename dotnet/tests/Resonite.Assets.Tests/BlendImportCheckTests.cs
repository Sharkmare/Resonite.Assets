using Resonite.Assets.ImportChecks;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public sealed class BlendImportCheckTests : IDisposable
{
    private readonly string scratch = Directory.CreateTempSubdirectory("resonite-assets-locator-").FullName;

    public void Dispose() => Directory.Delete(scratch, recursive: true);

    private static string Blend(string name) => Path.Combine(FixtureFiles.Root, "blend", $"{name}.blend");

    private string FakeExecutable(params string[] folders)
    {
        string folder = Path.Combine([scratch, .. folders]);
        Directory.CreateDirectory(folder);
        string executable = Path.Combine(folder, "blender.exe");
        File.WriteAllBytes(executable, []);
        return executable;
    }

    private BlendCheckOptions NoBlenderAnywhere(ImportCheckOptions? import = null) =>
        new() { ClientDirectory = Path.Combine(scratch, "client"), SearchLocations = [], Import = import ?? new ImportCheckOptions() };

    [Fact]
    public void TheClientsOwnToolsFolderComesFirst()
    {
        string tools = FakeExecutable("client", "Tools", "Blender");
        FakeExecutable("programs", "Blender Foundation", "Blender 4.4");
        Assert.Equal(tools, BlenderLocator.Find(Path.Combine(scratch, "client"), [Path.Combine(scratch, "programs")]));
    }

    [Fact]
    public void AFoundationFolderIsSearchedOneLevelDown()
    {
        string installed = FakeExecutable("programs", "Blender Foundation", "Blender 4.4");
        Assert.Equal(installed, BlenderLocator.Find(Path.Combine(scratch, "client"), [Path.Combine(scratch, "programs")]));
    }

    [Fact]
    public void ALocationNamedForBlenderIsUsedDirectly()
    {
        string steam = FakeExecutable("steam", "Blender");
        Assert.Equal(steam, BlenderLocator.Find(Path.Combine(scratch, "client"), [Path.Combine(scratch, "missing"), Path.Combine(scratch, "steam", "Blender")]));
    }

    // The engine tests the whole path, so a location anywhere under a folder that says Blender skips the foundation search.
    [Fact]
    public void ALocationWhosePathSaysBlenderIsNotSearchedForAFoundation()
    {
        FakeExecutable("Blender Tools", "programs", "Blender Foundation", "Blender 4.4");
        Assert.Null(BlenderLocator.Find(Path.Combine(scratch, "client"), [Path.Combine(scratch, "Blender Tools", "programs")]));
    }

    [Fact]
    public void AnExecutableOutsideAFoundationFolderIsNotFound()
    {
        FakeExecutable("programs", "Tools", "Blender 4.4");
        Assert.Null(BlenderLocator.Find(Path.Combine(scratch, "client"), [Path.Combine(scratch, "programs")]));
    }

    [Fact]
    public void WithoutBlenderTheFileIsRefused()
    {
        BlendImportReport report = BlendImportCheck.Check(Blend("textured_triangle"), NoBlenderAnywhere());
        Assert.Null(report.Blender);
        Assert.Equal([(BlendImportCheck.BlendWithoutBlender, 1)], report.Report.Findings.Select(finding => (finding.Id, finding.Count)));
        Assert.False(report.Report.ImportsAtAll);
    }

    [Fact]
    public void AFixedBlendFindingIsNotReported()
    {
        var options = NoBlenderAnywhere(new ImportCheckOptions { FixedFindings = [BlendImportCheck.BlendWithoutBlender] });
        Assert.Empty(BlendImportCheck.Check(Blend("textured_triangle"), options).Report.Findings);
    }

    [Fact]
    public void AnUnknownFixedFindingIsRefused() =>
        Assert.Throws<ArgumentException>(() => BlendImportCheck.Check(Blend("textured_triangle"), NoBlenderAnywhere(new ImportCheckOptions { FixedFindings = ["no-such-finding"] })));

    // dotnet stands in for a Blender that runs and writes nothing.
    [Fact]
    public void AnExportThatWritesNothingIsReported()
    {
        var options = new BlendCheckOptions { Blender = "dotnet" };
        BlendImportReport report = BlendImportCheck.Check(Blend("textured_triangle"), options);
        Assert.NotEqual(0, report.ExportExitCode);
        Assert.Equal([(BlendImportCheck.BlendExportFailed, 1)], report.Report.Findings.Select(finding => (finding.Id, finding.Count)));
    }

    [Fact]
    public void TheExportScriptIsTheEnginesTwoLines() => Assert.Equal(
        "import bpy\nbpy.ops.export_scene.gltf(filepath=u\"C:\\\\Temp\\\\Gef\\u00e4\\u00df\\\\model.glb\")",
        BlendImportCheck.ExportScript("C:/Temp\\Gef\u00e4\u00df/model.glb"));
}
