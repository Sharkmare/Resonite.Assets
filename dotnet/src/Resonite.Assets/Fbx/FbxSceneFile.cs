using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

/// <summary>One Properties70 entry with its type, label and values after the flags.</summary>
public sealed record FbxPropertyValue(string Type, string Label, IReadOnlyList<object> Values)
{
    public double Number(int index = 0) => Values[index] switch
    {
        string or null => throw new InvalidDataException($"Property value {index} is not a number."),
        IConvertible value => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Property value {index} is not a number."),
    };

    public string Text(int index = 0) => Values[index] as string ?? throw new InvalidDataException($"Property value {index} is not text.");
}

/// <summary>The file's GlobalSettings: axes, unit scale and time mode, as written.</summary>
public sealed record FbxGlobalSettings(
    int UpAxis, int UpAxisSign, int FrontAxis, int FrontAxisSign, int CoordAxis, int CoordAxisSign,
    double UnitScaleFactor, double OriginalUnitScaleFactor, int TimeMode, double CustomFrameRate);

/// <summary>The properties of a Model's local transform, with the SDK's defaults for what the file omits.</summary>
public sealed record FbxTransformProperties(
    double[] Translation, double[] RotationOffset, double[] RotationPivot, double[] PreRotation, double[] Rotation, double[] PostRotation,
    double[] ScalingOffset, double[] ScalingPivot, double[] Scaling,
    double[] GeometricTranslation, double[] GeometricRotation, double[] GeometricScaling,
    FbxRotationOrder RotationOrder, bool RotationActive, FbxInheritType? InheritType);

/// <summary>FbxEuler::EOrder: the first axis named turns first.</summary>
public enum FbxRotationOrder
{
    XYZ,
    XZY,
    YZX,
    YXZ,
    ZXY,
    ZYX,
    SphericXYZ,
}

/// <summary>FbxTransform::EInheritType.</summary>
public enum FbxInheritType
{
    /// <summary>Rotations compose first, then scales, so a rotated child is not sheared.</summary>
    RrSs,

    /// <summary>The parent's rotation, then the child's scale, then the child's rotation, then the parent's scale.</summary>
    RSrs,

    /// <summary>The parent transform as one matrix, as Assimp and the engine compose it.</summary>
    Rrs,
}

/// <summary>An FBX Model with its local transform in the file's space and the engine's.</summary>
public sealed class FbxModel
{
    internal FbxModel(FbxNode node, long id, string name, string kind, FbxTransformProperties transform, IReadOnlyDictionary<string, FbxPropertyValue> properties)
    {
        Node = node;
        Id = id;
        Name = name;
        Kind = kind;
        Transform = transform;
        Properties = properties;
    }

    internal FbxNode Node { get; }
    public long Id { get; }
    public string Name { get; }

    /// <summary>The Model's subclass: Mesh, LimbNode, Null, Camera, Light.</summary>
    public string Kind { get; }
    public FbxModel? Parent { get; internal set; }
    public List<FbxModel> Children { get; } = [];
    public FbxTransformProperties Transform { get; }
    public IReadOnlyDictionary<string, FbxPropertyValue> Properties { get; }

    /// <summary>The SDK's composition of every transform property, row-major, in the file's space.</summary>
    public double[] LocalMatrix { get; internal set; } = [];

    /// <summary>The geometric translation, rotation and scale, which move the node's geometry and not its children.</summary>
    public double[] GeometricMatrix { get; internal set; } = [];

    /// <summary>Position, rotation and scale of <see cref="LocalMatrix"/> after the X mirror the import applies, as a slot takes them.</summary>
    public FbxEngineTransform EngineTransform { get; internal set; } = new(default, new FloatQ(0, 0, 0, 1), new Float3(1, 1, 1));

    /// <summary>True when the local matrix is no rotation and scale, so the engine transform is only the nearest.</summary>
    public bool HasShear { get; internal set; }

    /// <summary>The mesh this model places, or null.</summary>
    public FbxMeshGeometry? Geometry { get; internal set; }
    public List<FbxMaterial> Materials { get; } = [];
}

