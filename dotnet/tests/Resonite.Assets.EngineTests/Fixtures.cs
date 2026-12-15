#if ENGINE
using Resonite.Assets.DataTrees;
using EngineAnimX = Elements.Assets.AnimX;

namespace Resonite.Assets.EngineTests;

internal static class Fixtures
{
    private static readonly string Root = FindRoot();

    public static TheoryData<string> Files(string folder, params string[] patterns)
        => [.. patterns.SelectMany(pattern => Directory.GetFiles(Path.Combine(Root, folder), pattern)).Order(StringComparer.Ordinal)];

    public static string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public static string RepositoryPathOf(string relative) => Path.GetFullPath(Path.Combine(Root, "..", relative.Replace('/', Path.DirectorySeparatorChar)));

    // NAME.lz4.meshx -> NAME.plain.meshx
    public static string PlainSibling(string path)
    {
        string[] parts = Path.GetFileName(path).Split('.');
        return Path.Combine(Path.GetDirectoryName(path)!, $"{string.Join('.', parts[..^2])}.plain.{parts[^1]}");
    }

    public static byte[] Encode(EngineAnimX animation, EngineAnimX.Encoding encoding)
    {
        using var buffer = new MemoryStream();
        animation.Encode(buffer, encoding);
        return buffer.ToArray();
    }

    // DataTreeConverter reads every BSON integer as long, so a tree the engine saves again has no int32 left.
    public static DataTreeNode AsEngineResaves(DataTreeNode node)
    {
        switch (node)
        {
            case DataTreeDictionary dictionary:
                var copy = new DataTreeDictionary();
                foreach ((string key, DataTreeNode child) in dictionary.Children)
                    copy.Add(key, AsEngineResaves(child));
                return copy;
            case DataTreeList list:
                var listCopy = new DataTreeList();
                foreach (DataTreeNode child in list.Children)
                    listCopy.Add(AsEngineResaves(child));
                return listCopy;
            case DataTreeValue { Value: int integer }:
                return new DataTreeValue((long)integer);
            default:
                return node;
        }
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "fixtures");
            if (File.Exists(Path.Combine(candidate, "README.md")))
                return candidate;
        }
        throw new DirectoryNotFoundException("No fixtures/README.md above the test binaries.");
    }
}
#endif
