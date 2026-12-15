using Resonite.Assets.Fbx;

namespace Resonite.Assets.ImportChecks;

// What Resonite's model import does to the blendshapes of an FBX file, found from the file alone. Every finding is
// described, with its engine source and who is responsible, in catalog/import_findings.json.
public static class FbxImportCheck
{
    public const string InBetweenShapesSplit = "fbx-in-between-shapes-split";
    public const string ShapeWithoutNormalsDropped = "fbx-shape-without-normals-dropped";

    public static IReadOnlyList<string> FindingIds { get; } = [InBetweenShapesSplit, ShapeWithoutNormalsDropped];

    public static ImportCheckReport Check(string path, ImportCheckOptions? options = null) => Check(FbxDocument.Read(path), options);

    public static ImportCheckReport Check(FbxDocument document, ImportCheckOptions? options = null)
    {
        options ??= new ImportCheckOptions();
        string[] unknown = [.. options.FixedFindings.Where(id => !BlendImportCheck.AllFindingIds.Contains(id))];
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown finding ids: {string.Join(", ", unknown.Order(StringComparer.Ordinal))}.", nameof(options));
        var scene = new FbxScene(document);
        var names = FindingIds.ToDictionary(id => id, _ => new List<string>());
        foreach (FbxNode geometry in scene.Objects.Where(node => node.Name == "Geometry" && FbxScene.Kind(node) == "Mesh"))
        {
            foreach (FbxNode channel in Channels(scene, geometry))
            {
                FbxNode[] shapes = [.. scene.Children(channel).Where(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Shape")];
                string label = $"{FbxScene.ObjectName(geometry)}/{FbxScene.ObjectName(channel)}";
                if (shapes.Length > 1)
                    names[InBetweenShapesSplit].Add(label);
                foreach (FbxNode shape in shapes.Where(shape => shape.Child("Normals") is null))
                    names[ShapeWithoutNormalsDropped].Add($"{label}.{FbxScene.ObjectName(shape)}");
            }
        }
        return new ImportCheckReport([.. FindingIds
            .Where(id => names[id].Count > 0 && !options.FixedFindings.Contains(id))
            .Select(id => new ImportFinding(id, names[id].Count) { Names = names[id] })]);
    }

    private static IEnumerable<FbxNode> Channels(FbxScene scene, FbxNode geometry) =>
        scene.Children(geometry)
            .Where(deformer => deformer.Name == "Deformer" && FbxScene.Kind(deformer) == "BlendShape")
            .SelectMany(deformer => scene.Children(deformer).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "BlendShapeChannel"));
}
