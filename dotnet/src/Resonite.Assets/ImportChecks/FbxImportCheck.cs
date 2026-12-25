using Resonite.Assets.Fbx;
using Resonite.Assets.Meshes;
using static Resonite.Assets.ImportChecks.FindingNames;

namespace Resonite.Assets.ImportChecks;

/// <summary>What Resonite's model import does to an FBX file, by finding id (catalog/import_findings.json).</summary>
public static class FbxImportCheck
{
    public const string InBetweenShapesSplit = "fbx-in-between-shapes-split";
    public const string ShapeWithoutNormalsDropped = "fbx-shape-without-normals-dropped";
    public const string BlendshapeRenamed = "fbx-blendshape-renamed";
    public const string UnnamedBlendshape = "fbx-unnamed-blendshape";
    public const string AnimationTimeScaled = "fbx-animation-time-scaled";

    public static IReadOnlyList<string> FindingIds { get; } = [InBetweenShapesSplit, ShapeWithoutNormalsDropped, BlendshapeRenamed, UnnamedBlendshape, AnimationTimeScaled];

    /// <summary>Every finding the FBX check reports, its own and the shared glTF ones, in the catalog's order.</summary>
    public static IReadOnlyList<string> CheckFindingIds { get; } =
    [
        GltfImportCheck.BoneInfluencesOver4, GltfImportCheck.EmptyBlendshapeStripped, GltfImportCheck.DuplicateBlendshapeName,
        .. FindingIds, GltfImportCheck.NegativeScaleNode,
    ];

    private sealed record ImportedShape(FbxNode Channel, FbxNode Shape, int ShapesInChannel);

    public static ImportCheckReport Check(string path, ImportCheckOptions? options = null) => Check(FbxDocument.Read(path), options);

