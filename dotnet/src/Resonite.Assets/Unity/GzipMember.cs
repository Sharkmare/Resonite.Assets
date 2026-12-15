using System.Buffers.Binary;
using System.IO.Compression;

namespace Resonite.Assets.Unity;

/// <summary>Exactly one gzip member, its trailer checked here as GZipStream takes a stream cut in it as whole.</summary>
internal sealed class GzipMember : Stream
{
    public const string TrailerRefusal =
        "the gzip stream does not end with the trailer of its one member: it is cut short, its CRC or length is wrong, or more data follows.";

    private readonly TailKeepingStream compressed;
    private readonly GZipStream inflater;
    private uint crc = Crc32.Initial;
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
            && BinaryPrimitives.ReadUInt32LittleEndian(trailer) == Crc32.Finish(crc)
            && BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]) == unchecked((uint)length);
        if (!whole)
            throw new InvalidDataException($"{source}: {TrailerRefusal}");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read = inflater.Read(buffer);
        crc = Crc32.Update(crc, buffer[..read]);
        length += read;
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inflater.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Passes a stream through, keeping the last eight bytes read: the trailer, once the stream has ended.</summary>
    private sealed class TailKeepingStream(Stream source) : Stream
    {
        public const int TrailerLength = 8;
        private readonly byte[] tail = new byte[TrailerLength];

        public long Total { get; private set; }
        public ReadOnlySpan<byte> Tail => tail;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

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

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>CRC-32 as gzip computes it: reflected polynomial 0xEDB88320, initial value and final XOR 0xFFFFFFFF.</summary>
    private static class Crc32
    {
        public const uint Initial = 0xFFFFFFFF;
        private static readonly uint[] Table = BuildTable();

        public static uint Update(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte value in bytes)
                crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        public static uint Finish(uint crc) => crc ^ 0xFFFFFFFF;

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint entry = 0; entry < table.Length; entry++)
            {
                uint value = entry;
                for (int bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
                table[entry] = value;
            }
            return table;
        }
    }
}
