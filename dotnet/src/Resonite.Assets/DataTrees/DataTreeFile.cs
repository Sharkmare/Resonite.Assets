using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;

namespace Resonite.Assets.DataTrees;

// Elements.Core DataTreeConverter.Compression, whose None member names no file the engine reads.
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
        StagedFile.Write(path, staged =>
        {
            using FileStream file = File.Create(staged);
            Write(file, root, compression);
        });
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
        if (version < Version)
            throw new InvalidDataException($"FrDT version {version} at byte {MagicBytes.Length} is not the supported {Version}.");
        ulong stated = reader.ReadVarUInt();
        if (stated > (ulong)DataTreeCompression.Brotli)
            throw new NotSupportedException($"The engine reads no data tree stored as {stated}.");
        compression = (DataTreeCompression)stated;
        return true;
    }

    // Brotli stores no length, but BSON opens with its own, which bounds what is kept.
    private static byte[] DecompressBrotli(Stream input)
    {
        using MemoryStream stored = input.Remaining();
        ReadOnlySpan<byte> source = stored.GetBuffer().AsSpan(0, (int)stored.Length);

        using var decoder = new BrotliDecoder();
        using var bson = new MemoryStream();
        var chunk = new byte[1 << 16];
        long total = 0;
        int? length = null;
        OperationStatus status;
        do
        {
            status = decoder.Decompress(source, chunk, out int consumed, out int written);
            source = source[consumed..];
            if (status == OperationStatus.InvalidData)
                throw new InvalidDataException("Brotli stream does not decode.");
            if (status == OperationStatus.NeedMoreData && source.IsEmpty)
                throw new InvalidDataException("Brotli stream does not decode: it is cut short.");
            total += written;
            bson.Write(chunk, 0, length is int known ? (int)Math.Clamp(known - bson.Length, 0, written) : written);
            if (length is null && bson.Length >= sizeof(int))
            {
                length = BinaryPrimitives.ReadInt32LittleEndian(bson.GetBuffer());
                if (length < sizeof(int))
                    throw new InvalidDataException($"BSON document length {length} is shorter than its own prefix.");
                bson.SetLength(Math.Min(bson.Length, length.Value));
                bson.Capacity = Math.Max((int)bson.Length, StatedLength.Capacity(length.Value, stored.Length));
            }
        }
        while (status != OperationStatus.Done);

        if (!source.IsEmpty)
            throw new InvalidDataException($"Brotli stream does not decode: {source.Length} bytes follow its end.");
        if (length is null)
            throw new EndOfStreamException("Unable to read beyond the end of the stream.");
        if (total < length)
            throw new InvalidDataException($"BSON document length {length} runs past the {total} bytes the Brotli stream holds.");
        if (total > length)
            throw new InvalidDataException($"{total - length} bytes follow the BSON document.");
        return bson.Exact();
    }
}
