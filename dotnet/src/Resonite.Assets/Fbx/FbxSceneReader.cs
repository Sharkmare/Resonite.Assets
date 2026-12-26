using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

/// <summary>Builds the scene from a document, composing each transform as the FBX SDK does.</summary>
internal sealed class FbxSceneReader(FbxDocument document)
{
    private const double KTimeTicksPerSecond = 46186158000.0;

    private readonly FbxScene scene = new(document);
    private readonly Dictionary<long, FbxModel> modelsById = [];
    private readonly List<(string Kind, long Child, long Parent, string? Property)> connections = [];

    public FbxSceneFile Read()
    {
        var file = new FbxSceneFile(document, scene);
        ReadConnections();
        file.Settings = ReadSettings();
        List<FbxModel> models = [];
        foreach (FbxNode node in scene.Objects.Where(node => node.Name == "Model"))
        {
            long id = FbxScene.AsLong(node.Properties[0]) ?? throw new InvalidDataException("A Model has no id.");
            IReadOnlyDictionary<string, FbxPropertyValue> properties = Properties(node);
            var model = new FbxModel(node, id, FbxScene.ObjectName(node), FbxScene.Kind(node), TransformOf(properties, FbxScene.ObjectName(node)), properties);
            model.LocalMatrix = FbxTransforms.Local(model.Transform);
            model.GeometricMatrix = FbxTransforms.Geometric(model.Transform);
            model.EngineTransform = FbxTransforms.ToEngine(model.LocalMatrix, out bool sheared);
            model.HasShear = sheared;
            modelsById[id] = model;
            models.Add(model);
        }
        foreach (FbxModel model in models)
        {
            foreach (FbxNode child in scene.Children(model.Node).Where(child => child.Name == "Model"))
            {
                FbxModel childModel = modelsById[FbxScene.AsLong(child.Properties[0])!.Value];
                childModel.Parent = model;
                model.Children.Add(childModel);
            }
        }
        file.Models = models;
        file.Roots = [.. scene.RootChildren.Where(node => node.Name == "Model").Select(node => modelsById[FbxScene.AsLong(node.Properties[0])!.Value])];
        var materials = new Dictionary<long, FbxMaterial>();
        foreach (FbxModel model in models)
            AttachGeometry(model, materials);
        file.Materials = [.. materials.Values];
        file.Skins = [.. models.Where(model => model.Geometry is not null).Select(ReadSkin).OfType<FbxSkin>()];
        file.AnimationStacks = [.. scene.Objects.Where(node => node.Name == "AnimationStack").Select(ReadStack)];
        return file;
    }

    private void ReadConnections()
    {
        foreach (FbxNode connection in document.Node("Connections")?.Children ?? [])
        {
            if (connection.Name != "C" || connection.Properties.Count < 3)
                continue;
            if (FbxScene.Text(connection.Properties[0]) is not string kind || FbxScene.AsLong(connection.Properties[1]) is not long child || FbxScene.AsLong(connection.Properties[2]) is not long parent)
                continue;
            connections.Add((kind, child, parent, connection.Properties.Count > 3 ? FbxScene.Text(connection.Properties[3]) : null));
        }
    }

    private FbxGlobalSettings ReadSettings()
    {
        IReadOnlyDictionary<string, FbxPropertyValue> settings = document.Node("GlobalSettings") is { } node ? Properties(node) : new Dictionary<string, FbxPropertyValue>();
        int Integer(string name, int fallback) => settings.TryGetValue(name, out FbxPropertyValue? value) ? (int)value.Number() : fallback;
        double Number(string name, double fallback) => settings.TryGetValue(name, out FbxPropertyValue? value) ? value.Number() : fallback;
        return new FbxGlobalSettings(
            Integer("UpAxis", 1), Integer("UpAxisSign", 1), Integer("FrontAxis", 2), Integer("FrontAxisSign", 1), Integer("CoordAxis", 0), Integer("CoordAxisSign", 1),
            Number("UnitScaleFactor", 1), Number("OriginalUnitScaleFactor", 1), Integer("TimeMode", 0), Number("CustomFrameRate", -1));
    }

