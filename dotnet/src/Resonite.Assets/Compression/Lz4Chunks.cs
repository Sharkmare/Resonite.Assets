using K4os.Compression.LZ4;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Compression;

public static class Lz4Chunks
{
    public const int ChunkBytes = 1 << 20;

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
        while (TryReadChunkFlags(input, reader, out ChunkFlags flags))
        {
            if ((flags & ChunkFlags.PassMask) != 0)
                throw new InvalidDataException($"LZ4 chunk flags {(int)flags} ask for multiple passes, which LZ4Stream does not read.");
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
            var raw = new byte[rawLength];
            int decoded = LZ4Codec.Decode(stored, raw);
            if (decoded != rawLength)
                throw new InvalidDataException($"LZ4 chunk decodes to {decoded} bytes, its header says {rawLength}.");
            output.Write(raw);
        }
        return output.ToArray();
    }

    /// <summary>LZ4Stream gives the encoder an output as long as the chunk and stores the chunk raw when it does not fit.</summary>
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

    private static bool TryReadChunkFlags(Stream input, BinaryReader reader, out ChunkFlags flags)
    {
        int first = input.ReadByte();
        if (first < 0)
        {
            flags = ChunkFlags.None;
            return false;
        }
        ulong value = (ulong)(first & 0x7F);
        if ((first & 0x80) != 0)
            value |= reader.ReadVarUInt() << 7;
        flags = (ChunkFlags)value;
        return true;
    }
}
