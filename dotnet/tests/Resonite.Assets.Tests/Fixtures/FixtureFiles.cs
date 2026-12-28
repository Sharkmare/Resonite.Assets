using System.Text.Json;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests.Fixtures;

public static class FixtureFiles
{
    public const string WriteVariable = "RESONITE_ASSETS_WRITE_FIXTURES";

    public static readonly AssetEncoding[] Encodings = [AssetEncoding.Plain, AssetEncoding.Lz4, AssetEncoding.Lzma];

    public static readonly (DataTreeCompression Compression, string Extension)[] DataTreeEncodings =
    [
        (DataTreeCompression.Brotli, "brson"),
        (DataTreeCompression.Brotli, "frdt"),
        (DataTreeCompression.Lz4, "lz4bson"),
        (DataTreeCompression.Lzma, "7zbson"),
    ];

    public static string Root { get; } = FindRoot();

    public static string EncodingName(AssetEncoding encoding) => encoding.ToString().ToLowerInvariant();

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        foreach ((string name, Func<Mesh> build) in FixtureCatalog.Meshes)
        {
            foreach (AssetEncoding encoding in Encodings)
                yield return ($"meshx/{name}.{EncodingName(encoding)}.meshx", MeshXFormat.ToArray(build(), encoding));
        }

        foreach ((string name, Func<Animation> build) in FixtureCatalog.Animations)
        {
            foreach (AssetEncoding encoding in Encodings)
                yield return ($"animx/{name}.{EncodingName(encoding)}.animx", AnimXFormat.ToArray(build(), encoding));

            Animation jsonCapable = JsonCapable(build());
            using var animj = new MemoryStream();
            AnimJFormat.Write(animj, jsonCapable);
            yield return ($"animj/{name}.animj", animj.ToArray());
            yield return ($"animj/{name}.imported.plain.animx", AnimXFormat.ToArray(AnimJFormat.Parse(animj.ToArray()), AssetEncoding.Plain));
        }

        foreach ((string name, Func<DataTreeDictionary> build) in FixtureCatalog.DataTrees)
        {
            yield return ($"datatree/{name}.bson", Bson.Write(build()));
            using var json = new MemoryStream();
            DataTreeJson.Write(json, build());
            yield return ($"datatree/{name}.json", json.ToArray());
            foreach ((DataTreeCompression compression, string extension) in DataTreeEncodings)
                yield return ($"datatree/{name}.{extension}", DataTreeFile.ToArray(build(), compression));
        }

        foreach ((string relativePath, byte[] bytes) in ExtractedPackage())
            yield return ($"package/{relativePath}", bytes);

        foreach ((string relativePath, byte[] bytes) in GltfFixtures.Generate())
            yield return ($"gltf/{relativePath}", bytes);

        foreach ((string relativePath, byte[] bytes) in FbxFixtures.Generate())
            yield return ($"fbx/{relativePath}", bytes);

        foreach ((string relativePath, byte[] bytes) in DdsFixtures.Generate())
            yield return ($"dds/{relativePath}", bytes);

        foreach ((string relativePath, byte[] bytes) in ImportCheckFixtures.Generate())
            yield return ($"{ImportCheckFixtures.Directory}/{relativePath}", bytes);

        foreach ((string relativePath, byte[] bytes) in Lz4Fixtures.Generate())
            yield return ($"{Lz4Fixtures.Directory}/{relativePath}", bytes);
    }

    private static List<(string RelativePath, byte[] Bytes)> ExtractedPackage()
    {
        string folder = Directory.CreateTempSubdirectory("resonite-assets-").FullName;
        try
        {
            using (ResonitePackage package = ResonitePackage.Open(new MemoryStream(FixtureCatalog.Package())))
                PackageFolder.Extract(package, folder);
            return [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Select(path => (Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllBytes(path)))
                .OrderBy(file => file.Item1, StringComparer.Ordinal)];
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    public static Animation JsonCapable(Animation animation)
    {
        var filtered = new Animation { Name = animation.Name, GlobalDuration = animation.GlobalDuration };
        filtered.Tracks.AddRange(animation.Tracks.Where(track => track.ElementType.HasJsonForm()));
        return filtered;
    }

    public static string PathOf(string relativePath) => Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    // The "cases" array of a fixture folder's cases.json, its names in snake case.
    public static List<T> ReadCases<T>(string folder)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "cases.json")));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        return document.RootElement.GetProperty("cases").Deserialize<List<T>>(options)!;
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
