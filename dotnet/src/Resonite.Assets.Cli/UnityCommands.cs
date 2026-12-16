using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Unity;

namespace Resonite.Assets.Cli;

/// <summary>The `unity` subcommands: the Unity readers as JSON on stdout.</summary>
internal static class UnityCommands
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n" };

    public static int Run(string[] arguments, TextWriter output)
    {
        switch (arguments)
        {
            case ["package", var package]:
                Write(output, UnityJson.Package(UnityPackage.Read(package, UnityPackageAssetBytes.None)));
                return CommandLine.Succeeded;
            case ["documents", var file]:
                Write(output, UnityJson.Documents(UnityFile.Read(file)));
                return CommandLine.Succeeded;
            case ["meta", var file]:
                Write(output, UnityJson.Node(UnityFile.ReadMeta(File.ReadAllBytes(file), Path.GetFileName(file))));
                return CommandLine.Succeeded;
            case ["material", var file]:
                Write(output, UnityJson.Material(UnityMaterial.ReadFile(file)));
                return CommandLine.Succeeded;
            case ["texture-importer", var file]:
                Write(output, UnityJson.TextureImporter(UnityTextureImporter.ReadFile(file)));
                return CommandLine.Succeeded;
            case ["mesh", var file]:
                Write(output, UnityJson.Mesh(UnityMesh.ReadFile(file)));
                return CommandLine.Succeeded;
            case ["meshes-each", var list]:
                return MeshesEach(list, output);
            case ["human-description", var file]:
                Write(output, UnityJson.HumanDescription(UnityHumanDescription.ReadFile(file)));
                return CommandLine.Succeeded;
            case ["human-descriptions-each", var list]:
                return HumanDescriptionsEach(list, output);
            case ["documents-each", var list]:
                return DocumentsEach(list, output);
            case ["texture-importers-each", var list]:
                return TextureImportersEach(list, output);
            case ["materials-each", var list]:
                return MaterialsEach(list, output);
            default:
                throw new UsageException("unity takes: package <file.unitypackage> | documents <file> | meta <file.meta> | material <file.mat> | texture-importer <file.meta> | human-description <file.meta> | mesh <file.asset> | documents-each <list file> | materials-each <list file> | texture-importers-each <list file> | human-descriptions-each <list file> | meshes-each <list file>");
        }
    }

    /// <summary>Writes one JSON line per listed file, succeeding once all were tried so a corpus compares per file.</summary>
    private static int DocumentsEach(string list, TextWriter output)
    {
        foreach (string path in File.ReadLines(list).Where(line => line.Length > 0))
        {
            JsonObject line = new() { ["file"] = path };
            try
            {
                bool meta = path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
                line[meta ? "meta" : "documents"] = meta
                    ? UnityJson.Node(UnityFile.ReadMeta(File.ReadAllBytes(path), Path.GetFileName(path)))
                    : UnityJson.Documents(UnityFile.Read(path));
            }
            catch (InvalidDataException error)
            {
                line["refused"] = error.Message;
            }
            output.WriteLine(line.ToJsonString());
        }
        return CommandLine.Succeeded;
    }

    /// <summary>One JSON line per listed file: its Material, or why it was refused.</summary>
    private static int MaterialsEach(string list, TextWriter output)
    {
        foreach (string path in File.ReadLines(list).Where(line => line.Length > 0))
        {
            JsonObject line = new() { ["file"] = path };
            try
            {
                line["material"] = UnityJson.Material(UnityMaterial.ReadFile(path));
            }
            catch (InvalidDataException error)
            {
                line["refused"] = error.Message;
            }
            output.WriteLine(line.ToJsonString());
        }
        return CommandLine.Succeeded;
    }

    /// <summary>One JSON line per listed .meta: its TextureImporter, or why it was refused.</summary>
    private static int TextureImportersEach(string list, TextWriter output)
    {
        foreach (string path in File.ReadLines(list).Where(line => line.Length > 0))
        {
            JsonObject line = new() { ["file"] = path };
            try
            {
                line["texture_importer"] = UnityJson.TextureImporter(UnityTextureImporter.ReadFile(path));
            }
            catch (InvalidDataException error)
            {
                line["refused"] = error.Message;
            }
            output.WriteLine(line.ToJsonString());
        }
        return CommandLine.Succeeded;
    }

    /// <summary>One JSON line per listed file: its Mesh, or why it was refused.</summary>
    private static int MeshesEach(string list, TextWriter output)
    {
        foreach (string path in File.ReadLines(list).Where(line => line.Length > 0))
        {
            JsonObject line = new() { ["file"] = path };
            try
            {
                line["mesh"] = UnityJson.Mesh(UnityMesh.ReadFile(path));
            }
            catch (InvalidDataException error)
            {
                line["refused"] = error.Message;
            }
            output.WriteLine(line.ToJsonString());
        }
        return CommandLine.Succeeded;
    }

    /// <summary>One JSON line per listed .meta: its humanDescription, or why it was refused.</summary>
    private static int HumanDescriptionsEach(string list, TextWriter output)
    {
        foreach (string path in File.ReadLines(list).Where(line => line.Length > 0))
        {
            JsonObject line = new() { ["file"] = path };
            try
            {
                line["human_description"] = UnityJson.HumanDescription(UnityHumanDescription.ReadFile(path));
            }
            catch (InvalidDataException error)
            {
                line["refused"] = error.Message;
            }
            output.WriteLine(line.ToJsonString());
        }
        return CommandLine.Succeeded;
    }

    private static void Write(TextWriter output, JsonNode node) => output.WriteLine(node.ToJsonString(Indented));
}
