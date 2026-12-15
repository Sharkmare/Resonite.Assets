using System.Text.Json;
using Resonite.Assets.ImportChecks;

namespace Resonite.Assets.Cli;

// resonite-assets check: what Resonite's model import does to a glTF, glb or .blend file, written as a JSON report.
internal static class ModelCheck
{
    // The check ran and the engine would refuse the file or crash on it.
    public const int Refused = 3;

    private sealed record Options(bool ImportVertexColours, IReadOnlyList<string> FixedFindings, string? Blender);

    // Arguments are checked before the model is opened, so a bad one exits 2 even when the model is missing.
    public static int Run(string model, string[] arguments, TextWriter output)
    {
        bool isBlend = IsBlend(model);
        Options options = Parse(arguments, isBlend);
        var import = new ImportCheckOptions
        {
            ImportVertexColours = options.ImportVertexColours,
            FixedFindings = [.. options.FixedFindings.Where(id => isBlend || GltfImportCheck.FindingIds.Contains(id))],
        };
        ImportCheckReport report;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            if (isBlend)
            {
                BlendImportReport blendReport = BlendImportCheck.Check(model, new BlendCheckOptions { Import = import, Blender = options.Blender });
                report = blendReport.Report;
                writer.WriteBoolean("imports", report.ImportsAtAll);
                writer.WriteString("blender", blendReport.Blender);
                if (blendReport.ExportExitCode is int exitCode)
                    writer.WriteNumber("export_exit_code", exitCode);
                else
                    writer.WriteNull("export_exit_code");
            }
            else
            {
                report = GltfImportCheck.Check(model, import);
                writer.WriteBoolean("imports", report.ImportsAtAll);
            }
            writer.WriteStartObject("findings");
            foreach (ImportFinding finding in report.Findings)
                writer.WriteNumber(finding.Id, finding.Count);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        output.WriteLine(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        return report.ImportsAtAll ? CommandLine.Succeeded : Refused;
    }

    private static bool IsBlend(string model) => Path.GetExtension(model).ToLowerInvariant() switch
    {
        ".glb" or ".gltf" => false,
        ".blend" => true,
        var extension => throw new UsageException($"check reads .glb, .gltf and .blend files, not {extension}."),
    };

    private static Options Parse(string[] arguments, bool isBlend)
    {
        bool importVertexColours = false;
        var fixedFindings = new List<string>();
        string? blender = null;
        for (int index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--import-vertex-colours":
                    importVertexColours = true;
                    break;
                case "--fixed" when index + 1 < arguments.Length:
                    fixedFindings.AddRange(arguments[++index].Split(',', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "--blender" when index + 1 < arguments.Length:
                    if (!isBlend)
                        throw new UsageException("--blender is for .blend files.");
                    blender = arguments[++index];
                    break;
                default:
                    throw new UsageException($"Unknown options: {string.Join(' ', arguments[index..])}");
            }
        }
        string[] unknown = [.. fixedFindings.Where(id => !BlendImportCheck.AllFindingIds.Contains(id))];
        if (unknown.Length > 0)
            throw new UsageException($"Unknown finding ids: {string.Join(", ", unknown)}.");
        return new Options(importVertexColours, fixedFindings, blender);
    }
}
