using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Resonite.Assets.Unity;

public enum UnityPackageAssetBytes
{
    /// <summary>Every asset's bytes are kept.</summary>
    All,
    /// <summary>Keeps only the text-serialized assets the document reader reads, hashing and measuring the rest.</summary>
    TextSerialized,
    None,
}

/// <summary>One GUID folder of a package, where a project folder entry has a pathname and a .meta but no asset.</summary>
public sealed record UnityPackageEntry(
    string Guid,
    string Path,
    IReadOnlyList<string> PathnameExtraLines,
    byte[]? Meta,
    bool HasAsset,
    long AssetLength,
    string? AssetSha256,
    byte[]? Asset,
    bool HasPreview,
    IReadOnlyList<UnityAppleDouble> AppleDouble)
{
    public bool IsFolder => !HasAsset;

    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
}

/// <summary>A macOS AppleDouble member (`._asset`) that Unity skips on import, so only length and hash are kept.</summary>
public sealed record UnityAppleDouble(string Member, long Length, string Sha256);

/// <summary>The package icon, `.icon.png` beside the GUID folders, kept as length and hash.</summary>
public sealed record UnityPackageIcon(long Length, string Sha256);

/// <summary>A .unitypackage read in one forward pass, as seeking back in the compressed tar decompresses again.</summary>
public sealed class UnityPackage
{
    private const int GuidLength = 32;
    private static readonly Regex GuidPattern = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string PathnameFile = "pathname";
    private const string AssetFile = "asset";
    private const string MetaFile = "asset.meta";
    private const string PreviewFile = "preview.png";
    private const string IconFile = ".icon.png";
    private const string AppleDoublePrefix = "._";
    private static readonly byte[] AppleDoubleMagic = [0x00, 0x05, 0x16, 0x07];

    public IReadOnlyList<UnityPackageEntry> Entries { get; }

    public UnityPackageIcon? Icon { get; }

    private UnityPackage(IReadOnlyList<UnityPackageEntry> entries, UnityPackageIcon? icon)
    {
        Entries = entries;
        Icon = icon;
    }

    public UnityPackageEntry? Entry(string guid) => Entries.FirstOrDefault(entry => entry.Guid == guid);

    public UnityPackageEntry? EntryAt(string path) => Entries.FirstOrDefault(entry => entry.Path == path);

    public GuidMap GuidMap() => Unity.GuidMap.FromEntries(Entries);

    public static UnityPackage Read(string path, UnityPackageAssetBytes keep = UnityPackageAssetBytes.All)
    {
        using FileStream stream = File.OpenRead(path);
        return Read(stream, keep, System.IO.Path.GetFileName(path));
    }

    public static UnityPackage Read(Stream stream, UnityPackageAssetBytes keep = UnityPackageAssetBytes.All, string source = "package")
    {
        Dictionary<string, Folder> folders = new(StringComparer.Ordinal);
        List<string> order = [];
        UnityPackageIcon? icon = null;
        ForEachMember(stream, source, (guid, kind, data) =>
        {
            if (kind == IconFile)
            {
                if (icon is not null)
                    throw new InvalidDataException($"{source}: the package holds two {IconFile} files.");
                (_, long iconLength, string iconSha256) = Digest(data!, UnityPackageAssetBytes.None);
                icon = new UnityPackageIcon(iconLength, iconSha256);
                return;
            }
            if (!folders.TryGetValue(guid, out Folder? folder))
            {
                folder = new Folder();
                folders[guid] = folder;
                order.Add(guid);
            }
            switch (kind)
            {
                case null:
                    break;
                case PathnameFile:
                    folder.Pathname = Once(folder.Pathname, ReadAll(data!), guid, kind, source);
                    break;
                case MetaFile:
                    folder.Meta = Once(folder.Meta, ReadAll(data!), guid, kind, source);
                    break;
                case PreviewFile:
                    if (folder.HasPreview)
                        throw new InvalidDataException($"{source}: the folder {guid} holds two {kind} files.");
                    folder.HasPreview = true;
                    break;
                case AssetFile:
                    if (folder.HasAsset)
                        throw new InvalidDataException($"{source}: the folder {guid} holds two {kind} files.");
                    (folder.Asset, folder.AssetLength, folder.AssetSha256) = Digest(data!, keep);
                    folder.HasAsset = true;
                    break;
                default:
                    string member = kind[AppleDoublePrefix.Length..];
                    if (folder.AppleDouble.Any(item => item.Member == member))
                        throw new InvalidDataException($"{source}: the folder {guid} holds two {kind} files.");
                    (_, long length, string sha256) = Digest(data!, UnityPackageAssetBytes.None);
                    folder.AppleDouble.Add(new UnityAppleDouble(member, length, sha256));
                    break;
            }
        });

        List<UnityPackageEntry> entries = new(order.Count);
        Dictionary<string, string> guidOfPath = new(StringComparer.Ordinal);
        foreach (string guid in order)
        {
            Folder folder = folders[guid];
            if (folder.Pathname is null)
            {
                if (folder.HasAsset || folder.Meta is not null || folder.HasPreview || folder.AppleDouble.Count > 0)
                    throw new InvalidDataException($"{source}: the folder {guid} has files but no pathname, so its asset has no place in the project.");
                continue;
            }
            (string path, IReadOnlyList<string> extraLines) = Pathname(folder.Pathname, guid, source);
            if (guidOfPath.TryGetValue(path, out string? other))
                throw new InvalidDataException($"{source}: the folders {other} and {guid} both name the path '{path}'.");
            guidOfPath[path] = guid;
            entries.Add(new UnityPackageEntry(guid, path, extraLines, folder.Meta, folder.HasAsset, folder.AssetLength, folder.AssetSha256, folder.Asset, folder.HasPreview, folder.AppleDouble));
        }
        return new UnityPackage(entries, icon);
    }

