namespace Resonite.Assets.Textures;

public static partial class GifFormat
{
    private const int MaxCodeBits = 12;
    private const int MaxCodes = 1 << MaxCodeBits;
    private const int MinimumCodeSize = 2;
    private const int MaximumCodeSize = 8;

    /// <summary>Expands GIF's LZW codes into palette indices and refuses data that ends early.</summary>
    private static byte[] DecodeLzw(ReadOnlySpan<byte> codes, int minimumCodeSize, int pixelCount, int frameIndex)
    {
        if (minimumCodeSize is < MinimumCodeSize or > MaximumCodeSize)
            throw new InvalidDataException($"Frame {frameIndex} has LZW minimum code size {minimumCodeSize}, not {MinimumCodeSize} to {MaximumCodeSize}.");
        int clearCode = 1 << minimumCodeSize, endCode = clearCode + 1;
        var prefix = new ushort[MaxCodes];
        var suffix = new byte[MaxCodes];
        var stack = new byte[MaxCodes + 1];
        var output = new byte[pixelCount];
        int written = 0, nextCode = endCode + 1, codeSize = minimumCodeSize + 1, previous = -1, first = 0;
        int bitBuffer = 0, bitCount = 0, position = 0;
        while (written < pixelCount)
        {
            while (bitCount < codeSize && position < codes.Length)
            {
                bitBuffer |= codes[position++] << bitCount;
                bitCount += 8;
            }
            if (bitCount < codeSize) break;
            int code = bitBuffer & ((1 << codeSize) - 1);
            bitBuffer >>= codeSize;
            bitCount -= codeSize;
            if (code == clearCode)
            {
                nextCode = endCode + 1;
                codeSize = minimumCodeSize + 1;
                previous = -1;
                continue;
            }
            if (code == endCode) break;
            if (previous < 0)
            {
                if (code >= clearCode) throw new InvalidDataException($"Frame {frameIndex} starts a code run with the table code {code}.");
                output[written++] = (byte)code;
                first = previous = code;
                continue;
            }
            int current = code, stackSize = 0;
            if (code > nextCode || code == nextCode && nextCode >= MaxCodes)
                throw new InvalidDataException($"Frame {frameIndex} uses LZW code {code} where the table ends at {nextCode}.");
            if (code == nextCode)
            {
                stack[stackSize++] = (byte)first;
                code = previous;
            }
            while (code >= clearCode)
            {
                stack[stackSize++] = suffix[code];
                code = prefix[code];
            }
            first = code;
            stack[stackSize++] = (byte)code;
            while (stackSize > 0 && written < pixelCount) output[written++] = stack[--stackSize];
            if (nextCode < MaxCodes)
            {
                prefix[nextCode] = (ushort)previous;
                suffix[nextCode] = (byte)first;
                nextCode++;
                if (nextCode == 1 << codeSize && codeSize < MaxCodeBits) codeSize++;
            }
            previous = current;
        }
        if (written < pixelCount)
            throw new InvalidDataException($"Frame {frameIndex} has image data for {written} of its {pixelCount} pixels.");
        return output;
    }
}
