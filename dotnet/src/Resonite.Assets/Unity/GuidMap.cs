using System.Text.RegularExpressions;

namespace Resonite.Assets.Unity;

/// <summary>Asset GUID to project path ("Assets/Models/Body.fbx"), which every cross-file reference uses.</summary>
public sealed class GuidMap
{
    private static readonly Regex GuidLine = new(@"^guid:\s*([0-9a-f]{32})\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private const string MetaSuffix = ".meta";
    // A .meta file states its guid in its first lines, so reading more of a large one gains nothing.
    private const int MetaHeadBytes = 512;
    private static readonly string[] ProjectRoots = ["Assets", "Packages"];

    private readonly Dictionary<string, string> paths;

    public GuidMap(IReadOnlyDictionary<string, string> paths) => this.paths = new Dictionary<string, string>(paths, StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> Paths => paths;

    /// <summary>A GUID met twice while the map was built: the path kept and the one left out.</summary>
    public IReadOnlyList<(string Guid, string Kept, string Other)> Duplicates { get; private init; } = [];

    public string? PathOf(string guid) => paths.GetValueOrDefault(guid);

    public static GuidMap FromEntries(IEnumerable<UnityPackageEntry> entries) =>
        new(entries.ToDictionary(entry => entry.Guid, entry => entry.Path, StringComparer.Ordinal));

    /// <summary>Several packages imported into one project, a GUID two packages ship keeping the first one's path.</summary>
    public static GuidMap Merge(IEnumerable<GuidMap> maps)
    {
        Dictionary<string, string> merged = new(StringComparer.Ordinal);
        List<(string, string, string)> duplicates = [];
        foreach (GuidMap map in maps)
        {
            foreach ((string guid, string path) in map.paths)
            {
                if (!merged.TryAdd(guid, path) && merged[guid] != path)
                    duplicates.Add((guid, merged[guid], path));
            }
        }
        return new GuidMap(merged) { Duplicates = duplicates };
    }

    /// <summary>Every .meta under Assets and Packages in ordinal order, so a GUID two files share keeps the first.</summary>
    public static GuidMap FromProject(string projectDirectory)
    {
        string project = Path.GetFullPath(projectDirectory);
        if (!Directory.Exists(Path.Combine(project, "Assets")))
            throw new DirectoryNotFoundException($"{projectDirectory} is not a Unity project: it has no Assets folder.");
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        List<(string, string, string)> duplicates = [];
        foreach (string root in ProjectRoots)
        {
            string rootDirectory = Path.Combine(project, root);
            if (!Directory.Exists(rootDirectory))
                continue;
            IEnumerable<string> metas = Directory.EnumerateFiles(rootDirectory, "*" + MetaSuffix, SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(project, file).Replace('\\', '/'))
                .Order(StringComparer.Ordinal);
            foreach (string meta in metas)
            {
                string? guid = GuidOf(Path.Combine(project, meta));
                if (guid is null)
                    continue;
                string asset = meta[..^MetaSuffix.Length];
                if (!map.TryAdd(guid, asset))
                    duplicates.Add((guid, map[guid], asset));
            }
        }
        return new GuidMap(map) { Duplicates = duplicates };
    }

    private static string? GuidOf(string metaFile)
    {
        byte[] head = new byte[MetaHeadBytes];
        int read;
        using (FileStream stream = File.OpenRead(metaFile))
            read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        Match found = GuidLine.Match(System.Text.Encoding.UTF8.GetString(head, 0, read).Replace("\r\n", "\n", StringComparison.Ordinal));
        return found.Success ? found.Groups[1].Value : null;
    }
}
