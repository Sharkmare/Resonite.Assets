namespace Resonite.Assets.Compression;

/// <summary>LZ4 high compression as the engine writes it: a port of lz4net's LZ4ps.LZ4Codec.Encode32HC (BSD-2-Clause).</summary>
public static class Lz4HighCompression
{
    public const int DefaultMaxAttempts = 256;

    private const int HashShift = 17;
    private const uint HashPrime = 2654435761;
    private const int MaxDistance = 65535;
    private const int MinMatch = 4;
    private const int LastLiterals = 5;
    private const int MatchFindLimit = 12;
    private const int OptimalMatch = 18;

    /// <summary>Encodes one chunk into output and returns its length, or -1 when it would not fit in output.</summary>
    public static int Encode(ReadOnlySpan<byte> source, Span<byte> output, int maxAttempts = DefaultMaxAttempts)
    {
        if (source.IsEmpty)
            return -1;
        var encoder = new Encoder(source.ToArray(), output.Length, maxAttempts);
        int length = encoder.Compress();
        if (length < 0)
            return -1;
        encoder.Output.AsSpan(0, length).CopyTo(output);
        return length;
    }

    private static int Hash(byte[] source, int position) =>
        (int)((uint)(source[position] | source[position + 1] << 8 | source[position + 2] << 16 | source[position + 3] << 24) * HashPrime >> HashShift);

    private static bool SameFour(byte[] source, int first, int second) =>
        source[first] == source[second] && source[first + 1] == source[second + 1]
        && source[first + 2] == source[second + 2] && source[first + 3] == source[second + 3];

    private sealed class Encoder(byte[] source, int outputLimit, int maxAttempts)
    {
        /// <summary>Longer than the limit: a long match's length bytes are checked only once the whole chunk is written.</summary>
        public readonly byte[] Output = new byte[outputLimit + source.Length / 255 + 16];
        private readonly int end = source.Length;
        private readonly int lastLiterals = source.Length - LastLiterals;
        private readonly int[] hashTable = new int[1 << (32 - HashShift)];
        private readonly ushort[] chainTable = CreateChainTable();
        private int nextToUpdate = 1;
        private int written;

        private static ushort[] CreateChainTable()
        {
            var table = new ushort[65536];
            Array.Fill(table, ushort.MaxValue);
            return table;
        }

        private void Insert(int position)
        {
            int index = nextToUpdate;
            for (; index < position; index++)
            {
                int slot = Hash(source, index);
                chainTable[index & 0xFFFF] = (ushort)Math.Min(index - hashTable[slot], MaxDistance);
                hashTable[slot] = index;
            }
            nextToUpdate = index;
        }

        private int CommonLength(int forward, int backward)
        {
            int start = forward;
            while (forward < lastLiterals && source[forward] == source[backward])
            {
                forward++;
                backward++;
            }
            return forward - start;
        }

        private int FindBestMatch(int position, ref int match)
        {
            int attempts = maxAttempts;
            int repeatLength = 0, longest = 0, repeatDelta = 0;
            Insert(position);
            int candidate = hashTable[Hash(source, position)];
            if (candidate >= position - 4)
            {
                if (SameFour(source, candidate, position))
                {
                    repeatDelta = position - candidate;
                    repeatLength = longest = CommonLength(position + 4, candidate + 4) + 4;
                    match = candidate;
                }
                candidate -= chainTable[candidate & 0xFFFF];
            }
            while (candidate >= position - MaxDistance && attempts != 0)
            {
                attempts--;
                if (source[candidate + longest] == source[position + longest] && SameFour(source, candidate, position))
                {
                    int length = CommonLength(position + 4, candidate + 4) + 4;
                    if (length > longest)
                    {
                        longest = length;
                        match = candidate;
                    }
                }
                candidate -= chainTable[candidate & 0xFFFF];
            }
            if (repeatLength != 0)
            {
                int index = position;
                int stop = position + repeatLength - 3;
                for (; index < stop - repeatDelta; index++)
                    chainTable[index & 0xFFFF] = (ushort)repeatDelta;
                do
                {
                    chainTable[index & 0xFFFF] = (ushort)repeatDelta;
                    hashTable[Hash(source, index)] = index;
                    index++;
                }
                while (index < stop);
                nextToUpdate = stop;
            }
            return longest;
        }

        private int FindWiderMatch(int position, int startLimit, int longest, ref int match, ref int start)
        {
            int attempts = maxAttempts;
            int backReach = position - startLimit;
            Insert(position);
            int candidate = hashTable[Hash(source, position)];
            while (candidate >= position - MaxDistance && attempts != 0)
            {
                attempts--;
                if (source[startLimit + longest] == source[candidate - backReach + longest] && SameFour(source, candidate, position))
                {
                    int forwardEnd = position + 4 + CommonLength(position + 4, candidate + 4);
                    int backward = candidate;
                    int begin = position;
                    while (begin > startLimit && backward > 0 && source[begin - 1] == source[backward - 1])
                    {
                        begin--;
                        backward--;
                    }
                    if (forwardEnd - begin > longest)
                    {
                        longest = forwardEnd - begin;
                        match = backward;
                        start = begin;
                    }
                }
                candidate -= chainTable[candidate & 0xFFFF];
            }
            return longest;
        }

