namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private const byte LosslessSignature = 0x2F;
    private const int LosslessHeaderBytes = 5;
    private const int MaxPrefixBits = 15;
    private const int FastTableBits = 8;
    private const int LiteralCodes = 256;
    private const int LengthCodes = 24;
    private const int DistanceCodes = 40;
    private const int MaxCacheBits = 11;
    private const int CodeLengthCodes = 19;
    private const int MaxDistanceCode = 120;
    private const uint CacheMultiplier = 0x1e35a7bd;
    private const uint OpaqueBlack = 0xFF000000;

    private static readonly int[] CodeLengthOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    private static readonly sbyte[] DistanceMap =
    [
        0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3, -1, 3, 3, 1, -3, 1, 2, 3, -2, 3,
        3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3, 3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0,
        1, 5, -1, 5, 5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1, -6, 1,
        2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1,
        4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4,
        -7, 4, 8, 1, 8, 2, 6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6, 8, 7,
    ];

    private sealed class LosslessBits(byte[] data, int start, int end)
    {
        private readonly int totalBits = (end - start) * 8;
        private ulong buffer;
        private int bufferedBits;
        private int position = start;
        private long consumedBits;

        public bool Overran => consumedBits > totalBits;

        public uint Peek(int count)
        {
            while (bufferedBits < count)
            {
                if (position < end) buffer |= (ulong)data[position] << bufferedBits;
                position++;
                bufferedBits += 8;
            }
            return (uint)(buffer & ((1UL << count) - 1));
        }

        public void Skip(int count)
        {
            buffer >>= count;
            bufferedBits -= count;
            consumedBits += count;
        }

        public uint Read(int count)
        {
            if (count == 0) return 0;
            uint value = Peek(count);
            Skip(count);
            if (Overran) throw new InvalidDataException("The lossless WebP data ends early.");
            return value;
        }
    }

    private sealed class PrefixCode
    {
        public int SingleSymbol = -1;
        public readonly int[] Counts = new int[MaxPrefixBits + 1];
        public int[] Symbols = [];
        public ushort[] Fast = new ushort[1 << FastTableBits];

        public static PrefixCode FromLengths(ReadOnlySpan<int> lengths)
        {
            var code = new PrefixCode();
            int used = 0, last = 0;
            for (int symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] == 0) continue;
                code.Counts[lengths[symbol]]++;
                used++;
                last = symbol;
            }
            if (used == 0) throw new InvalidDataException("A lossless WebP prefix code has no symbols.");
            if (used == 1)
            {
                code.SingleSymbol = last;
                return code;
            }
            long kraft = 0;
            for (int length = 1; length <= MaxPrefixBits; length++) kraft += (long)code.Counts[length] << (MaxPrefixBits - length);
            if (kraft != 1L << MaxPrefixBits) throw new InvalidDataException("A lossless WebP prefix code is not complete.");
            var offsets = new int[MaxPrefixBits + 2];
            for (int length = 1; length <= MaxPrefixBits; length++) offsets[length + 1] = offsets[length] + code.Counts[length];
            code.Symbols = new int[used];
            var next = (int[])offsets.Clone();
            for (int symbol = 0; symbol < lengths.Length; symbol++)
                if (lengths[symbol] != 0) code.Symbols[next[lengths[symbol]]++] = symbol;
            int canonical = 0, index = 0;
            for (int length = 1; length <= FastTableBits; length++)
            {
                for (int slot = 0; slot < code.Counts[length]; slot++)
                {
                    int reversed = ReverseBits(canonical + slot, length);
                    for (int fill = reversed; fill < 1 << FastTableBits; fill += 1 << length)
                        code.Fast[fill] = (ushort)(code.Symbols[index + slot] << 4 | length);
                }
                index += code.Counts[length];
                canonical = canonical + code.Counts[length] << 1;
            }
            return code;
        }

        public int Decode(LosslessBits bits)
        {
            if (SingleSymbol >= 0) return SingleSymbol;
            uint peeked = bits.Peek(MaxPrefixBits);
            ushort entry = Fast[peeked & ((1 << FastTableBits) - 1)];
            if (entry != 0)
            {
                bits.Skip(entry & 15);
                return entry >> 4;
            }
            int code = 0, first = 0, index = 0;
            for (int length = 1; length <= MaxPrefixBits; length++)
            {
                code |= (int)(peeked >> length - 1 & 1);
                int count = Counts[length];
                if (code - count < first)
                {
                    bits.Skip(length);
                    return Symbols[index + code - first];
                }
                index += count;
                first = first + count << 1;
                code <<= 1;
            }
            throw new InvalidDataException("A lossless WebP prefix code matched no symbol.");
        }

        private static int ReverseBits(int value, int count)
        {
            int reversed = 0;
            for (int bit = 0; bit < count; bit++) reversed |= (value >> bit & 1) << count - 1 - bit;
            return reversed;
        }
    }

    private sealed class PrefixGroup(PrefixCode green, PrefixCode red, PrefixCode blue, PrefixCode alpha, PrefixCode distance)
    {
        public readonly PrefixCode Green = green, Red = red, Blue = blue, Alpha = alpha, Distance = distance;
    }

    private enum TransformKind { Predictor = 0, CrossColor = 1, SubtractGreen = 2, ColourIndexing = 3 }

    private sealed record Transform(TransformKind Kind, int Bits, int Width, int Height, uint[] Data);

    /// <summary>Decodes a VP8L bitstream to ARGB, from its 5 byte header on.</summary>
    private static (uint[] Argb, int Width, int Height, bool AlphaHint) DecodeLossless(byte[] file, int start, int length)
    {
        if (length < LosslessHeaderBytes || file[start] != LosslessSignature)
            throw new InvalidDataException("The VP8L chunk does not start with its 0x2F signature.");
        var bits = new LosslessBits(file, start + 1, start + length);
        int width = (int)bits.Read(14) + 1, height = (int)bits.Read(14) + 1;
        bool alphaHint = bits.Read(1) != 0;
        uint version = bits.Read(3);
        if (version != 0) throw new InvalidDataException($"The VP8L version is {version}, not 0.");
        return (DecodeLosslessImage(bits, width, height), width, height, alphaHint);
    }

    /// <summary>Decodes a headerless image stream, as an ALPH chunk holds, with transforms and prefix groups.</summary>
    private static uint[] DecodeLosslessImage(LosslessBits bits, int width, int height)
    {
        var transforms = new List<Transform>();
        var seen = new HashSet<TransformKind>();
        int codedWidth = width;
        while (bits.Read(1) != 0)
        {
            var kind = (TransformKind)bits.Read(2);
            if (!seen.Add(kind)) throw new InvalidDataException($"The lossless WebP uses the {kind} transform twice.");
            switch (kind)
            {
                case TransformKind.Predictor:
                case TransformKind.CrossColor:
                    int tileBits = (int)bits.Read(3) + 2;
                    int tilesWide = DivideUp(codedWidth, 1 << tileBits), tilesHigh = DivideUp(height, 1 << tileBits);
                    transforms.Add(new Transform(kind, tileBits, codedWidth, height, DecodeSubImage(bits, tilesWide, tilesHigh)));
                    break;
                case TransformKind.SubtractGreen:
                    transforms.Add(new Transform(kind, 0, codedWidth, height, []));
                    break;
                default:
                    int tableSize = (int)bits.Read(8) + 1;
                    uint[] table = DecodeSubImage(bits, tableSize, 1);
                    for (int index = 1; index < table.Length; index++) table[index] = AddPixels(table[index], table[index - 1]);
                    int packBits = tableSize <= 2 ? 3 : tableSize <= 4 ? 2 : tableSize <= 16 ? 1 : 0;
                    transforms.Add(new Transform(kind, packBits, codedWidth, height, table));
                    codedWidth = DivideUp(codedWidth, 1 << packBits);
                    break;
            }
        }
        uint[] pixels = DecodeEntropyCoded(bits, codedWidth, height, topLevel: true);
        for (int index = transforms.Count - 1; index >= 0; index--) pixels = ApplyInverse(transforms[index], pixels);
        return pixels;
    }

    private static uint[] DecodeSubImage(LosslessBits bits, int width, int height) => DecodeEntropyCoded(bits, width, height, topLevel: false);

    private static uint[] DecodeEntropyCoded(LosslessBits bits, int width, int height, bool topLevel)
    {
        int cacheBits = 0;
        if (bits.Read(1) != 0)
        {
            cacheBits = (int)bits.Read(4);
            if (cacheBits is < 1 or > MaxCacheBits) throw new InvalidDataException($"The lossless WebP colour cache has {cacheBits} bits, not 1 to {MaxCacheBits}.");
        }
        int prefixBits = 0, groupCount = 1;
        uint[]? entropyImage = null;
        if (topLevel && bits.Read(1) != 0)
        {
            prefixBits = (int)bits.Read(3) + 2;
            entropyImage = DecodeSubImage(bits, DivideUp(width, 1 << prefixBits), DivideUp(height, 1 << prefixBits));
            foreach (uint entry in entropyImage) groupCount = Math.Max(groupCount, (int)(entry >> 8 & 0xFFFF) + 1);
        }
        int cacheSize = cacheBits == 0 ? 0 : 1 << cacheBits;
        var groups = new PrefixGroup[groupCount];
        for (int group = 0; group < groupCount; group++)
        {
            groups[group] = new PrefixGroup(
                ReadPrefixCode(bits, LiteralCodes + LengthCodes + cacheSize), ReadPrefixCode(bits, LiteralCodes), ReadPrefixCode(bits, LiteralCodes),
                ReadPrefixCode(bits, LiteralCodes), ReadPrefixCode(bits, DistanceCodes));
        }
        return DecodePixels(bits, width, height, groups, entropyImage, prefixBits, cacheBits);
    }

    private static PrefixCode ReadPrefixCode(LosslessBits bits, int alphabetSize)
    {
        var lengths = new int[alphabetSize];
        if (bits.Read(1) != 0)
        {
            int symbolCount = (int)bits.Read(1) + 1;
            bool firstIsEightBits = bits.Read(1) != 0;
            int first = (int)bits.Read(firstIsEightBits ? 8 : 1);
            if (first >= alphabetSize) throw new InvalidDataException("A simple lossless WebP prefix code names a symbol past its alphabet.");
            lengths[first] = 1;
            if (symbolCount == 2)
            {
                int second = (int)bits.Read(8);
                if (second >= alphabetSize) throw new InvalidDataException("A simple lossless WebP prefix code names a symbol past its alphabet.");
                lengths[second] = 1;
            }
            return PrefixCode.FromLengths(lengths);
        }
        var lengthCodeLengths = new int[CodeLengthCodes];
        int lengthCodeCount = (int)bits.Read(4) + 4;
        if (lengthCodeCount > CodeLengthCodes) throw new InvalidDataException("A lossless WebP prefix code gives too many code length codes.");
        for (int index = 0; index < lengthCodeCount; index++) lengthCodeLengths[CodeLengthOrder[index]] = (int)bits.Read(3);
        PrefixCode lengthCode = PrefixCode.FromLengths(lengthCodeLengths);
        int maxTokens = alphabetSize;
        if (bits.Read(1) != 0)
        {
            int lengthBits = 2 + 2 * (int)bits.Read(3);
            maxTokens = 2 + (int)bits.Read(lengthBits);
            if (maxTokens > alphabetSize) throw new InvalidDataException("A lossless WebP prefix code reads more symbols than its alphabet holds.");
        }
        int symbol = 0, previous = 8;
        while (symbol < alphabetSize && maxTokens-- > 0)
        {
            int token = lengthCode.Decode(bits);
            if (token < 16)
            {
                lengths[symbol++] = token;
                if (token != 0) previous = token;
                continue;
            }
            int repeat, value = 0;
            switch (token)
            {
                case 16:
                    repeat = 3 + (int)bits.Read(2);
                    value = previous;
                    break;
                case 17:
                    repeat = 3 + (int)bits.Read(3);
                    break;
                default:
                    repeat = 11 + (int)bits.Read(7);
                    break;
            }
            if (symbol + repeat > alphabetSize) throw new InvalidDataException("A lossless WebP prefix code repeats past its alphabet.");
            for (int count = 0; count < repeat; count++) lengths[symbol++] = value;
        }
        return PrefixCode.FromLengths(lengths);
    }

    private static uint[] DecodePixels(LosslessBits bits, int width, int height, PrefixGroup[] groups, uint[]? entropyImage, int prefixBits, int cacheBits)
    {
        var pixels = new uint[(long)width * height];
        uint[]? cache = cacheBits == 0 ? null : new uint[1 << cacheBits];
        int cacheShift = 32 - cacheBits;
        int tilesWide = entropyImage == null ? 0 : DivideUp(width, 1 << prefixBits), tileMask = (1 << prefixBits) - 1;
        int position = 0, x = 0, y = 0, total = pixels.Length;
        PrefixGroup group = groups[0];
        while (position < total)
        {
            if (entropyImage != null && (x & tileMask) == 0)
                group = groups[(int)(entropyImage[(y >> prefixBits) * tilesWide + (x >> prefixBits)] >> 8 & 0xFFFF)];
            int symbol = group.Green.Decode(bits);
            if (symbol < LiteralCodes)
            {
                uint red = (uint)group.Red.Decode(bits), blue = (uint)group.Blue.Decode(bits), alpha = (uint)group.Alpha.Decode(bits);
                uint argb = alpha << 24 | red << 16 | (uint)symbol << 8 | blue;
                pixels[position++] = argb;
                if (cache != null) cache[(int)(argb * CacheMultiplier >> cacheShift)] = argb;
                if (++x == width)
                {
                    x = 0;
                    y++;
                }
            }
            else if (symbol < LiteralCodes + LengthCodes)
            {
                int length = ReadPrefixValue(bits, symbol - LiteralCodes);
                int distanceSymbol = group.Distance.Decode(bits);
                int distanceCode = ReadPrefixValue(bits, distanceSymbol);
                int distance = DistanceFromCode(distanceCode, width);
                if (distance > position || position + length > total)
                    throw new InvalidDataException($"A lossless WebP back reference of {length} pixels at distance {distance} leaves the image at pixel {position}.");
                for (int copied = 0; copied < length; copied++)
                {
                    uint argb = pixels[position - distance];
                    pixels[position++] = argb;
                    if (cache != null) cache[(int)(argb * CacheMultiplier >> cacheShift)] = argb;
                }
                x += length;
                while (x >= width)
                {
                    x -= width;
                    y++;
                }
                if (position < total && entropyImage != null)
                    group = groups[(int)(entropyImage[(y >> prefixBits) * tilesWide + (x >> prefixBits)] >> 8 & 0xFFFF)];
            }
            else
            {
                if (cache == null || symbol - LiteralCodes - LengthCodes >= cache.Length)
                    throw new InvalidDataException($"A lossless WebP colour cache index {symbol - LiteralCodes - LengthCodes} has no cache behind it.");
                uint argb = cache[symbol - LiteralCodes - LengthCodes];
                pixels[position++] = argb;
                cache[(int)(argb * CacheMultiplier >> cacheShift)] = argb;
                if (++x == width)
                {
                    x = 0;
                    y++;
                }
            }
        }
        if (bits.Overran) throw new InvalidDataException("The lossless WebP data ends early.");
        return pixels;
    }

    private static int ReadPrefixValue(LosslessBits bits, int prefix)
    {
        if (prefix < 4) return prefix + 1;
        int extraBits = prefix - 2 >> 1, offset = 2 + (prefix & 1) << extraBits;
        return offset + (int)bits.Read(extraBits) + 1;
    }

    private static int DistanceFromCode(int code, int width)
    {
        if (code > MaxDistanceCode) return code - MaxDistanceCode;
        int distance = DistanceMap[(code - 1) * 2] + DistanceMap[(code - 1) * 2 + 1] * width;
        return Math.Max(distance, 1);
    }

    private static int DivideUp(int value, int divisor) => (value + divisor - 1) / divisor;

    private static uint AddPixels(uint left, uint right)
    {
        uint alphaGreen = (left & 0xFF00FF00u) + (right & 0xFF00FF00u);
        uint redBlue = (left & 0x00FF00FFu) + (right & 0x00FF00FFu);
        return alphaGreen & 0xFF00FF00u | redBlue & 0x00FF00FFu;
    }

    private static uint[] ApplyInverse(Transform transform, uint[] pixels)
    {
        switch (transform.Kind)
        {
            case TransformKind.SubtractGreen:
                for (int index = 0; index < pixels.Length; index++)
                {
                    uint pixel = pixels[index], green = pixel >> 8 & 0xFF;
                    pixels[index] = pixel & 0xFF00FF00u | (pixel >> 16 & 0xFF) + green << 16 & 0xFF0000u | (pixel & 0xFF) + green & 0xFFu;
                }
                return pixels;
            case TransformKind.CrossColor:
                InverseCrossColor(transform, pixels);
                return pixels;
            case TransformKind.Predictor:
                InversePredictor(transform, pixels);
                return pixels;
            default:
                return InverseColourIndexing(transform, pixels);
        }
    }

    private static int SignedProduct(sbyte factor, sbyte colour) => factor * colour >> 5;

    private static void InverseCrossColor(Transform transform, uint[] pixels)
    {
        int tilesWide = DivideUp(transform.Width, 1 << transform.Bits);
        for (int y = 0; y < transform.Height; y++)
        {
            for (int x = 0; x < transform.Width; x++)
            {
                uint element = transform.Data[(y >> transform.Bits) * tilesWide + (x >> transform.Bits)];
                sbyte greenToRed = (sbyte)(element & 0xFF), greenToBlue = (sbyte)(element >> 8 & 0xFF), redToBlue = (sbyte)(element >> 16 & 0xFF);
                uint pixel = pixels[y * transform.Width + x];
                sbyte green = (sbyte)(pixel >> 8 & 0xFF);
                int red = (int)(pixel >> 16 & 0xFF) + SignedProduct(greenToRed, green) & 0xFF;
                int blue = (int)(pixel & 0xFF) + SignedProduct(greenToBlue, green) + SignedProduct(redToBlue, (sbyte)red) & 0xFF;
                pixels[y * transform.Width + x] = pixel & 0xFF00FF00u | (uint)red << 16 | (uint)blue;
            }
        }
    }

    private static uint[] InverseColourIndexing(Transform transform, uint[] packed)
    {
        int width = transform.Width, height = transform.Height, packBits = transform.Bits;
        var output = new uint[(long)width * height];
        int packedWidth = DivideUp(width, 1 << packBits), bitsPerPixel = 8 >> packBits, mask = (1 << bitsPerPixel) - 1, tableSize = transform.Data.Length;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                uint green = packed[y * packedWidth + (x >> packBits)] >> 8 & 0xFF;
                int index = (int)(green >> bitsPerPixel * (x & (1 << packBits) - 1)) & mask;
                output[y * width + x] = index < tableSize ? transform.Data[index] : 0;
            }
        }
        return output;
    }

    private static void InversePredictor(Transform transform, uint[] pixels)
    {
        int width = transform.Width, height = transform.Height, bits = transform.Bits, tilesWide = DivideUp(width, 1 << bits);
        pixels[0] = AddPixels(pixels[0], OpaqueBlack);
        for (int x = 1; x < width; x++) pixels[x] = AddPixels(pixels[x], pixels[x - 1]);
        for (int y = 1; y < height; y++)
        {
            int row = y * width;
            pixels[row] = AddPixels(pixels[row], pixels[row - width]);
            for (int x = 1; x < width; x++)
            {
                int mode = (int)(transform.Data[(y >> bits) * tilesWide + (x >> bits)] >> 8 & 0xF);
                uint left = pixels[row + x - 1], top = pixels[row + x - width], topRight = pixels[row + x - width + 1], topLeft = pixels[row + x - width - 1];
                pixels[row + x] = AddPixels(pixels[row + x], Predict(mode, left, top, topRight, topLeft));
            }
        }
    }

    private static uint Predict(int mode, uint left, uint top, uint topRight, uint topLeft) => mode switch
    {
        1 => left,
        2 => top,
        3 => topRight,
        4 => topLeft,
        5 => Average(Average(left, topRight), top),
        6 => Average(left, topLeft),
        7 => Average(left, top),
        8 => Average(topLeft, top),
        9 => Average(top, topRight),
        10 => Average(Average(left, topLeft), Average(top, topRight)),
        11 => Select(left, top, topLeft),
        12 => ClampAddSubtractFull(left, top, topLeft),
        13 => ClampAddSubtractHalf(Average(left, top), topLeft),
        _ => OpaqueBlack,
    };

    private static uint Average(uint first, uint second) => (first & 0xFEFEFEFEu) / 2 + (second & 0xFEFEFEFEu) / 2 + (first & second & 0x01010101u);

    private static uint Select(uint left, uint top, uint topLeft)
    {
        int leftDistance = 0, topDistance = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int l = (int)(left >> shift & 0xFF), t = (int)(top >> shift & 0xFF), tl = (int)(topLeft >> shift & 0xFF);
            leftDistance += Math.Abs(t - tl);
            topDistance += Math.Abs(l - tl);
        }
        return leftDistance < topDistance ? left : top;
    }

    private static uint ClampAddSubtractFull(uint a, uint b, uint c)
    {
        uint result = 0;
        for (int shift = 0; shift < 32; shift += 8)
            result |= (uint)Math.Clamp((int)(a >> shift & 0xFF) + (int)(b >> shift & 0xFF) - (int)(c >> shift & 0xFF), 0, 255) << shift;
        return result;
    }

    private static uint ClampAddSubtractHalf(uint a, uint b)
    {
        uint result = 0;
        for (int shift = 0; shift < 32; shift += 8)
        {
            int first = (int)(a >> shift & 0xFF), second = (int)(b >> shift & 0xFF);
            result |= (uint)Math.Clamp(first + (first - second) / 2, 0, 255) << shift;
        }
        return result;
    }
}
