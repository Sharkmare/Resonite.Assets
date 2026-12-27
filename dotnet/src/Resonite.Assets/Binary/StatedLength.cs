namespace Resonite.Assets.Binary;

// A stated length sizes a buffer only when the stored bytes make it believable.
internal static class StatedLength
{
    private const long Expansion = 64;
    private const int Unchecked = 1 << 22;

    public static int Capacity(long stated, long storedBytes) =>
        stated <= Math.Max(Unchecked, Expansion * storedBytes) && stated < Array.MaxLength ? (int)stated : Unchecked;

    public static byte[] Exact(this MemoryStream buffer) => buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();

    public static MemoryStream Remaining(this Stream input)
    {
        var stored = new MemoryStream(input.CanSeek ? (int)Math.Clamp(input.Length - input.Position, 0, Array.MaxLength) : 0);
        input.CopyTo(stored);
        return stored;
    }
}
