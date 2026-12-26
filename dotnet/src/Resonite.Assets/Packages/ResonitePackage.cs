using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Resonite.Assets.DataTrees;

namespace Resonite.Assets.Packages;

public static class PackageLayout
{
    public const string AssetScheme = "packdb";
    public const string MainRecordId = "R-Main";
    public const string AssetsFolder = "Assets";
    public const string VariantsFolder = "Variants";
    public const string MetadataFolder = "Metadata";
    public const string RecordExtension = ".record";

    public static IReadOnlyList<string> MetadataKinds { get; } = ["bitmap", "cubemap", "volume", "mesh", "shader", "gaussianSplat"];

    public static string AssetUrl(string signature) => $"{AssetScheme}:///{signature}";

    // RecordPackage.GetAssetSignature: the first path segment without its extension.
    public static string? SignatureFromUrl(string url)
    {
        string prefix = AssetScheme + ":///";
        if (!url.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"'{url}' is not a package asset url.");
        string tail = url[prefix.Length..];
        return tail.Length == 0 ? null : Path.GetFileNameWithoutExtension(tail.Split('/')[0]);
    }

    // SkyFrost AssetUtil.GenerateHashSignature: lower-case hex SHA-256 of the bytes.
    public static string Signature(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

public sealed class ResonitePackage : IDisposable
{
    private readonly ZipArchive _archive;
    private readonly Dictionary<string, ZipArchiveEntry> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZipArchiveEntry> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Kind, ZipArchiveEntry Entry)> _metadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, ZipArchiveEntry>> _variants = new(StringComparer.Ordinal);

    private ResonitePackage(ZipArchive archive)
    {
        _archive = archive;
        foreach (ZipArchiveEntry entry in archive.Entries)
            Index(entry);
    }

    public static ResonitePackage Open(string path) => Open(File.OpenRead(path));

    public static ResonitePackage Open(Stream stream) => new(new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false));

    public IReadOnlyCollection<string> RecordIds => _records.Keys;
    public IReadOnlyCollection<string> AssetSignatures => _assets.Keys;
    public IReadOnlyCollection<string> MetadataSignatures => _metadata.Keys;
    public IReadOnlyCollection<string> VariantSignatures => _variants.Keys;

    public JsonObject ReadRecord(string recordId = PackageLayout.MainRecordId)
    {
        if (!_records.TryGetValue(recordId, out ZipArchiveEntry? entry))
            throw new KeyNotFoundException($"The package has no {recordId}{PackageLayout.RecordExtension}.");
        return JsonInput.ParseNode(ReadAll(entry))?.AsObject() ?? throw new InvalidDataException($"{recordId} is not a JSON object.");
    }

    public string MainAssetSignature()
    {
        string url = ReadRecord()["assetUri"]?.GetValue<string>() ?? throw new InvalidDataException("The main record has no assetUri.");
        return PackageLayout.SignatureFromUrl(url) ?? throw new InvalidDataException("The main record's assetUri names no asset.");
    }

    public DataTreeDictionary ReadMainTree()
    {
        using var asset = new MemoryStream(ReadAsset(MainAssetSignature()), writable: false);
        return DataTreeFile.Read(asset);
    }

    public bool HasAsset(string signature) => _assets.ContainsKey(signature);

    public byte[] ReadAsset(string signature)
    {
        if (!_assets.TryGetValue(signature, out ZipArchiveEntry? entry))
            throw new KeyNotFoundException($"The package has no asset {signature}.");
        return ReadAll(entry);
    }

    public (string Kind, JsonObject Metadata)? ReadMetadata(string signature)
    {
        if (!_metadata.TryGetValue(signature, out var found))
            return null;
        return (found.Kind, JsonInput.ParseNode(ReadAll(found.Entry))!.AsObject());
    }

    public IEnumerable<string> VariantsOf(string signature)
        => _variants.TryGetValue(signature, out var variants) ? variants.Keys : [];