    /// <summary>Writes each asset at its pathname with its .meta beside it, returning the GUID map of what it wrote.</summary>
    public static GuidMap Extract(string packagePath, string directory)
    {
        string root = System.IO.Path.GetFullPath(directory);
        string staging = System.IO.Path.Combine(root, ".unitypackage-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using FileStream stream = File.OpenRead(packagePath);
            string source = System.IO.Path.GetFileName(packagePath);
            Dictionary<string, string> pathnames = new(StringComparer.Ordinal);
            ForEachMember(stream, source, (guid, kind, data) =>
            {
                if (kind == PathnameFile)
                    pathnames[guid] = Pathname(ReadAll(data!), guid, source).Path;
                else if (kind is AssetFile or MetaFile)
                {
                    using FileStream staged = File.Create(System.IO.Path.Combine(staging, guid + "." + kind));
                    data!.CopyTo(staged);
                }
            });
            Dictionary<string, string> written = new(StringComparer.Ordinal);
            foreach ((string guid, string path) in pathnames)
            {
                string target = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path));
                if (!target.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException($"{source}: the path '{path}' of {guid} leads outside the target directory.");
                written[guid] = path;
                string stagedAsset = System.IO.Path.Combine(staging, guid + "." + AssetFile);
                if (!File.Exists(stagedAsset))
                    continue;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Move(stagedAsset, target, overwrite: true);
                string stagedMeta = System.IO.Path.Combine(staging, guid + "." + MetaFile);
                if (File.Exists(stagedMeta))
                    File.Move(stagedMeta, target + ".meta", overwrite: true);
            }
            return new GuidMap(written);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    /// <summary>Calls back (guid, kind, data) per file in a GUID folder, (guid, null, null) per folder, or refuses.</summary>
    private static void ForEachMember(Stream stream, string source, Action<string, string?, Stream?> visit)
    {
        if (stream.CanSeek)
        {
            long start = stream.Position;
            Span<byte> magic = stackalloc byte[2];
            int read = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
            stream.Position = start;
            if (read < magic.Length || magic[0] != 0x1F || magic[1] != 0x8B)
                throw new InvalidDataException($"{source}: not gzip-compressed (a .unitypackage is a gzip-compressed tar).");
        }
        using GzipMember gzip = new(stream);
        UnityTar tar = new(gzip);
        try
        {
            while (tar.NextMember() is UnityTarMember member)
            {
                string name = member.Name;
                if (name.StartsWith("./", StringComparison.Ordinal))
                    name = name[2..];
                if (name is "" or "." or "./")
                    continue;
                if (member.Kind is UnityTarMemberKind.RegularFile && name == IconFile)
                {
                    using Stream icon = tar.Data(member);
                    visit("", IconFile, icon);
                    continue;
                }
                string[] parts = name.TrimEnd('/').Split('/');
                string guid = parts[0];
                if (!GuidPattern.IsMatch(guid))
                    throw new InvalidDataException($"{source}: the member '{member.Name}' is not under a folder named by a 32-digit lowercase hex GUID.");
                if (member.Kind is UnityTarMemberKind.Directory)
                {
                    if (parts.Length != 1)
                        throw new InvalidDataException($"{source}: the member '{member.Name}' is a folder inside a GUID folder.");
                    visit(guid, null, null);
                    continue;
                }
                if (member.Kind is not UnityTarMemberKind.RegularFile)
                    throw new InvalidDataException($"{source}: the member '{member.Name}' is a {member.KindName}, not a file.");
                string kind = parts.Length == 2 ? parts[1] : "";
                bool appleDouble = kind.StartsWith(AppleDoublePrefix, StringComparison.Ordinal) && IsMemberKind(kind[AppleDoublePrefix.Length..]);
                if (!appleDouble && !IsMemberKind(kind))
                    throw new InvalidDataException($"{source}: the member '{member.Name}' is not one of pathname, asset, asset.meta or preview.png in a GUID folder, or the AppleDouble file of one.");
                using Stream data = tar.Data(member);
                if (appleDouble)
                {
                    byte[] bytes = ReadAll(data);
                    if (!bytes.AsSpan().StartsWith(AppleDoubleMagic))
                        throw new InvalidDataException($"{source}: the member '{member.Name}' is named as macOS AppleDouble metadata but does not begin with its magic number 00051607.");
                    visit(guid, kind, new MemoryStream(bytes, writable: false));
                    continue;
                }
                visit(guid, kind, data);
            }
            // Past the tar's end marker to the gzip trailer, so a package cut short after its last member is seen.
            gzip.ReadToEndAndCheckTrailer(source);
        }
        catch (InvalidDataException error) when (!error.Message.StartsWith(source + ":", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{source}: {error.Message}", error);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException($"{source}: the archive ends inside a member.", error);
        }
    }

    private static bool IsMemberKind(string kind) => kind is PathnameFile or AssetFile or MetaFile or PreviewFile;

    /// <summary>The project path is the pathname file's first line, and older editors add a flag line after it.</summary>
    private static (string Path, IReadOnlyList<string> ExtraLines) Pathname(byte[] bytes, string guid, string source)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"{source}: the pathname of {guid} is not UTF-8.", error);
        }
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string path = lines[0].Trim();
        string[] extra = lines.Length > 1 ? lines[1..] : [];
        if (extra.Length > 0 && extra[^1].Length == 0)
            extra = extra[..^1];
        if (path.Length == 0)
            throw new InvalidDataException($"{source}: the pathname of {guid} is empty.");
        if (path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Contains(':', StringComparison.Ordinal)
            || path.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException($"{source}: the pathname '{path}' of {guid} is not a relative project path (absolute, a drive, a backslash, an empty, '.' or '..' part).");
        return (path, extra);
    }