    public static ImportCheckReport Check(FbxDocument document, ImportCheckOptions? options = null)
    {
        options ??= new ImportCheckOptions();
        Validate(options);
        var scene = new FbxScene(document);
        var counts = CheckFindingIds.ToDictionary(id => id, _ => 0);
        var names = CheckFindingIds.ToDictionary(id => id, _ => new List<string>());
        foreach (FbxNode model in scene.Objects.Where(node => node.Name == "Model" && FbxScene.Kind(node) == "Mesh"))
        {
            FbxNode? geometry = scene.Children(model).FirstOrDefault(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Mesh");
            if (geometry is not null)
                CheckGeometry(scene, model, geometry, options, counts, names);
        }
        foreach (FbxNode stack in scene.Objects.Where(node => node.Name == "AnimationStack" && HoldsTransformKeys(scene, document, node)))
            Name(counts, names, AnimationTimeScaled, FbxScene.ObjectName(stack));
        foreach (FbxNode model in ImportedModels(scene).Where(Mirrors))
            Name(counts, names, GltfImportCheck.NegativeScaleNode, FbxScene.ObjectName(model));
        return new ImportCheckReport([.. CheckFindingIds
            .Where(id => counts[id] > 0 && !options.FixedFindings.Contains(id))
            .Select(id => new ImportFinding(id, counts[id]) { Names = names[id] })]);
    }

    private static void Validate(ImportCheckOptions options)
    {
        string[] unknown = [.. options.FixedFindings.Where(id => !BlendImportCheck.AllFindingIds.Contains(id))];
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown finding ids: {string.Join(", ", unknown.Order(StringComparer.Ordinal))}.", nameof(options));
        if (options.ExpectedMaterials.Count > 0)
            throw new ArgumentException("The FBX check reads no materials, so it cannot check expected ones.", nameof(options));
        if (!float.IsFinite(options.AcceptStripsBelow) || options.AcceptStripsBelow < 0f)
            throw new ArgumentException("AcceptStripsBelow is a distance in mesh units, zero or more.", nameof(options));
    }

    private static void CheckGeometry(FbxScene scene, FbxNode model, FbxNode geometry, ImportCheckOptions options, Dictionary<string, int> counts, Dictionary<string, List<string>> names)
    {
        string geometryLabel = FbxScene.ObjectName(geometry);
        List<ImportedShape> shapes = [.. Channels(scene, geometry).SelectMany(channel =>
        {
            FbxNode[] inChannel = [.. scene.Children(channel).Where(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Shape")];
            return inChannel.Select(shape => new ImportedShape(channel, shape, inChannel.Length));
        })];
        foreach (IGrouping<FbxNode, ImportedShape> channel in shapes.GroupBy(shape => shape.Channel).Where(channel => channel.Count() > 1))
            Name(counts, names, InBetweenShapesSplit, $"{geometryLabel}/{FbxScene.ObjectName(channel.Key)}");
        foreach (ImportedShape shape in shapes.Where(shape => !Arrives(shape)))
            Name(counts, names, ShapeWithoutNormalsDropped, $"{geometryLabel}/{FbxScene.ObjectName(shape.Channel)}.{FbxScene.ObjectName(shape.Shape)}");

        FbxMeshConversion conversion = FbxToMesh.ConvertModel(scene, model, new FbxMeshOptions
        {
            AllowedLosses = FbxToMesh.LossNames,
            BlendShapeLayout = FbxBlendShapeLayout.PerShapeAsImported,
        });
        counts[GltfImportCheck.BoneInfluencesOver4] += conversion.Losses.FirstOrDefault(loss => loss.Name == FbxToMesh.BoneInfluencesOver4)?.Count ?? 0;

        // The import drops a shape without normals before renaming duplicates, so only arriving shapes count.
        var taken = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < shapes.Count; index++)
        {
            ImportedShape shape = shapes[index];
            if (!Arrives(shape))
                continue;
            string written = $"{FbxScene.ImportedShapeName(shape.Channel)}.{FbxScene.ImportedShapeName(shape.Shape)}";
            string imported = written;
            while (!taken.Add(imported))
                imported += "_";
            if (imported != written)
                counts[GltfImportCheck.DuplicateBlendshapeName]++;
            if (FbxScene.ObjectName(shape.Channel).Length == 0 || FbxScene.ObjectName(shape.Shape).Length == 0)
                Name(counts, names, UnnamedBlendshape, $"{geometryLabel}/{imported}");
            if (shape.ShapesInChannel == 1)
                Name(counts, names, BlendshapeRenamed, $"{geometryLabel}/{FbxScene.ObjectName(shape.Channel)}");
            float largest = GltfImportCheck.LargestDelta(conversion.Mesh, conversion.Mesh.BlendShapes[index]);
            bool accepted = largest < options.AcceptStripsBelow || options.AcceptedStrips.Contains(imported) || options.AcceptedStrips.Contains($"{geometryLabel}/{imported}");
            if (largest < GltfImportCheck.BlendshapeKeepThreshold && !accepted)
                Name(counts, names, GltfImportCheck.EmptyBlendshapeStripped, $"{geometryLabel}/{imported}");
        }
    }

    // Assimp's ShapeGeometry reads Indexes, Vertices and Normals together and skips a shape lacking one.
    private static bool Arrives(ImportedShape shape) => shape.Shape.Child("Normals") is not null;

    private static IEnumerable<FbxNode> Channels(FbxScene scene, FbxNode geometry) =>
        scene.Children(geometry)
            .Where(deformer => deformer.Name == "Deformer" && FbxScene.Kind(deformer) == "BlendShape")
            .SelectMany(deformer => scene.Children(deformer).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "BlendShapeChannel"));

    private static readonly string[] TransformProperties = ["Lcl Translation", "Lcl Rotation", "Lcl Scaling"];

    private static bool HoldsTransformKeys(FbxScene scene, FbxDocument document, FbxNode stack)
    {
        HashSet<long> transformCurveNodes = [.. (document.Node("Connections")?.Children ?? [])
            .Where(connection => connection.Name == "C" && connection.Properties.Count >= 4 && FbxScene.Text(connection.Properties[0]) == "OP"
                && TransformProperties.Contains(FbxScene.Text(connection.Properties[3])))
            .Select(connection => FbxScene.AsLong(connection.Properties[1]) ?? -1)];
        return scene.Children(stack).Where(layer => layer.Name == "AnimationLayer")
            .SelectMany(scene.Children)
            .Where(node => node.Name == "AnimationCurveNode" && FbxScene.AsLong(node.Properties[0]) is long id && transformCurveNodes.Contains(id))
            .SelectMany(scene.Children).Where(curve => curve.Name == "AnimationCurve")
            .Any(curve => curve.Child("KeyTime")?.Properties.FirstOrDefault()?.Value is Array { Length: > 0 });
    }

    private static IEnumerable<FbxNode> ImportedModels(FbxScene scene)
    {
        var seen = new HashSet<FbxNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<FbxNode>(scene.RootChildren.Where(node => node.Name == "Model").Reverse());
        while (pending.TryPop(out FbxNode? model))
        {
            if (!seen.Add(model))
                continue;
            yield return model;
            foreach (FbxNode child in scene.Children(model).Where(node => node.Name == "Model").Reverse())
                pending.Push(child);
        }
    }

    // Only Lcl Scaling can mirror a node: rotations keep the handedness.
    private static bool Mirrors(FbxNode model) =>
        FbxScene.Vector3Property(model, "Lcl Scaling") is double[] scale && scale[0] * scale[1] * scale[2] < 0;
}