    public byte[] ReadVariant(string signature, string identifier) => ReadAll(_variants[signature][identifier]);

    public void Dispose() => _archive.Dispose();

    // Follows RecordPackage.Decode, which matches folders case-insensitively and ignores anything else.
    private void Index(ZipArchiveEntry entry)
    {
        string name = entry.FullName;
        if (name.EndsWith('/'))
            return;
        if (name.EndsWith(PackageLayout.RecordExtension, StringComparison.OrdinalIgnoreCase))
        {
            _records[Path.GetFileNameWithoutExtension(name)] = entry;
            return;
        }
        string[] parts = name.Split('/');
        if (parts.Length == 2 && parts[0].Equals(PackageLayout.AssetsFolder, StringComparison.OrdinalIgnoreCase))
            _assets[Path.GetFileNameWithoutExtension(parts[1])] = entry;
        else if (parts.Length == 3 && parts[0].Equals(PackageLayout.VariantsFolder, StringComparison.OrdinalIgnoreCase))
            (_variants.TryGetValue(parts[1], out var variants) ? variants : _variants[parts[1]] = new(StringComparer.Ordinal))[parts[2]] = entry;
        else if (parts.Length == 2 && parts[0].Equals(PackageLayout.MetadataFolder, StringComparison.OrdinalIgnoreCase))
            _metadata[Path.GetFileNameWithoutExtension(parts[1])] = (Path.GetExtension(parts[1]).TrimStart('.'), entry);
    }

