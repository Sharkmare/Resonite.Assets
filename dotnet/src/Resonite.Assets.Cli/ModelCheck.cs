using System.Text.Json;
using Resonite.Assets.ImportChecks;

namespace Resonite.Assets.Cli;

// resonite-assets check: a JSON report of what Resonite's model import does to a model file.
internal static class ModelCheck
{
    // The check ran and the engine would refuse the file or crash on it.
    public const int Refused = 3;

    // The check ran and reported a finding the caller named with --fail-on.
    public const int Flagged = 4;

    private sealed record Options(ImportCheckOptions Import, string? Blender, IReadOnlyList<string> FailOn);

    private enum ModelKind
    {
        Gltf,
        Fbx,
        Blend,
    }

    // Arguments are checked before the model is opened, so a bad one exits 2 even when the model is missing.
    public static int Run(string model, string[] arguments, TextWriter output)
    {
        ModelKind kind = KindOf(model);
        Options options = Parse(arguments, kind);
        ImportCheckOptions import = options.Import with
        {
            FixedFindings = [.. options.Import.FixedFindings.Where(id => kind switch
            {
                ModelKind.Gltf => GltfImportCheck.FindingIds.Contains(id),
                ModelKind.Fbx => FbxImportCheck.CheckFindingIds.Contains(id),
                _ => true,
            })],
        };
        ImportCheckReport report;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            if (kind == ModelKind.Blend)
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
                report = kind == ModelKind.Fbx ? FbxImportCheck.Check(model, import) : GltfImportCheck.Check(model, import);
                writer.WriteBoolean("imports", report.ImportsAtAll);
            }
            writer.WriteStartObject("findings");
            foreach (ImportFinding finding in report.Findings)
                writer.WriteNumber(finding.Id, finding.Count);
            writer.WriteEndObject();
            if (report.Findings.Any(finding => finding.Names.Count > 0))
            {
                writer.WriteStartObject("names");
                foreach (ImportFinding finding in report.Findings.Where(finding => finding.Names.Count > 0))
                {
                    writer.WriteStartArray(finding.Id);
                    foreach (string name in finding.Names)
                        writer.WriteStringValue(name);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        output.WriteLine(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        if (!report.ImportsAtAll)
            return Refused;
        return report.Findings.Any(finding => options.FailOn.Contains(finding.Id)) ? Flagged : CommandLine.Succeeded;
    }

    private static ModelKind KindOf(string model) => Path.GetExtension(model).ToLowerInvariant() switch
    {
        ".glb" or ".gltf" => ModelKind.Gltf,
        ".fbx" => ModelKind.Fbx,
        ".blend" => ModelKind.Blend,
        var extension => throw new UsageException($"check reads .glb, .gltf, .fbx and .blend files, not {extension}."),
    };

    private static Options Parse(string[] arguments, ModelKind kind)
    {
        bool importVertexColours = false;
        var fixedFindings = new List<string>();
        var failOn = new List<string>();
        var acceptedStrips = new List<string>();
        float acceptStripsBelow = 0f;
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedMaterials = new Dictionary<string, IReadOnlyCollection<string>>();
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
                case "--fail-on" when index + 1 < arguments.Length:
                    failOn.AddRange(arguments[++index].Split(',', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "--accept-strip" when index + 1 < arguments.Length:
                    acceptedStrips.Add(arguments[++index]);
                    break;
                case "--accept-strips-below" when index + 1 < arguments.Length:
                    acceptStripsBelow = Distance(arguments[++index]);
                    break;
                case "--expect-materials" when index + 1 < arguments.Length:
                    if (kind == ModelKind.Fbx)
                        throw new UsageException("--expect-materials is for glTF and .blend files; the FBX check reads no materials.");
                    expectedMaterials = ExpectedMaterials(arguments[++index]);
                    break;
                case "--blender" when index + 1 < arguments.Length:
                    if (kind != ModelKind.Blend)
                        throw new UsageException("--blender is for .blend files.");
                    blender = arguments[++index];
                    break;
                default:
                    throw new UsageException($"Unknown options: {string.Join(' ', arguments[index..])}");
            }
        }
        string[] unknown = [.. fixedFindings.Concat(failOn).Where(id => !BlendImportCheck.AllFindingIds.Contains(id)).Distinct()];
        if (unknown.Length > 0)
            throw new UsageException($"Unknown finding ids: {string.Join(", ", unknown)}.");
        var import = new ImportCheckOptions
        {
            ImportVertexColours = importVertexColours,
            FixedFindings = fixedFindings,
            AcceptedStrips = acceptedStrips,
            AcceptStripsBelow = acceptStripsBelow,
            ExpectedMaterials = expectedMaterials,
        };
        return new Options(import, blender, failOn);
    }

    private static float Distance(string text) =>
        float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float distance) && float.IsFinite(distance) && distance >= 0f
            ? distance
            : throw new UsageException($"--accept-strips-below takes a distance in mesh units, zero or more, not '{text}'.");

    private static IReadOnlyDictionary<string, IReadOnlyCollection<string>> ExpectedMaterials(string path)
    {
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expected;
        try
        {
            expected = ImportCheckOptions.ReadExpectedMaterials(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new UsageException($"--expect-materials: {error.Message}");
        }
        string[] unknown = [.. expected.Values.SelectMany(slots => slots).Where(slot => !GltfImportCheck.TextureSlots.Contains(slot)).Distinct()];
        if (unknown.Length > 0)
            throw new UsageException($"Unknown texture slots: {string.Join(", ", unknown)}; known are {string.Join(", ", GltfImportCheck.TextureSlots)}.");
        return expected;
    }
}
