namespace Resonite.Assets.ImportChecks;

internal static class FindingNames
{
    public static void Name(Dictionary<string, int> counts, Dictionary<string, List<string>> names, string id, string name)
    {
        counts[id]++;
        names[id].Add(name);
    }
}
