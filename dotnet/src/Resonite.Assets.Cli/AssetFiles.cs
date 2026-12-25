using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Cli;

internal enum FileFormat
{
    MeshX,
    AnimX,
    AnimJ,
    Bson,
    DataTreeJson,
    DataTreeFile,
    Package,
}

internal enum AssetKind
{
    Mesh,
    Animation,
    DataTree,
    Package,
}

internal enum Encoding
{
    Plain,
    Lz4,
    Lzma,
    Brotli,
}

internal static class AssetFiles
{
    public static FileFormat FormatOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".meshx" => FileFormat.MeshX,
        ".animx" => FileFormat.AnimX,
        ".animj" => FileFormat.AnimJ,
        ".bson" => FileFormat.Bson,
        ".json" => FileFormat.DataTreeJson,
        ".brson" or ".lz4bson" or ".7zbson" or ".frdt" => FileFormat.DataTreeFile,
        ".resonitepackage" => FileFormat.Package,
        var extension => throw new UsageException($"No asset format uses the extension '{extension}'."),
    };

    public static AssetKind KindOf(FileFormat format) => format switch
    {
        FileFormat.MeshX => AssetKind.Mesh,
        FileFormat.AnimX or FileFormat.AnimJ => AssetKind.Animation,
        FileFormat.Bson or FileFormat.DataTreeJson or FileFormat.DataTreeFile => AssetKind.DataTree,
        _ => AssetKind.Package,
    };

    public static Animation ReadAnimation(string path)
        => FormatOf(path) == FileFormat.AnimJ ? AnimJFormat.Read(path) : AnimXFormat.Read(path);

    public static void WriteAnimation(string path, Animation animation, Encoding? encoding)
    {
        if (FormatOf(path) == FileFormat.AnimJ)
            AnimJFormat.Write(path, animation);
        else if (encoding is { } chosen)
            AnimXFormat.Write(path, animation, ToAssetEncoding(chosen));
        else
            AnimXFormat.Write(path, animation);
    }

    public static void WriteMesh(string path, Mesh mesh, Encoding? encoding)
    {
        if (encoding is { } chosen)
            MeshXFormat.Write(path, mesh, ToAssetEncoding(chosen));
        else
            MeshXFormat.Write(path, mesh);
    }

    public static DataTreeDictionary ReadDataTree(string path) => FormatOf(path) switch
    {
        FileFormat.Bson => AsDictionary(Bson.Read(File.ReadAllBytes(path))),
        FileFormat.DataTreeJson => AsDictionary(DataTreeJson.Read(path)),
        _ => DataTreeFile.Read(path),
    };

    public static void WriteDataTree(string path, DataTreeDictionary tree, Encoding? encoding)
    {
        switch (FormatOf(path))
        {
            case FileFormat.Bson:
                File.WriteAllBytes(path, Bson.Write(tree));
                break;
            case FileFormat.DataTreeJson:
                using (FileStream json = File.Create(path))
                    DataTreeJson.Write(json, tree);
                break;
            default:
                DataTreeCompression compression = encoding is { } chosen
                    ? ToDataTreeCompression(chosen)
                    : DataTreeFile.HeaderlessCompressionFor(path) ?? DataTreeCompression.Brotli;
                DataTreeFile.Write(path, tree, compression);
                break;
        }
    }

    public static Encoding ParseEncoding(string name) => name.ToLowerInvariant() switch
    {
        "plain" => Encoding.Plain,
        "lz4" => Encoding.Lz4,
        "lzma" => Encoding.Lzma,
        "brotli" => Encoding.Brotli,
        _ => throw new UsageException($"'{name}' is not an encoding: use plain, lz4, lzma or brotli."),
    };

    private static AssetEncoding ToAssetEncoding(Encoding encoding) => encoding switch
    {
        Encoding.Plain => AssetEncoding.Plain,
        Encoding.Lz4 => AssetEncoding.Lz4,
        Encoding.Lzma => AssetEncoding.Lzma,
        _ => throw new UsageException("MeshX and AnimX are stored plain, lz4 or lzma."),
    };

    private static DataTreeCompression ToDataTreeCompression(Encoding encoding) => encoding switch
    {
        Encoding.Lz4 => DataTreeCompression.Lz4,
        Encoding.Lzma => DataTreeCompression.Lzma,
        Encoding.Brotli => DataTreeCompression.Brotli,
        _ => throw new UsageException("A data tree file is stored lz4, lzma or brotli; write .bson for the plain tree."),
    };

    // Checked before the input is opened, so a bad argument exits 2 even when the input is broken.
    public static void CheckEncodingFits(string path, Encoding? encoding)
    {
        if (encoding is not { } chosen)
            return;
        switch (FormatOf(path))
        {
            case FileFormat.MeshX or FileFormat.AnimX:
                ToAssetEncoding(chosen);
                break;
            case FileFormat.DataTreeFile:
                ToDataTreeCompression(chosen);
                break;
            default:
                throw new UsageException($"{Path.GetExtension(path)} has no encoding to choose.");
        }
    }

    private static DataTreeDictionary AsDictionary(DataTreeNode node)
        => node as DataTreeDictionary ?? throw new InvalidDataException("The root of a data tree is a dictionary.");
}

internal sealed class UsageException(string message) : Exception(message);
