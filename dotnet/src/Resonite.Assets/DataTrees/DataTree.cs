namespace Resonite.Assets.DataTrees;

public abstract class DataTreeNode;

public sealed class DataTreeDictionary : DataTreeNode
{
    public OrderedDictionary<string, DataTreeNode> Children { get; } = new(StringComparer.Ordinal);

    public DataTreeNode this[string key]
    {
        get => Children[key];
        set => Children[key] = value;
    }

    public void Add(string key, DataTreeNode value) => Children.Add(key, value);

    public bool TryGet(string key, out DataTreeNode value) => Children.TryGetValue(key, out value!);
}

public sealed class DataTreeList : DataTreeNode
{
    public List<DataTreeNode> Children { get; } = [];

    public void Add(DataTreeNode value) => Children.Add(value);
}

// int and long stay apart so a tree rewrites to the same BSON; the engine reads every integer as long.
public sealed class DataTreeValue : DataTreeNode
{
    public DataTreeValue(object? value)
    {
        if (value is not (null or bool or int or long or double or string or DateTime or byte[]))
            throw new ArgumentException($"{value.GetType().Name} is not a data tree value type.", nameof(value));
        Value = value;
    }

    public object? Value { get; }

    public bool IsNull => Value is null;

    public static DataTreeValue Null { get; } = new(null);

    public override string ToString() => Value?.ToString() ?? "null";
}
