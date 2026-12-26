using K4os.Compression.LZ4;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Compression;

public static class Lz4Chunks
{
    public const int ChunkBytes = 1 << 20;

    // One LZ4 sequence byte adds at most 255 bytes of output.
    private const long MaxExpansion = 255;
    private const long ExpansionSlack = 64;

    [Flags]
    private enum ChunkFlags
    {
        None = 0,
        Compressed = 1,
        HighCompression = 2,
        PassMask = ~(Compressed | HighCompression),
    }

    public static byte[] Decompress(Stream input)
    {
        using var output = new MemoryStream();
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        for (int chunkIndex = 0; TryReadChunkFlags(input, reader, out ulong stated); chunkIndex++)
        {
            var flags = (ChunkFlags)stated;
            if (stated > (ulong)(ChunkFlags.Compressed | ChunkFlags.HighCompression))
                throw new InvalidDataException($"LZ4 chunk flags {stated} ask for multiple passes, which LZ4Stream does not read.");
            int rawLength = reader.ReadVarCount();
            int storedLength = flags.HasFlag(ChunkFlags.Compressed) ? reader.ReadVarCount() : rawLength;
            byte[] stored = reader.ReadBytes(storedLength);
            if (stored.Length != storedLength)
                throw new EndOfStreamException("LZ4 chunk is cut short.");
            if (!flags.HasFlag(ChunkFlags.Compressed))
            {
                output.Write(stored);
                continue;
            }
            if (rawLength > MaxExpansion * (long)storedLength + ExpansionSlack)
                throw new InvalidDataException($"LZ4 chunk {chunkIndex} of {storedLength} stored bytes cannot decode to {rawLength} bytes.");
            var raw = new byte[rawLength];
            int decoded = LZ4Codec.Decode(stored, raw);
            if (decoded != rawLength)
                throw new InvalidDataException($"LZ4 chunk decodes to {decoded} bytes, its header says {rawLength}.");
            output.Write(raw);
        }
        return output.ToArray();
    }

    /// <summary>LZ4Stream stores a chunk raw when it does not fit in an output as long as itself.</summary>
    public static void Compress(ReadOnlySpan<byte> raw, Stream output)
    {
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        var compressed = new byte[Math.Min(raw.Length, ChunkBytes)];
        for (int start = 0; start < raw.Length; start += ChunkBytes)
        {
            ReadOnlySpan<byte> chunk = raw.Slice(start, Math.Min(ChunkBytes, raw.Length - start));
            int compressedLength = Lz4HighCompression.Encode(chunk, compressed.AsSpan(0, chunk.Length));
            if (compressedLength > 0 && compressedLength < chunk.Length)
            {
                writer.WriteVarUInt((ulong)(ChunkFlags.HighCompression | ChunkFlags.Compressed));
                writer.WriteVarUInt((ulong)chunk.Length);
                writer.WriteVarUInt((ulong)compressedLength);
                writer.Write(compressed, 0, compressedLength);
            }
            else
            {
                writer.WriteVarUInt((ulong)ChunkFlags.HighCompression);
                writer.WriteVarUInt((ulong)chunk.Length);
                writer.Write(chunk);
            }
        }
    }

    private static bool TryReadChunkFlags(Stream input, BinaryReader reader, out ulong flags)
    {
        flags = 0;
        int first = input.ReadByte();
        if (first < 0)
            return false;
        flags = (ulong)(first & 0x7F);
        if ((first & 0x80) != 0)
        {
            ulong rest = reader.ReadVarUInt();
            flags = rest > ulong.MaxValue >> 7 ? ulong.MaxValue : flags | rest << 7;
        }
        return true;
    }
}
