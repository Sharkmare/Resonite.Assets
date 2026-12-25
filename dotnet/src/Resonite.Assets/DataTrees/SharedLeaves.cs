namespace Resonite.Assets.DataTrees;

// DataTreeValue cannot change, so one read hands out one instance for equal leaves.
internal sealed class SharedLeaves
{
    private const int Limit = 1 << 20;

    private static readonly DataTreeValue True = new(true);
    private static readonly DataTreeValue False = new(false);

    private readonly Dictionary<int, DataTreeValue> _int32 = [];
    private readonly Dictionary<long, DataTreeValue> _int64 = [];
    private readonly Dictionary<long, DataTreeValue> _doubles = [];

    public static DataTreeValue Of(bool value) => value ? True : False;

    public DataTreeValue Of(int value)
    {
        if (_int32.TryGetValue(value, out DataTreeValue? shared))
            return shared;
        var leaf = new DataTreeValue(value);
        if (_int32.Count < Limit)
            _int32[value] = leaf;
        return leaf;
    }

    public DataTreeValue Of(long value)
    {
        if (_int64.TryGetValue(value, out DataTreeValue? shared))
            return shared;
        var leaf = new DataTreeValue(value);
        if (_int64.Count < Limit)
            _int64[value] = leaf;
        return leaf;
    }

    public DataTreeValue Of(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        if (_doubles.TryGetValue(bits, out DataTreeValue? shared))
            return shared;
        var leaf = new DataTreeValue(value);
        if (_doubles.Count < Limit)
            _doubles[bits] = leaf;
        return leaf;
    }
}
