using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;

namespace Resonite.Assets.DataTrees;

// Elements.Core DataTreeConverter.Compression. None is part of the enum but the engine reads no such file.
public enum DataTreeCompression
{
    None,
    Lz4,
    Lzma,
    Brotli,
}

public static class DataTreeFile
{
    public const string Magic = "FrDT";
    public const int Version = 0;
    public const int BrotliQuality = 9;

    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(Magic);

    public static DataTreeDictionary Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Read(file, HeaderlessCompressionFor(path));
    }

    public static DataTreeDictionary Read(Stream input, DataTreeCompression? headerlessCompression = null)
    {
        byte[] bson = ReadBson(input, headerlessCompression, out _);
        return (DataTreeDictionary)Bson.Read(bson);
    }

    public static byte[] ReadBson(Stream input, DataTreeCompression? headerlessCompression, out DataTreeCompression compression)
    {
        if (!TryReadHeader(input, out compression))
        {
            compression = headerlessCompression
                ?? throw new InvalidDataException("No FrDT header, and no compression was given for a headerless file.");
        }
        return compression switch
        {
            DataTreeCompression.Lz4 => Lz4Chunks.Decompress(input),
            DataTreeCompression.Lzma => LzmaEnvelope.Decompress(input),
            DataTreeCompression.Brotli => DecompressBrotli(input),
            _ => throw new NotSupportedException($"The engine reads no data tree stored as {compression}."),
        };
    }

    public static void Write(string path, DataTreeDictionary root, DataTreeCompression compression = DataTreeCompression.Brotli)
    {
        using FileStream file = File.Create(path);
        Write(file, root, compression);
    }

    public static byte[] ToArray(DataTreeDictionary root, DataTreeCompression compression = DataTreeCompression.Brotli)
    {
        using var buffer = new MemoryStream();
        Write(buffer, root, compression);
        return buffer.ToArray();
    }

    public static void Write(Stream output, DataTreeDictionary root, DataTreeCompression compression = DataTreeCompression.Brotli)
        => WriteBson(output, Bson.Write(root), compression);

    public static void WriteBson(Stream output, ReadOnlySpan<byte> bson, DataTreeCompression compression)
    {
        using (var header = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            header.Write(MagicBytes);
            header.Write(Version);
            header.WriteVarUInt((ulong)compression);
        }
        switch (compression)
        {
            case DataTreeCompression.Lz4:
                Lz4Chunks.Compress(bson, output);
                break;
            case DataTreeCompression.Lzma:
                LzmaEnvelope.Compress(bson, output);
                break;
            case DataTreeCompression.Brotli:
                using (var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = BrotliQuality }, leaveOpen: true))
                    brotli.Write(bson);
                break;
            default:
                throw new NotSupportedException($"The engine reads no data tree stored as {compression}.");
        }
    }

    public static DataTreeCompression? HeaderlessCompressionFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".lz4bson" => DataTreeCompression.Lz4,
        ".7zbson" => DataTreeCompression.Lzma,
        ".brson" => DataTreeCompression.Brotli,
        _ => null,
    };

    private static bool TryReadHeader(Stream input, out DataTreeCompression compression)
    {
        long start = input.Position;
        Span<byte> magic = stackalloc byte[MagicBytes.Length];
        compression = DataTreeCompression.None;
        if (input.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length || !magic.SequenceEqual(MagicBytes))
        {
            input.Position = start;
            return false;
        }
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        int version = reader.ReadInt32();
        if (version > Version)
            throw new NotSupportedException($"FrDT version {version} is newer than the supported {Version}.");
        compression = (DataTreeCompression)reader.ReadVarUInt();
        return true;
    }

    // Brotli carries no raw length, but the BSON document opens with its own, so the buffer is allocated once at its final size. A saved world's tree runs to a gigabyte; growing a MemoryStream to that costs three.
    private static byte[] DecompressBrotli(Stream input)
    {
        using var brotli = new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true);
        Span<byte> lengthPrefix = stackalloc byte[sizeof(int)];
        brotli.ReadExactly(lengthPrefix);
        int length = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (length < lengthPrefix.Length)
            throw new InvalidDataException($"BSON document length {length} is shorter than its own prefix.");
        var bson = new byte[length];
        lengthPrefix.CopyTo(bson);
        brotli.ReadExactly(bson.AsSpan(lengthPrefix.Length));
        return bson;
    }
}