    private static byte[] Once(byte[]? existing, byte[] value, string guid, string kind, string source) =>
        existing is null ? value : throw new InvalidDataException($"{source}: the folder {guid} holds two {kind} files.");

    private static byte[] ReadAll(Stream data)
    {
        using MemoryStream copy = new();
        data.CopyTo(copy);
        return copy.ToArray();
    }

    private static readonly byte[] YamlMagic = "%YAML"u8.ToArray();

    private static (byte[]? Kept, long Length, string Sha256) Digest(Stream data, UnityPackageAssetBytes keep)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        MemoryStream? kept = keep == UnityPackageAssetBytes.None ? null : new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        long length = 0;
        int read;
        bool decided = keep != UnityPackageAssetBytes.TextSerialized;
        while ((read = data.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            kept?.Write(buffer, 0, read);
            length += read;
            if (!decided && length >= YamlMagic.Length + 3)
            {
                decided = true;
                if (!UnityFile.IsTextSerialized(kept!.GetBuffer().AsSpan(0, (int)kept.Length)))
                    kept = null;
            }
        }
        if (!decided && kept is not null && !UnityFile.IsTextSerialized(kept.ToArray()))
            kept = null;
        return (kept?.ToArray(), length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private sealed class Folder
    {
        public byte[]? Pathname;
        public byte[]? Meta;
        public bool HasAsset;
        public bool HasPreview;
        public List<UnityAppleDouble> AppleDouble = [];
        public byte[]? Asset;
        public long AssetLength;
        public string? AssetSha256;
    }
}
