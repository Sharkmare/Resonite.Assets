namespace Resonite.Assets.Values;

public readonly partial record struct Color32
{
    // Elements.Core color32.FromHexCode: 3, 4, 6 or 8 hex digits after an optional '#', each short digit doubled.
    public static bool TryParseHex(ReadOnlySpan<char> text, out Color32 color, byte defaultAlpha = byte.MaxValue)
    {
        color = default;
        ReadOnlySpan<char> digits = text.Trim();
        if (digits.StartsWith('#'))
            digits = digits[1..];
        int width = digits.Length is 3 or 4 ? 1 : digits.Length is 6 or 8 ? 2 : 0;
        if (width == 0)
            return false;
        Span<byte> channels = [0, 0, 0, defaultAlpha];
        for (int index = 0; index < digits.Length / width; index++)
        {
            int value = 0;
            foreach (char digit in digits.Slice(index * width, width))
            {
                if (!char.IsAsciiHexDigit(digit))
                    return false;
                value = value * 16 + (digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10);
            }
            channels[index] = (byte)(width == 1 ? value * 17 : value);
        }
        color = new Color32(channels[0], channels[1], channels[2], channels[3]);
        return true;
    }
}