/// <summary>A node's transform after the import's X mirror.</summary>
public readonly record struct FbxEngineTransform(Float3 Position, FloatQ Rotation, Float3 Scale);

public sealed record FbxMeshGeometry(long Id, string Name, int PolygonCount);

public sealed class FbxTexture
{
    internal FbxTexture(long id, string name, string fileName, string relativeFileName, string? videoName, byte[]? embeddedContent, IReadOnlyDictionary<string, FbxPropertyValue> properties)
    {
        Id = id;
        Name = name;
        FileName = fileName;
        RelativeFileName = relativeFileName;
        VideoName = videoName;
        EmbeddedContent = embeddedContent;
        Properties = properties;
    }

    public long Id { get; }
    public string Name { get; }
    public string FileName { get; }
    public string RelativeFileName { get; }

    /// <summary>The Video object the texture reads its image from, which may hold the file's bytes.</summary>
    public string? VideoName { get; }
    public byte[]? EmbeddedContent { get; }

    /// <summary>The UV transform and wrap properties of the texture.</summary>
    public IReadOnlyDictionary<string, FbxPropertyValue> Properties { get; }
}

/// <summary>A texture linked to a material property, such as DiffuseColor or NormalMap.</summary>
public sealed record FbxTextureLink(string Slot, FbxTexture Texture);

public sealed class FbxMaterial
{
    internal FbxMaterial(long id, string name, string shadingModel, IReadOnlyDictionary<string, FbxPropertyValue> properties)
    {
        Id = id;
        Name = name;
        ShadingModel = shadingModel;
        Properties = properties;
    }

    public long Id { get; }
    public string Name { get; }
    public string ShadingModel { get; }
    public IReadOnlyDictionary<string, FbxPropertyValue> Properties { get; }
    public List<FbxTextureLink> Textures { get; } = [];
}

/// <summary>One skin cluster: its joint, its two bind matrices and the vertices it weights.</summary>
public sealed record FbxCluster(FbxModel Joint, double[] Transform, double[] TransformLink, int[] ControlPoints, double[] Weights);

/// <summary>The skin deformer of a mesh with its clusters, and the bind pose entries that name its joints.</summary>
public sealed record FbxSkin(FbxModel Mesh, IReadOnlyList<FbxCluster> Clusters, IReadOnlyList<FbxBindPose> BindPoses);

public sealed record FbxBindPoseEntry(FbxModel Model, double[] Matrix);

public sealed record FbxBindPose(string Name, bool IsBindPose, IReadOnlyList<FbxBindPoseEntry> Entries);

public sealed record FbxAnimationStackInfo(long Id, string Name, int LayerCount, int CurveNodeCount, double LocalStartSeconds, double LocalStopSeconds);

/// <summary>The scene of an FBX file: models, meshes, materials, skins and animation stacks.</summary>
public sealed partial class FbxSceneFile
{
    internal FbxSceneFile(FbxDocument document, FbxScene scene)
    {
        Document = document;
        Scene = scene;
    }

    public FbxDocument Document { get; }
    internal FbxScene Scene { get; }
    public FbxGlobalSettings Settings { get; internal set; } = null!;
    public IReadOnlyList<FbxModel> Models { get; internal set; } = [];
    public IReadOnlyList<FbxModel> Roots { get; internal set; } = [];
    public IReadOnlyList<FbxMaterial> Materials { get; internal set; } = [];
    public IReadOnlyList<FbxSkin> Skins { get; internal set; } = [];
    public IReadOnlyList<FbxAnimationStackInfo> AnimationStacks { get; internal set; } = [];

    public static FbxSceneFile Read(string path) => Read(FbxDocument.Read(path));

    public static FbxSceneFile Read(FbxDocument document) => new FbxSceneReader(document).Read();

    /// <summary>The mesh of one model as a MeshX, by the same conversion <see cref="FbxToMesh"/> runs.</summary>
    public FbxMeshConversion ConvertMesh(FbxModel model, FbxMeshOptions? options = null) =>
        FbxToMesh.ConvertModel(Scene, model.Node, options ?? new FbxMeshOptions());
}
