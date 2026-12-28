using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

/// <summary>The objects of an FBX document by id, with children in the order the file's connections list them.</summary>
internal sealed class FbxScene
{
    private readonly Dictionary<long, FbxNode> byId = [];
    private readonly Dictionary<long, List<long>> childrenOf = [];
    private readonly Dictionary<long, List<(long Child, string Property)>> propertiesOf = [];
    private readonly Dictionary<FbxNode, long> idOf = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<FbxNode> Objects { get; }

    public FbxScene(FbxDocument document)
    {
        Objects = document.Node("Objects")?.Children ?? [];
        foreach (FbxNode node in Objects)
        {
            if (node.Properties.Count == 0 || AsLong(node.Properties[0]) is not long id)
                continue;
            byId.TryAdd(id, node);
            idOf.TryAdd(node, id);
        }
        foreach (FbxNode connection in document.Node("Connections")?.Children ?? [])
        {
            if (connection.Name != "C" || connection.Properties.Count < 3)
                continue;
            if (AsLong(connection.Properties[1]) is not long child || AsLong(connection.Properties[2]) is not long parent)
                continue;
            if (!childrenOf.TryGetValue(parent, out List<long>? children))
                childrenOf[parent] = children = [];
            children.Add(child);
            if (Text(connection.Properties[0]) == "OP" && connection.Properties.Count >= 4 && Text(connection.Properties[3]) is string property)
            {
                if (!propertiesOf.TryGetValue(parent, out List<(long, string)>? connected))
                    propertiesOf[parent] = connected = [];
                connected.Add((child, property));
            }
        }
    }

    /// <summary>The objects connected to the scene root, id 0.</summary>
    public IEnumerable<FbxNode> RootChildren =>
        childrenOf.TryGetValue(0, out List<long>? children) ? children.Where(byId.ContainsKey).Select(child => byId[child]) : [];

    public FbxNode? Find(long id) => byId.TryGetValue(id, out FbxNode? node) ? node : null;

    public IEnumerable<FbxNode> Children(FbxNode node) =>
        idOf.TryGetValue(node, out long id) && childrenOf.TryGetValue(id, out List<long>? children)
            ? children.Where(byId.ContainsKey).Select(child => byId[child])
            : [];

    public IEnumerable<FbxNode> Children(FbxNode node, string name, string kind) =>
        Children(node).Where(child => child.Name == name && Kind(child) == kind);

    public IEnumerable<FbxNode> BlendShapeChannels(FbxNode geometry) =>
        Children(geometry, "Deformer", "BlendShape").SelectMany(deformer => Children(deformer, "Deformer", "BlendShapeChannel"));

    public IEnumerable<(FbxNode Child, string Property)> PropertyChildren(FbxNode node) =>
        idOf.TryGetValue(node, out long id) && propertiesOf.TryGetValue(id, out List<(long Child, string Property)>? connected)
            ? connected.Where(entry => byId.ContainsKey(entry.Child)).Select(entry => (byId[entry.Child], entry.Property))
            : [];

    public static double? NumberProperty(FbxNode node, string name) =>
        node.Child("Properties70")?.Children.FirstOrDefault(entry => entry.Name == "P" && entry.Properties.Count >= 5 && Text(entry.Properties[0]) == name) is { } property
            ? AsDouble(property.Properties[4])
            : null;

    // Binary files write "Name\0\x01Class", ASCII "Class::Name", and the import uses the Name part.
    public static string ObjectName(FbxNode node)
    {
        string full = node.Properties.Count > 1 ? Text(node.Properties[1]) ?? "" : "";
        int binary = full.IndexOf("\0\u0001", StringComparison.Ordinal);
        if (binary >= 0)
            return full[..binary];
        int ascii = full.IndexOf("::", StringComparison.Ordinal);
        return ascii >= 0 ? full[(ascii + 2)..] : full;
    }

    // Assimp keeps the class prefix of an empty name and calls a nameless channel or shape AnimMesh.
    public static string ImportedShapeName(FbxNode node)
    {
        string full = node.Properties.Count > 1 ? Text(node.Properties[1]) ?? "" : "";
        int binary = full.IndexOf("\0\u0001", StringComparison.Ordinal);
        if (binary >= 0)
            full = $"{full[(binary + 2)..]}::{full[..binary]}";
        if (full.Length == 0)
            return "AnimMesh";
        return ObjectName(node) is { Length: > 0 } name ? name : full;
    }

    public static string Kind(FbxNode node) => node.Properties.Count > 2 ? Text(node.Properties[2]) ?? "" : "";

    public static long? AsLong(FbxProperty property) => property.Value switch
    {
        long value => value,
        int value => value,
        short value => value,
        _ => null,
    };

    public static string? Text(FbxProperty property) => property.Value as string;

    public static double? AsDouble(FbxProperty property) => property.Value switch
    {
        double value => value,
        float value => value,
        long value => value,
        int value => value,
        short value => value,
        _ => null,
    };

    /// <summary>A three-number Properties70 property such as "Lcl Scaling", or null when the object lacks it.</summary>
    public static double[]? Vector3Property(FbxNode node, string name)
    {
        FbxNode? property = node.Child("Properties70")?.Children.FirstOrDefault(entry => entry.Name == "P" && entry.Properties.Count >= 7 && Text(entry.Properties[0]) == name);
        if (property is null)
            return null;
        double?[] values = [.. property.Properties.Skip(4).Take(3).Select(AsDouble)];
        return values.All(value => value is not null) ? [.. values.Select(value => value!.Value)] : throw new InvalidDataException($"Property '{name}' is not three numbers.");
    }

    public static string? Text(FbxNode? node) => node is { Properties.Count: > 0 } ? Text(node.Properties[0]) : null;

    public static long? Integer(FbxNode? node) => node is { Properties.Count: > 0 } ? AsLong(node.Properties[0]) : null;

    public static double[]? Doubles(FbxNode? node, string what)
    {
        if (node is null || node.Properties.Count == 0)
            return null;
        return node.Properties[0].Value switch
        {
            double[] values => RequireSingles(values, what),
            float[] values => [.. values.Select(value => (double)value)],
            long[] values => [.. values.Select(value => (double)value)],
            int[] values => [.. values.Select(value => (double)value)],
            _ => throw new InvalidDataException($"{what} is not a number array."),
        };
    }

    internal static bool OverflowsFloat(double value) => double.IsFinite(value) && float.IsInfinity((float)value);

    // A float would hold such a number as infinity.
    private static double[] RequireSingles(double[] values, string what)
    {
        int at = Array.FindIndex(values, OverflowsFloat);
        return at < 0 ? values : throw new InvalidDataException($"{what} value {at} is {NumberWords.Of(values[at])}, which does not fit a 32-bit float.");
    }

    public static int[]? Ints(FbxNode? node, string what)
    {
        if (node is null || node.Properties.Count == 0)
            return null;
        return node.Properties[0].Value switch
        {
            int[] values => values,
            long[] values when values.All(value => value is >= int.MinValue and <= int.MaxValue) => [.. values.Select(value => (int)value)],
            _ => throw new InvalidDataException($"{what} is not an integer array."),
        };
    }
}