    internal static IReadOnlyDictionary<string, FbxPropertyValue> Properties(FbxNode owner)
    {
        var properties = new Dictionary<string, FbxPropertyValue>(StringComparer.Ordinal);
        foreach (FbxNode entry in owner.Child("Properties70")?.Children ?? [])
        {
            if (entry.Name != "P" || entry.Properties.Count < 4 || FbxScene.Text(entry.Properties[0]) is not string name)
                continue;
            properties[name] = new FbxPropertyValue(FbxScene.Text(entry.Properties[1]) ?? "", FbxScene.Text(entry.Properties[2]) ?? "", [.. entry.Properties.Skip(4).Select(property => property.Value)]);
        }
        return properties;
    }

    // A transform composes into a matrix, where one infinity or NaN spoils every part.
    internal static double[] RequireUsable(double[] values, string what)
    {
        foreach (double value in values)
            if (!double.IsFinite(value) || FbxScene.OverflowsFloat(value))
                throw new InvalidDataException($"{what} is {NumberWords.Of(value)}, and a transform takes numbers that fit a 32-bit float.");
        return values;
    }

    private static FbxTransformProperties TransformOf(IReadOnlyDictionary<string, FbxPropertyValue> properties, string model)
    {
        double[] Vector(string name, double fill)
        {
            if (!properties.TryGetValue(name, out FbxPropertyValue? value))
                return [fill, fill, fill];
            if (value.Values.Count < 3)
                throw new InvalidDataException($"Property '{name}' is not three numbers.");
            return RequireUsable([value.Number(0), value.Number(1), value.Number(2)], $"Model '{model}' property '{name}'");
        }
        int order = properties.TryGetValue("RotationOrder", out FbxPropertyValue? rotationOrder) ? (int)rotationOrder.Number() : 0;
        if (order is < 0 or > (int)FbxRotationOrder.SphericXYZ)
            throw new InvalidDataException($"Rotation order {order} is not an FBX Euler order.");
        int inherit = properties.TryGetValue("InheritType", out FbxPropertyValue? inheritType) ? (int)inheritType.Number() : (int)FbxInheritType.RSrs;
        if (inherit != (int)FbxInheritType.RSrs)
            throw new NotSupportedException($"fbx-inherit-type: inherit type {inherit} composes a child with its parent differently from the plain matrix product this reader applies.");
        if (properties.TryGetValue("RotationActive", out FbxPropertyValue? active) && active.Number() == 0)
            throw new NotSupportedException("fbx-rotation-inactive: a model with RotationActive off takes its pre and post rotation differently from the composition this reader applies.");
        return new FbxTransformProperties(
            Vector("Lcl Translation", 0), Vector("RotationOffset", 0), Vector("RotationPivot", 0), Vector("PreRotation", 0), Vector("Lcl Rotation", 0), Vector("PostRotation", 0),
            Vector("ScalingOffset", 0), Vector("ScalingPivot", 0), Vector("Lcl Scaling", 1),
            Vector("GeometricTranslation", 0), Vector("GeometricRotation", 0), Vector("GeometricScaling", 1),
            (FbxRotationOrder)order, true, FbxInheritType.RSrs);
    }

    private void AttachGeometry(FbxModel model, Dictionary<long, FbxMaterial> materials)
    {
        foreach (FbxNode child in scene.Children(model.Node))
        {
            if (child.Name == "Geometry" && FbxScene.Kind(child) == "Mesh")
            {
                int polygons = FbxScene.Ints(child.Child("PolygonVertexIndex"), "PolygonVertexIndex")?.Count(index => index < 0) ?? 0;
                model.Geometry = new FbxMeshGeometry(FbxScene.AsLong(child.Properties[0])!.Value, FbxScene.ObjectName(child), polygons);
            }
            else if (child.Name == "Material")
            {
                long id = FbxScene.AsLong(child.Properties[0])!.Value;
                if (!materials.TryGetValue(id, out FbxMaterial? material))
                    materials[id] = material = ReadMaterial(child, id);
                model.Materials.Add(material);
            }
        }
    }

    private FbxMaterial ReadMaterial(FbxNode node, long id)
    {
        var material = new FbxMaterial(id, FbxScene.ObjectName(node), FbxScene.Text(node.Child("ShadingModel")) ?? "", Properties(node));
        foreach ((string kind, long child, long parent, string? property) in connections)
        {
            if (kind != "OP" || parent != id || property is null || scene.Find(child) is not { Name: "Texture" } texture)
                continue;
            material.Textures.Add(new FbxTextureLink(property, ReadTexture(texture, child)));
        }
        return material;
    }

