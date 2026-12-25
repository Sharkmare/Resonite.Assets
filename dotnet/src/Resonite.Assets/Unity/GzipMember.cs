using System.Buffers.Binary;
using System.IO.Compression;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Unity;

// GZipStream takes a cut stream as whole, so the trailer of the one member is checked here.
internal sealed class GzipMember : ForwardReadStream
{
    public const string TrailerRefusal =
        "the gzip stream does not end with the trailer of its one member: it is cut short, its CRC or length is wrong, or more data follows.";

    private readonly TailKeepingStream compressed;
    private readonly GZipStream inflater;
    private uint crc;
    private long length;

    public GzipMember(Stream source)
    {
        compressed = new TailKeepingStream(source);
        inflater = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
    }

    /// <summary>Reads what is left to the end and checks the trailer against every byte read.</summary>
    public void ReadToEndAndCheckTrailer(string source)
    {
        CopyTo(Null);
        ReadOnlySpan<byte> trailer = compressed.Tail;
        bool whole = compressed.Total >= TailKeepingStream.TrailerLength
            && BinaryPrimitives.ReadUInt32LittleEndian(trailer) == crc
            && BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]) == unchecked((uint)length);
        if (!whole)
            throw new InvalidDataException($"{source}: {TrailerRefusal}");
    }

    public override int Read(Span<byte> buffer)
    {
        int read = inflater.Read(buffer);
        crc = Crc32.Append(crc, buffer[..read]);
        length += read;
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inflater.Dispose();
        base.Dispose(disposing);
    }

    private sealed class TailKeepingStream(Stream source) : ForwardReadStream
    {
        public const int TrailerLength = 8;
        private readonly byte[] tail = new byte[TrailerLength];

        public long Total { get; private set; }
        public ReadOnlySpan<byte> Tail => tail;

        public override int Read(Span<byte> buffer)
        {
            int read = source.Read(buffer);
            ReadOnlySpan<byte> bytes = buffer[..read];
            if (bytes.Length >= TrailerLength)
            {
                bytes[^TrailerLength..].CopyTo(tail);
            }
            else
            {
                tail.AsSpan(bytes.Length).CopyTo(tail);
                bytes.CopyTo(tail.AsSpan(TrailerLength - bytes.Length));
            }
            Total += read;
            return read;
        }
    }
}