    private static byte[] ReadAll(ZipArchiveEntry entry)
    {
        long declared = entry.Length;
        if (declared >= Array.MaxLength)
            throw new InvalidDataException($"Entry {entry.FullName} declares {declared} bytes, more than one buffer holds.");
        string refusal = $"Entry {entry.FullName} does not hold the {declared} bytes the central directory says.";
        // ZipArchive cuts a deflated entry at its declared length, so one byte more is asked for to see an overrun.
        UncompressedSize(entry) = declared + 1;
        try
        {
            using Stream stream = entry.Open();
            // The declared length is untrusted, so the buffer grows past this as it decodes.
            using var buffer = new MemoryStream((int)Math.Min(declared, 1 << 22));
            var chunk = new byte[1 << 16];
            for (int count; buffer.Length <= declared && (count = stream.Read(chunk)) > 0;)
                buffer.Write(chunk, 0, count);
            return buffer.Length == declared ? buffer.ToArray() : throw new InvalidDataException(refusal);
        }
        catch (InvalidDataException error) when (error.Message != refusal)
        {
            throw new InvalidDataException($"{refusal} {error.Message}", error);
        }
        finally
        {
            UncompressedSize(entry) = declared;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_uncompressedSize")]
    private static extern ref long UncompressedSize(ZipArchiveEntry entry);
}

// Writes a package as FrooxEngine.PackageCreator does, with assets stored and the rest deflated.
public sealed class ResonitePackageWriter : IDisposable
{
    private readonly ZipArchive _archive;
    private readonly HashSet<string> _assets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _metadata = new(StringComparer.Ordinal);
    private readonly HashSet<string> _records = new(StringComparer.Ordinal);
    private readonly List<(string Signature, long Bytes)> _manifest = [];

    private readonly Stream? _ownedOutput;

    public ResonitePackageWriter(Stream output) => _archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

    private ResonitePackageWriter(FileStream output) : this((Stream)output) => _ownedOutput = output;

    public static ResonitePackageWriter Create(string path) => new(File.Create(path));

    public IReadOnlyList<(string Signature, long Bytes)> AssetManifest => _manifest;

    public string WriteAsset(ReadOnlySpan<byte> bytes)
    {
        string signature = PackageLayout.Signature(bytes);
        if (_assets.Add(signature))
        {
            WriteEntry($"{PackageLayout.AssetsFolder}/{signature}", bytes, CompressionLevel.NoCompression);
            _manifest.Add((signature, bytes.Length));
        }
        return signature;
    }

    public void WriteMetadata(string signature, string kind, JsonObject metadata)
    {
        if (!PackageLayout.MetadataKinds.Contains(kind))
            throw new ArgumentException($"'{kind}' is not a metadata kind.", nameof(kind));
        if (!_metadata.Add(signature))
            throw new InvalidOperationException($"Metadata for asset {signature} has already been added.");
        WriteEntry($"{PackageLayout.MetadataFolder}/{signature}.{kind}", System.Text.Encoding.UTF8.GetBytes(metadata.ToJsonString()), CompressionLevel.Optimal);
    }

    public void WriteVariant(string signature, string identifier, ReadOnlySpan<byte> bytes)
        => WriteEntry($"{PackageLayout.VariantsFolder}/{signature}/{identifier}", bytes, CompressionLevel.NoCompression);

    public void WriteRecord(JsonObject record)
    {
        string id = record["id"]?.GetValue<string>() ?? throw new ArgumentException("A record needs an id.", nameof(record));
        if (!_records.Add(id))
            throw new InvalidOperationException($"Record {id} has already been written.");
        WriteEntry(id + PackageLayout.RecordExtension, System.Text.Encoding.UTF8.GetBytes(record.ToJsonString()), CompressionLevel.Optimal);
    }

    public string WriteMainObject(DataTreeDictionary tree, string name, DateTime? timestamp = null)
        => WriteMainObject(tree, PackageRecords.CreateObject(name, timestamp ?? DateTime.UtcNow));

    public string WriteMainObject(DataTreeDictionary tree, JsonObject record)
        => WriteMainAsset(DataTreeFile.ToArray(tree, DataTreeCompression.Brotli), record);

    // PackageCreator.BuildPackage writes the main tree last and leaves it out of the manifest.
    public string WriteMainAsset(ReadOnlySpan<byte> bytes, JsonObject record)
    {
        string signature = PackageLayout.Signature(bytes);
        if (_assets.Add(signature))
            WriteEntry($"{PackageLayout.AssetsFolder}/{signature}", bytes, CompressionLevel.NoCompression);
        record["id"] = PackageLayout.MainRecordId;
        record["assetUri"] = PackageLayout.AssetUrl(signature);
        record["assetManifest"] = new JsonArray([.. _manifest.Select(asset => (JsonNode)new JsonObject { ["hash"] = asset.Signature, ["bytes"] = asset.Bytes })]);
        WriteRecord(record);
        return signature;
    }

    public void Dispose()
    {
        _archive.Dispose();
        _ownedOutput?.Dispose();
    }

    private void WriteEntry(string name, ReadOnlySpan<byte> bytes, CompressionLevel level)
    {
        using Stream entry = _archive.CreateEntry(name, level).Open();
        entry.Write(bytes);
    }
}

public static class PackageRecords
{
    // The fields SkyFrost's Record serializes, as an engine-written R-Main.record carries them.
    public static JsonObject CreateObject(string name, DateTime timestamp)
    {
        string time = timestamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["id"] = PackageLayout.MainRecordId,
            ["ownerId"] = null,
            ["assetUri"] = null,
            ["version"] = new JsonObject { ["globalVersion"] = 0, ["localVersion"] = 0, ["lastModifyingUserId"] = null, ["lastModifyingMachineId"] = null },
            ["name"] = name,
            ["description"] = null,
            ["recordType"] = "object",
            ["ownerName"] = null,
            ["tags"] = null,
            ["path"] = null,
            ["thumbnailUri"] = null,
            ["lastModificationTime"] = time,
            ["creationTime"] = time,
            ["firstPublishTime"] = null,
            ["isDeleted"] = false,
            ["isPublic"] = false,
            ["isForPatrons"] = false,
            ["isListed"] = false,
            ["isReadOnly"] = false,
            ["visits"] = 0,
            ["rating"] = 0,
            ["randomOrder"] = 0,
            ["submissions"] = null,
            ["assetManifest"] = new JsonArray(),
            ["migrationMetadata"] = null,
        };
    }
}
