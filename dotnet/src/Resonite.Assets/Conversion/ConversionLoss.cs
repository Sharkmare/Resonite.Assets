namespace Resonite.Assets.Conversion;

// Count is in the unit the conversion documents for that loss name (vertices, primitives, attributes).
public sealed record ConversionLoss(string Name, int Count);

public sealed class LossRefusedException(IReadOnlyList<ConversionLoss> losses)
    : Exception("The output cannot hold everything in the input: " + string.Join(", ", losses.Select(loss => $"{loss.Name} ({loss.Count})")) + ".")
{
    public IReadOnlyList<ConversionLoss> Losses { get; } = losses;
}

public sealed class LossLedger(IEnumerable<string> knownNames, IEnumerable<string> allowedNames)
{
    private readonly HashSet<string> known = [.. knownNames];
    private readonly HashSet<string> allowed = Validated(knownNames, allowedNames);
    private readonly Dictionary<string, int> counts = [];

    public bool IsAllowed(string name) => allowed.Contains(name);

    public void Add(string name, int count = 1)
    {
        if (!known.Contains(name))
            throw new InvalidOperationException($"Loss '{name}' is not one this conversion defines.");
        if (count > 0)
            counts[name] = counts.GetValueOrDefault(name) + count;
    }

    public IReadOnlyList<ConversionLoss> Losses => [.. counts.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => new ConversionLoss(entry.Key, entry.Value))];

    // Every loss is returned; the conversion is refused when any of them was not allowed.
    public IReadOnlyList<ConversionLoss> RequireAllowed()
    {
        IReadOnlyList<ConversionLoss> losses = Losses;
        if (losses.Any(loss => !allowed.Contains(loss.Name)))
            throw new LossRefusedException(losses);
        return losses;
    }

    private static HashSet<string> Validated(IEnumerable<string> knownNames, IEnumerable<string> allowedNames)
    {
        var known = new HashSet<string>(knownNames);
        string[] unknown = [.. allowedNames.Where(name => !known.Contains(name))];
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown loss name: {string.Join(", ", unknown)}. This conversion defines: {string.Join(", ", known.Order(StringComparer.Ordinal))}.");
        return [.. allowedNames];
    }
}
