namespace Resonite.Assets.Unity;

/// <summary>A vector as a file wrote it, with W only for a rotation.</summary>
public sealed record UnityHumanVector(string X, string Y, string Z, string? W);

/// <summary>The rotation limits of one humanoid bone, kept as written.</summary>
public sealed record UnityHumanLimit(UnityHumanVector Min, UnityHumanVector Max, UnityHumanVector Value, string? Length, string? Modified);

/// <summary>One humanoid slot mapped onto the model's bone of that name.</summary>
public sealed record UnityHumanBone(string BoneName, string HumanName, UnityHumanLimit Limit);

/// <summary>One transform of the model's skeleton in its T-pose, with the parent when the file names it.</summary>
public sealed record UnityHumanSkeletonBone(
    string Name, string? ParentName, UnityHumanVector Position, UnityHumanVector Rotation, UnityHumanVector Scale, string? TransformModified);

/// <summary>The humanDescription of a ModelImporter .meta as written, null where a setting is absent.</summary>
public sealed class UnityHumanDescription
{
    public const string ImporterName = "ModelImporter";
    public const string DescriptionName = "humanDescription";

    private static readonly (string Name, string Key)[] SettingFields =
    [
        ("arm_twist", "armTwist"), ("fore_arm_twist", "foreArmTwist"), ("upper_leg_twist", "upperLegTwist"),
        ("leg_twist", "legTwist"), ("arm_stretch", "armStretch"), ("leg_stretch", "legStretch"),
        ("feet_spacing", "feetSpacing"), ("global_scale", "globalScale"), ("root_motion_bone_name", "rootMotionBoneName"),
        ("has_translation_dof", "hasTranslationDoF"), ("has_extra_root", "hasExtraRoot"),
        ("skeleton_has_parents", "skeletonHasParents"),
    ];

    private static readonly (string Name, string Key)[] ImporterFields =
        [("animation_type", "animationType"), ("avatar_setup", "avatarSetup"), ("copy_avatar", "copyAvatar")];

    public string Guid { get; private init; } = "";

    public string? SerializedVersion { get; private init; }

    public IReadOnlyList<KeyValuePair<string, string?>> Importer { get; private init; } = [];

    public IReadOnlyList<KeyValuePair<string, string?>> Settings { get; private init; } = [];

    public UnityHumanVector? RootMotionBoneRotation { get; private init; }

    public IReadOnlyList<UnityHumanBone> Human { get; private init; } = [];

    public IReadOnlyList<UnityHumanSkeletonBone> Skeleton { get; private init; } = [];

    public static UnityHumanDescription ReadFile(string path) =>
        Read(UnityFile.ReadMeta(File.ReadAllBytes(path), Path.GetFileName(path)), Path.GetFileName(path));

    /// <summary>The description of a .meta tree as <see cref="UnityFile.ReadMeta"/> returns it.</summary>
    public static UnityHumanDescription Read(UnityYamlNode meta, string source = "meta")
    {
        if (meta[ImporterName] is not UnityYamlMapping importer)
            throw new InvalidDataException($"{source}: holds no {ImporterName} section.");
        if (importer[DescriptionName] is not UnityYamlMapping description)
            throw new InvalidDataException($"{source}: {ImporterName} holds no {DescriptionName}.");
        if (meta["guid"]?.Text is not string guid || guid.Length == 0)
            throw new InvalidDataException($"{source}: holds no guid.");
        string where = $"{source}: {DescriptionName}";
        return new UnityHumanDescription
        {
            Guid = guid,
            SerializedVersion = Scalar(description, "serializedVersion", where),
            Importer = [.. ImporterFields.Select(field => new KeyValuePair<string, string?>(field.Name, Scalar(importer, field.Key, $"{source}: {ImporterName}")))],
            Settings = [.. SettingFields.Select(field => new KeyValuePair<string, string?>(field.Name, Scalar(description, field.Key, where)))],
            RootMotionBoneRotation = description["rootMotionBoneRotation"] is { } rotation ? Vector(rotation, "rootMotionBoneRotation", true, where) : null,
            Human = [.. Entries(description, "human", where).Select((entry, index) => HumanBone(entry, $"{where}.human[{index}]"))],
            Skeleton = [.. Entries(description, "skeleton", where).Select((entry, index) => SkeletonBone(entry, $"{where}.skeleton[{index}]"))],
        };
    }

    private static string? Scalar(UnityYamlNode scope, string key, string where) => scope[key] switch
    {
        null => null,
        UnityYamlScalar scalar => scalar.Value,
        _ => throw new InvalidDataException($"{where}.{key} is not a scalar."),
    };

    private static string RequiredScalar(UnityYamlNode scope, string key, string where) =>
        Scalar(scope, key, where) ?? throw new InvalidDataException($"{where} has no {key}.");

    private static IReadOnlyList<UnityYamlNode> Entries(UnityYamlNode description, string key, string where) => description[key] switch
    {
        null => [],
        UnityYamlSequence sequence when sequence.Items.All(item => item is UnityYamlMapping) => sequence.Items,
        _ => throw new InvalidDataException($"{where}.{key} is not a list of mappings."),
    };

    private static UnityHumanVector Vector(UnityYamlNode? node, string key, bool withW, string where)
    {
        if (node is not UnityYamlMapping)
            throw new InvalidDataException($"{where}.{key} is not a mapping.");
        string Component(string name) => Scalar(node, name, $"{where}.{key}") ?? throw new InvalidDataException($"{where}.{key} has no {name}.");
        return new UnityHumanVector(Component("x"), Component("y"), Component("z"), withW ? Component("w") : null);
    }

    private static UnityHumanBone HumanBone(UnityYamlNode entry, string where)
    {
        UnityYamlNode limit = entry["limit"] ?? throw new InvalidDataException($"{where} has no limit.");
        string limitWhere = $"{where}.limit";
        return new UnityHumanBone(
            RequiredScalar(entry, "boneName", where),
            RequiredScalar(entry, "humanName", where),
            new UnityHumanLimit(
                Vector(limit["min"], "min", false, limitWhere), Vector(limit["max"], "max", false, limitWhere),
                Vector(limit["value"], "value", false, limitWhere), Scalar(limit, "length", limitWhere), Scalar(limit, "modified", limitWhere)));
    }

    private static UnityHumanSkeletonBone SkeletonBone(UnityYamlNode entry, string where) => new(
        RequiredScalar(entry, "name", where), Scalar(entry, "parentName", where),
        Vector(entry["position"], "position", false, where), Vector(entry["rotation"], "rotation", true, where),
        Vector(entry["scale"], "scale", false, where), Scalar(entry, "transformModified", where));
}