        /// <summary>Writes one sequence and moves position past it; false when the output would pass its limit.</summary>
        private bool EncodeSequence(ref int position, ref int anchor, int matchLength, int match)
        {
            int literalLength = position - anchor;
            int token = written++;
            if (written + literalLength + 8 + (literalLength >> 8) > outputLimit)
                return false;
            int remaining;
            if (literalLength >= 15)
            {
                Output[token] = 240;
                for (remaining = literalLength - 15; remaining > 254; remaining -= 255)
                    Output[written++] = 255;
                Output[written++] = (byte)remaining;
            }
            else
            {
                Output[token] = (byte)(literalLength << 4);
            }
            source.AsSpan(anchor, literalLength).CopyTo(Output.AsSpan(written));
            written += literalLength;
            int distance = position - match;
            Output[written++] = (byte)distance;
            Output[written++] = (byte)(distance >> 8);
            remaining = matchLength - MinMatch;
            if (written + 6 + (literalLength >> 8) > outputLimit)
                return false;
            if (remaining >= 15)
            {
                Output[token] += 15;
                for (remaining -= 15; remaining > 509; remaining -= 510)
                {
                    Output[written++] = 255;
                    Output[written++] = 255;
                }
                if (remaining > 254)
                {
                    remaining -= 255;
                    Output[written++] = 255;
                }
                Output[written++] = (byte)remaining;
            }
            else
            {
                Output[token] += (byte)remaining;
            }
            position += matchLength;
            anchor = position;
            return true;
        }

        /// <summary>The match-selection loop of LZ4_compressHCCtx_32, step for step, then the last literals.</summary>
        public int Compress()
        {
            int matchLimit = end - MatchFindLimit;
            int position = 1, anchor = 0;
            int match = 0, start = 0, matchPosition = 0, start2 = 0, matchPosition2 = 0;
            while (position < matchLimit)
            {
                int length = FindBestMatch(position, ref match);
                if (length == 0)
                {
                    position++;
                    continue;
                }
                int savedPosition = position, savedMatch = match, savedLength = length;
                while (true)
                {
                    int length2 = position + length < matchLimit
                        ? FindWiderMatch(position + length - 2, position + 1, length, ref matchPosition, ref start)
                        : length;
                    if (length2 == length)
                    {
                        if (!EncodeSequence(ref position, ref anchor, length, match))
                            return -1;
                        break;
                    }
                    if (savedPosition < position && start < position + savedLength)
                    {
                        position = savedPosition;
                        match = savedMatch;
                        length = savedLength;
                    }
                    if (start - position < 3)
                    {
                        length = length2;
                        position = start;
                        match = matchPosition;
                        continue;
                    }
                    int length3;
                    bool overlapsThird = false;
                    while (true)
                    {
                        if (start - position < OptimalMatch)
                        {
                            int newLength = Math.Min(length, OptimalMatch);
                            if (position + newLength > start + length2 - 4)
                                newLength = start - position + length2 - 4;
                            int correction = newLength - (start - position);
                            if (correction > 0)
                            {
                                start += correction;
                                matchPosition += correction;
                                length2 -= correction;
                            }
                        }
                        length3 = start + length2 < matchLimit
                            ? FindWiderMatch(start + length2 - 3, start, length2, ref matchPosition2, ref start2)
                            : length2;
                        if (length3 == length2)
                            break;
                        if (start2 < position + length + 3)
                        {
                            if (start2 < position + length)
                            {
                                start = start2;
                                matchPosition = matchPosition2;
                                length2 = length3;
                                continue;
                            }
                            overlapsThird = true;
                            break;
                        }
                        if (start < position + length)
                        {
                            if (start - position < 15)
                            {
                                if (length > OptimalMatch)
                                    length = OptimalMatch;
                                if (position + length > start + length2 - 4)
                                    length = start - position + length2 - 4;
                                int correction = length - (start - position);
                                if (correction > 0)
                                {
                                    start += correction;
                                    matchPosition += correction;
                                    length2 -= correction;
                                }
                            }
                            else
                            {
                                length = start - position;
                            }
                        }
                        if (!EncodeSequence(ref position, ref anchor, length, match))
                            return -1;
                        position = start;
                        match = matchPosition;
                        length = length2;
                        start = start2;
                        matchPosition = matchPosition2;
                        length2 = length3;
                    }
                    if (!overlapsThird)
                    {
                        if (start < position + length)
                            length = start - position;
                        if (!EncodeSequence(ref position, ref anchor, length, match))
                            return -1;
                        position = start;
                        if (!EncodeSequence(ref position, ref anchor, length2, matchPosition))
                            return -1;
                        break;
                    }
                    if (start < position + length)
                    {
                        int overlap = position + length - start;
                        start += overlap;
                        matchPosition += overlap;
                        length2 -= overlap;
                        if (length2 < 4)
                        {
                            start = start2;
                            matchPosition = matchPosition2;
                            length2 = length3;
                        }
                    }
                    if (!EncodeSequence(ref position, ref anchor, length, match))
                        return -1;
                    position = start2;
                    match = matchPosition2;
                    length = length3;
                    savedPosition = start;
                    savedMatch = matchPosition;
                    savedLength = length2;
                }
            }
            int lastLength = end - anchor;
            if ((long)written + lastLength + 1 + (lastLength + 255 - 15) / 255 > outputLimit)
                return -1;
            if (lastLength >= 15)
            {
                Output[written++] = 240;
                int remaining;
                for (remaining = lastLength - 15; remaining > 254; remaining -= 255)
                    Output[written++] = 255;
                Output[written++] = (byte)remaining;
            }
            else
            {
                Output[written++] = (byte)(lastLength << 4);
            }
            source.AsSpan(anchor, lastLength).CopyTo(Output.AsSpan(written));
            return written + lastLength;
        }
    }
}
