using System.Diagnostics;
using System.Text;

namespace Resonite.Assets.ImportChecks;

// Finds Blender where Elements.Assets.BlenderInterface does: Tools\Blender\blender.exe in the folder the client runs
// from, then the first "Blender Foundation\*\blender.exe" in directory order under each search location, then
// blender.exe directly in a location whose name says Blender. Directory order is the file system's, not sorted, so
// with several versions installed the engine takes whichever the file system lists first.
public static class BlenderLocator
{
    public static IReadOnlyList<string> EngineSearchLocations { get; } =
        [@"C:\Program Files", @"C:\Program Files (x86)", @"C:\Program Files (x86)\Steam\steamapps\common\Blender"];

    private const string Executable = "blender.exe";
    private const string FoundationFolder = "blender foundation";

    public static string? Find(string clientDirectory, IReadOnlyList<string>? searchLocations = null)
    {
        string local = Path.Combine(clientDirectory, "Tools", "Blender", Executable);
        if (File.Exists(local))
            return local;
        foreach (string location in searchLocations ?? EngineSearchLocations)
        {
            if (!Directory.Exists(location))
                continue;
            if (location.IndexOf("blender", StringComparison.OrdinalIgnoreCase) < 0)
            {
                foreach (string foundation in Directory.GetDirectories(location))
                {
                    if (!Path.GetFileName(foundation).ToLowerInvariant().Contains(FoundationFolder))
                        continue;
                    foreach (string version in Directory.GetDirectories(foundation))
                    {
                        string candidate = Path.Combine(version, Executable);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
            }
            string direct = Path.Combine(location, Executable);
            if (File.Exists(direct))
                return direct;
        }
        return null;
    }
}

public sealed class BlendCheckOptions
{
    public ImportCheckOptions Import { get; init; } = new();

    // The Blender to export with. Left out, it is found the way the engine finds it.
    public string? Blender { get; init; }

    // The folder the client runs from, whose Tools\Blender the engine looks in first.
    public string ClientDirectory { get; init; } = Environment.GetEnvironmentVariable("RESONITE_DIR")
        ?? @"C:\Program Files (x86)\Steam\steamapps\common\Resonite";

    public IReadOnlyList<string>? SearchLocations { get; init; }

    // The engine waits for Blender without a limit; a check gives up after this and throws.
    public TimeSpan ExportTimeout { get; init; } = TimeSpan.FromMinutes(10);
}

public sealed record BlendImportReport(string? Blender, int? ExportExitCode, ImportCheckReport Report);

// What Resonite's model import does to a .blend: with Blender found, the engine exports the file to glb with Blender's
// default settings and imports that; with none found, or no glb written, it hands the .blend to Assimp, whose
// deprecated .blend reader refuses the files current Blender writes.
public static class BlendImportCheck
{
    public const string BlendWithoutBlender = "blend-without-blender";
    public const string BlendExportFailed = "blend-export-failed";

    public static IReadOnlyList<string> FindingIds { get; } = [BlendWithoutBlender, BlendExportFailed];

    public static IReadOnlyList<string> AllFindingIds { get; } = [.. FindingIds, .. GltfImportCheck.FindingIds];

    public static BlendImportReport Check(string blendPath, BlendCheckOptions? options = null)
    {
        options ??= new BlendCheckOptions();
        if (!File.Exists(blendPath))
            throw new FileNotFoundException("No such .blend file.", blendPath);
        string[] unknown = [.. options.Import.FixedFindings.Where(id => !AllFindingIds.Contains(id))];
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown finding ids: {string.Join(", ", unknown)}.", nameof(options));
        var gltfOptions = new ImportCheckOptions
        {
            ImportVertexColours = options.Import.ImportVertexColours,
            FixedFindings = [.. options.Import.FixedFindings.Where(GltfImportCheck.FindingIds.Contains)],
        };

        string? blender = options.Blender ?? BlenderLocator.Find(options.ClientDirectory, options.SearchLocations);
        if (blender is null)
            return new BlendImportReport(null, null, Only(BlendWithoutBlender, options.Import));

        string folder = Directory.CreateTempSubdirectory("resonite-assets-blend-").FullName;
        try
        {
            string glb = Path.Combine(folder, "export.glb");
            int exitCode = ExportToGlb(blender, blendPath, glb, options.ExportTimeout);
            ImportCheckReport report = File.Exists(glb) ? GltfImportCheck.Check(glb, gltfOptions) : Only(BlendExportFailed, options.Import);
            return new BlendImportReport(blender, exitCode, report);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static ImportCheckReport Only(string id, ImportCheckOptions options) =>
        new(options.FixedFindings.Contains(id) ? [] : [new ImportFinding(id, 1)]);

    // BlenderInterface.ExportToGLTF: the output path with every slash made a doubled backslash and every character
    // above U+007F written as \uXXXX, in a two-line script run with --disable-autoexec, the file, --background and
    // --python. The engine does not look at the exit code.
    public static string ExportScript(string output)
    {
        string escaped = output.Replace("/", "\\").Replace("\\", "\\\\");
        var text = new StringBuilder();
        foreach (char character in escaped)
            text.Append(character > '\u007f' ? $"\\u{(int)character:x4}" : character.ToString());
        return "import bpy\nbpy.ops.export_scene.gltf(filepath=u\"" + text + "\")";
    }

    // Runs the engine's export of one .blend to glb and returns Blender's exit code; the glb exists only if it worked.
    public static int ExportToGlb(string blender, string blendPath, string glbPath, TimeSpan timeout)
    {
        string input = Path.GetFullPath(blendPath), output = Path.GetFullPath(glbPath);
        string script = Path.ChangeExtension(output, ".export.py");
        File.WriteAllText(script, ExportScript(output));
        try
        {
            return RunBlender(blender, input, script, timeout);
        }
        finally
        {
            File.Delete(script);
        }
    }

    private static int RunBlender(string blender, string input, string script, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(blender)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in new[] { "--disable-autoexec", input, "--background", "--python", script })
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {blender}.");
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Blender did not finish exporting {input} within {timeout}.");
        }
        Task.WaitAll(standardOutput, standardError);
        return process.ExitCode;
    }
}
