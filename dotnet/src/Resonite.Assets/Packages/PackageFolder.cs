using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.DataTrees;

namespace Resonite.Assets.Packages;

public static class PackageFolder
{
    public const string MainTreeFile = "R-Main.tree.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n" };

    public static void Extract(ResonitePackage package, string folder)
    {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        bool existed = Directory.Exists(target);
        // Inside an existing target, so the staged files are on its volume.
        string stagingParent = existed ? target : Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(stagingParent);
        string staging = Path.Combine(stagingParent, $".extract-{Guid.NewGuid():N}");
        try
        {
            ExtractInto(package, staging);
            if (existed)
                MoveFiles(staging, target);
            else
                Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void MoveFiles(string source, string target)
    {
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string moved = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.Move(file, moved, overwrite: true);
        }
    }

    private static void ExtractInto(ResonitePackage package, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (string recordId in package.RecordIds)
            WriteJson(Path.Combine(folder, recordId + PackageLayout.RecordExtension), package.ReadRecord(recordId));
        foreach (string signature in package.AssetSignatures)
            WriteFile(Path.Combine(folder, PackageLayout.AssetsFolder, signature), package.ReadAsset(signature));
        foreach (string signature in package.MetadataSignatures)
        {
            var (kind, metadata) = package.ReadMetadata(signature)!.Value;
            WriteJson(Path.Combine(folder, PackageLayout.MetadataFolder, $"{signature}.{kind}"), metadata);
        }
        foreach (string signature in package.VariantSignatures)
        {
            foreach (string identifier in package.VariantsOf(signature))
                WriteFile(Path.Combine(folder, PackageLayout.VariantsFolder, signature, identifier), package.ReadVariant(signature, identifier));
        }
        if (package.RecordIds.Contains(PackageLayout.MainRecordId))
        {
            using FileStream json = File.Create(Path.Combine(folder, MainTreeFile));
            DataTreeJson.Write(json, package.ReadMainTree());
        }
    }

    public static void Pack(string folder, Stream output)
    {
        JsonObject mainRecord = ReadJson(Path.Combine(folder, PackageLayout.MainRecordId + PackageLayout.RecordExtension));
        string? oldMainSignature = mainRecord["assetUri"]?.GetValue<string>() is { } url ? PackageLayout.SignatureFromUrl(url) : null;
        string treePath = Path.Combine(folder, MainTreeFile);

        using var writer = new ResonitePackageWriter(output);
        foreach (string assetPath in AssetsInPackOrder(folder, mainRecord))
        {
            string signature = Path.GetFileName(assetPath);
            if (signature == oldMainSignature)
                continue;
            byte[] bytes = File.ReadAllBytes(assetPath);
            if (PackageLayout.Signature(bytes) != signature)
                throw new InvalidDataException($"Asset {signature} was changed: its bytes hash to {PackageLayout.Signature(bytes)}.");
            writer.WriteAsset(bytes);
        }
        foreach (string metadataPath in FilesIn(folder, PackageLayout.MetadataFolder))
            writer.WriteMetadata(Path.GetFileNameWithoutExtension(metadataPath), Path.GetExtension(metadataPath).TrimStart('.'), ReadJson(metadataPath));
        foreach (string signatureFolder in FoldersIn(folder, PackageLayout.VariantsFolder))
        {
            foreach (string variantPath in Directory.GetFiles(signatureFolder).Order(StringComparer.Ordinal))
                writer.WriteVariant(Path.GetFileName(signatureFolder), Path.GetFileName(variantPath), File.ReadAllBytes(variantPath));
        }
        foreach (string recordPath in Directory.GetFiles(folder, "*" + PackageLayout.RecordExtension).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileNameWithoutExtension(recordPath) != PackageLayout.MainRecordId)
                writer.WriteRecord(ReadJson(recordPath));
        }

        if (File.Exists(treePath))
            writer.WriteMainObject((DataTreeDictionary)DataTreeJson.Read(treePath), mainRecord);
        else if (oldMainSignature is not null)
            writer.WriteMainAsset(File.ReadAllBytes(Path.Combine(folder, PackageLayout.AssetsFolder, oldMainSignature)), mainRecord);
        else
            throw new InvalidDataException($"The folder has neither {MainTreeFile} nor a main asset named by the main record.");
    }

    private static IEnumerable<string> AssetsInPackOrder(string folder, JsonObject mainRecord)
    {
        string assetsFolder = Path.Combine(folder, PackageLayout.AssetsFolder);
        var listed = (mainRecord["assetManifest"]?.AsArray() ?? [])
            .Select(entry => entry?["hash"]?.GetValue<string>())
            .OfType<string>()
            .Where(signature => File.Exists(Path.Combine(assetsFolder, signature)))
            .ToList();
        var listedSet = listed.ToHashSet(StringComparer.Ordinal);
        var unlisted = FilesIn(folder, PackageLayout.AssetsFolder).Select(Path.GetFileName).OfType<string>().Where(name => !listedSet.Contains(name));
        return listed.Concat(unlisted).Select(signature => Path.Combine(assetsFolder, signature));
    }

    private static IEnumerable<string> FilesIn(string folder, string child)
    {
        string path = Path.Combine(folder, child);
        return Directory.Exists(path) ? Directory.GetFiles(path).Order(StringComparer.Ordinal) : [];
    }

    private static IEnumerable<string> FoldersIn(string folder, string child)
    {
        string path = Path.Combine(folder, child);
        return Directory.Exists(path) ? Directory.GetDirectories(path).Order(StringComparer.Ordinal) : [];
    }

    private static JsonObject ReadJson(string path)
        => JsonInput.ParseNode(File.ReadAllBytes(path))?.AsObject() ?? throw new InvalidDataException($"{path} is not a JSON object.");

    private static void WriteJson(string path, JsonNode node)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, node.ToJsonString(Indented));
    }

    private static void WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