    private FbxTexture ReadTexture(FbxNode node, long id)
    {
        FbxNode? video = connections.Where(link => link.Kind == "OO" && link.Parent == id).Select(link => scene.Find(link.Child)).FirstOrDefault(found => found is { Name: "Video" });
        byte[]? content = video?.Child("Content") is { Properties.Count: > 0 } contentNode ? contentNode.Properties[0].Value as byte[] : null;
        return new FbxTexture(id, FbxScene.ObjectName(node), FbxScene.Text(node.Child("FileName")) ?? "", FbxScene.Text(node.Child("RelativeFilename")) ?? "",
            video is null ? null : FbxScene.ObjectName(video), content is { Length: > 0 } ? content : null, Properties(node));
    }

    private FbxSkin? ReadSkin(FbxModel model)
    {
        FbxNode? geometry = scene.Children(model.Node).FirstOrDefault(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Mesh");
        FbxNode? skin = geometry is null ? null : scene.Children(geometry).FirstOrDefault(child => child.Name == "Deformer" && FbxScene.Kind(child) == "Skin");
        if (skin is null)
            return null;
        var clusters = new List<FbxCluster>();
        foreach (FbxNode cluster in scene.Children(skin).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "Cluster"))
        {
            FbxNode jointNode = scene.Children(cluster).FirstOrDefault(child => child.Name == "Model")
                ?? throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' names no joint.");
            double[] transform = Matrix(cluster, "Transform");
            double[] link = Matrix(cluster, "TransformLink");
            int[] indices = FbxScene.Ints(cluster.Child("Indexes"), "Indexes") ?? [];
            double[] weights = FbxScene.Doubles(cluster.Child("Weights"), "Weights") ?? [];
            if (indices.Length != weights.Length)
                throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' has {indices.Length} indices and {weights.Length} weights.");
            clusters.Add(new FbxCluster(modelsById[FbxScene.AsLong(jointNode.Properties[0])!.Value], transform, link, indices, weights));
        }
        return new FbxSkin(model, clusters, [.. scene.Objects.Where(node => node.Name == "Pose" && FbxScene.Kind(node) == "BindPose").Select(ReadPose).Where(pose => pose.Entries.Any(entry => entry.Model == model || clusters.Any(cluster => cluster.Joint == entry.Model)))]);
    }

    private static double[] Matrix(FbxNode owner, string name) =>
        FbxScene.Doubles(owner.Child(name), name) is { Length: 16 } values ? FbxTransforms.FromFileOrder(values) : throw new InvalidDataException($"'{FbxScene.ObjectName(owner)}' has no 4x4 {name}.");

    private FbxBindPose ReadPose(FbxNode pose)
    {
        var entries = new List<FbxBindPoseEntry>();
        foreach (FbxNode poseNode in pose.Children.Where(child => child.Name == "PoseNode"))
        {
            long id = FbxScene.Integer(poseNode.Child("Node")) ?? throw new InvalidDataException("A PoseNode names no node.");
            if (modelsById.TryGetValue(id, out FbxModel? model))
                entries.Add(new FbxBindPoseEntry(model, Matrix(poseNode, "Matrix")));
        }
        return new FbxBindPose(FbxScene.ObjectName(pose), true, entries);
    }

    private FbxAnimationStackInfo ReadStack(FbxNode stack)
    {
        long id = FbxScene.AsLong(stack.Properties[0])!.Value;
        IReadOnlyDictionary<string, FbxPropertyValue> properties = Properties(stack);
        double Seconds(string name) => properties.TryGetValue(name, out FbxPropertyValue? value) ? value.Number() / KTimeTicksPerSecond : 0;
        FbxNode[] layers = [.. scene.Children(stack).Where(child => child.Name == "AnimationLayer")];
        int curveNodes = layers.Sum(layer => scene.Children(layer).Count(child => child.Name == "AnimationCurveNode"));
        return new FbxAnimationStackInfo(id, FbxScene.ObjectName(stack), layers.Length, curveNodes, Seconds("LocalStart"), Seconds("LocalStop"));
    }
}
