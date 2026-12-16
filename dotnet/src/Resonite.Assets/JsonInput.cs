using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace Resonite.Assets;

/// <summary>The input rules every JSON reader shares, so all three languages refuse the same files.</summary>
internal static class JsonInput
{
    private static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

    /// <summary>Refuses a leading byte order mark, bytes that are not UTF-8, and a lone surrogate escape.</summary>
    public static void Validate(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.StartsWith(ByteOrderMark)) throw new InvalidDataException("JSON starts with a byte order mark.");
        if (!Utf8.IsValid(utf8Json)) throw new InvalidDataException("JSON is not valid UTF-8.");
        RequirePairedSurrogateEscapes(utf8Json);
    }

    public static JsonNode? ParseNode(byte[] utf8Json)
    {
        Validate(utf8Json);
        return JsonNode.Parse(utf8Json);
    }

    private static void RequirePairedSurrogateEscapes(ReadOnlySpan<byte> utf8Json)
    {
        int position = 0;
        while (true)
        {
            int backslash = utf8Json[position..].IndexOf((byte)'\\');
            if (backslash < 0) return;
            position += backslash;
            if (position + 1 >= utf8Json.Length) return;
            if (utf8Json[position + 1] != (byte)'u')
            {
                position += 2;
                continue;
            }
            int unit = ReadEscapedUnit(utf8Json, position);
            position += 6;
            if (unit is >= 0xDC00 and <= 0xDFFF) throw new InvalidDataException("JSON has a lone low surrogate escape.");
            if (unit is < 0xD800 or > 0xDBFF) continue;
            bool pairs = position + 1 < utf8Json.Length && utf8Json[position] == (byte)'\\' && utf8Json[position + 1] == (byte)'u'
                && ReadEscapedUnit(utf8Json, position) is >= 0xDC00 and <= 0xDFFF;
            if (!pairs) throw new InvalidDataException("JSON has a lone high surrogate escape.");
            position += 6;
        }
    }

    // The parser rejects a short or non-hex escape, so -1 here just lets it report that.
    private static int ReadEscapedUnit(ReadOnlySpan<byte> utf8Json, int backslash)
    {
        if (backslash + 6 > utf8Json.Length) return -1;
        int unit = 0;
        foreach (byte digit in utf8Json.Slice(backslash + 2, 4))
        {
            int value = digit switch { >= (byte)'0' and <= (byte)'9' => digit - '0', >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10, >= (byte)'A' and <= (byte)'F' => digit - 'A' + 10, _ => -1 };
            if (value < 0) return -1;
            unit = unit << 4 | value;
        }
        return unit;
    }
}
