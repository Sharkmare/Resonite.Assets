namespace Resonite.Assets.Unity;

/// <summary>The assets a scene graph resolves against, from packages in one project or a project folder.</summary>
public sealed class UnityProject
{
    private static readonly HashSet<string> ModelExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fbx", ".obj", ".dae", ".blend", ".3ds", ".max", ".ma", ".mb", ".dxf", ".skp",
    };

    private readonly Dictionary<string, Func<byte[]?>> assetBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<byte[]?>> metaBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnityFile> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnityYamlMapping?> metas = new(StringComparer.Ordinal);

    public GuidMap GuidMap { get; }

    private UnityProject(GuidMap guidMap) => GuidMap = guidMap;

    /// <summary>Packages read with text-serialized assets kept, a GUID in two keeping the first (GuidMap.Merge).</summary>
    public static UnityProject FromPackages(params UnityPackage[] packages)
    {
        UnityProject project = new(GuidMap.Merge(packages.Select(package => package.GuidMap())));
        foreach (UnityPackageEntry entry in packages.SelectMany(package => package.Entries))
        {
            project.assetBytes.TryAdd(entry.Guid, () => entry.Asset);
            project.metaBytes.TryAdd(entry.Guid, () => entry.Meta);
        }
        return project;
    }

    public static UnityProject FromFolder(string projectDirectory)
    {
        GuidMap map = GuidMap.FromProject(projectDirectory);
        UnityProject project = new(map);
        foreach ((string guid, string path) in map.Paths)
        {
            string full = Path.Combine(projectDirectory, path);
            project.assetBytes[guid] = () => File.Exists(full) ? File.ReadAllBytes(full) : null;
            project.metaBytes[guid] = () => File.Exists(full + ".meta") ? File.ReadAllBytes(full + ".meta") : null;
        }
        return project;
    }

    public string? PathOf(string guid) => GuidMap.PathOf(guid);

    public string? GuidAt(string path) => GuidMap.Paths.FirstOrDefault(pair => pair.Value == path).Key;

    public bool IsModel(string guid) =>
        PathOf(guid) is string path && (ModelExtensions.Contains(Path.GetExtension(path)) || Meta(guid)?.Get("ModelImporter") is not null);

    public byte[]? Asset(string guid) => assetBytes.TryGetValue(guid, out Func<byte[]?>? read) ? read() : null;

    /// <summary>The asset's .meta import settings, or null when the project has none for it.</summary>
    public UnityYamlMapping? Meta(string guid)
    {
        if (metas.TryGetValue(guid, out UnityYamlMapping? cached))
            return cached;
        byte[]? bytes = metaBytes.TryGetValue(guid, out Func<byte[]?>? read) ? read() : null;
        UnityYamlMapping? meta = bytes is null ? null : UnityFile.ReadMeta(bytes, (PathOf(guid) ?? guid) + ".meta");
        metas[guid] = meta;
        return meta;
    }

    /// <summary>The documents of a text-serialized asset, refused by name when its bytes are missing or not text.</summary>
    public UnityFile ReadFile(string guid)
    {
        if (files.TryGetValue(guid, out UnityFile? cached))
            return cached;
        string source = PathOf(guid) ?? guid;
        byte[] bytes = Asset(guid) ?? throw new InvalidDataException($"{source}: the project holds no bytes for this asset (a package read without them, or a missing file).");
        UnityFile file = UnityFile.Read(bytes, source);
        files[guid] = file;
        return file;
    }
}
