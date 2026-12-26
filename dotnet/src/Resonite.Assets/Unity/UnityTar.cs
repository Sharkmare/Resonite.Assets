using System.Text;
using Resonite.Assets.Binary;
using static Resonite.Assets.Binary.TextEncodings;

namespace Resonite.Assets.Unity;

internal enum UnityTarMemberKind
{
    RegularFile,
    Directory,
    Other,
}

internal sealed record UnityTarMember(string Name, UnityTarMemberKind Kind, string KindName, long Size);

/// <summary>A forward-only tar reader, as System.Formats.Tar refuses the binary `SCHILY.xattr.*` macOS records.</summary>
internal sealed class UnityTar(Stream source)
{
    private const int Block = 512;
    // The largest size whose padding to whole blocks still fits a long.
    private const long MaxSize = long.MaxValue - (Block - 1);
    private static readonly byte[] PosixMagic = "ustar\0"u8.ToArray();

    /// <summary>Bytes of the current member's data and padding that the caller left unread.</summary>
    private long remaining;
    private bool finished;
    private long position;

    public UnityTarMember? NextMember()
    {
        if (finished)
            return null;
        SkipRemaining();
        string? longName = null;
        long? paxSize = null;
        while (true)
        {
            long offset = position;
            byte[]? block = ReadBlock();
            if (block is null || block.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                finished = true;
                return null;
            }
            CheckChecksum(block, offset);
            long size = Octal(block, 124, 12, "size", offset);
            byte flag = block[156];
            switch (flag)
            {
                case (byte)'L':
                    longName = Utf8(FieldText(ReadData(size)), "long name");
                    continue;
                case (byte)'K':
                    ReadData(size);
                    continue;
                case (byte)'x':
                    (string? path, long? recordSize) = PaxRecords(ReadData(size), offset);
                    longName = path ?? longName;
                    paxSize = recordSize ?? paxSize;
                    continue;
            }
            string name = longName ?? HeaderName(block);
            (UnityTarMemberKind kind, string kindName) = KindOf(flag);
            // A directory's size is not data that follows it.
            long dataSize = kind == UnityTarMemberKind.Directory ? 0 : paxSize ?? size;
            remaining = Padded(dataSize);
            return new UnityTarMember(name, kind, kindName, dataSize);
        }
    }

    /// <summary>The current member's data, whose unread rest is skipped at the next member.</summary>
    public Stream Data(UnityTarMember member) => new MemberData(this, member.Size);

    /// <summary>What follows the end marker is read from here: a gzip source checks its trailer only at its end.</summary>
    public Stream Source => source;

    private static (UnityTarMemberKind, string) KindOf(byte flag) => flag switch
    {
        (byte)'0' or 0 => (UnityTarMemberKind.RegularFile, "RegularFile"),
        (byte)'5' => (UnityTarMemberKind.Directory, "Directory"),
        (byte)'7' => (UnityTarMemberKind.Other, "ContiguousFile"),
        (byte)'1' => (UnityTarMemberKind.Other, "HardLink"),
        (byte)'2' => (UnityTarMemberKind.Other, "SymbolicLink"),
        (byte)'3' => (UnityTarMemberKind.Other, "CharacterDevice"),
        (byte)'4' => (UnityTarMemberKind.Other, "BlockDevice"),
        (byte)'6' => (UnityTarMemberKind.Other, "Fifo"),
        (byte)'g' => (UnityTarMemberKind.Other, "GlobalExtendedAttributes"),
        (byte)'D' => (UnityTarMemberKind.Other, "DirectoryList"),
        (byte)'M' => (UnityTarMemberKind.Other, "MultiVolume"),
        (byte)'S' => (UnityTarMemberKind.Other, "SparseFile"),
        (byte)'V' => (UnityTarMemberKind.Other, "TapeVolume"),
        _ => (UnityTarMemberKind.Other, "unknown entry type"),
    };

    private static long Padded(long size) => (size + Block - 1) / Block * Block;

    private static ReadOnlySpan<byte> FieldText(ReadOnlySpan<byte> field)
    {
        int end = field.IndexOf((byte)0);
        return end < 0 ? field : field[..end];
    }

    private static string Utf8(ReadOnlySpan<byte> bytes, string what)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"the tar {what} is not UTF-8", error);
        }
    }

    private static string Shown(ReadOnlySpan<byte> text)
    {
        var shown = new StringBuilder();
        foreach (byte value in text)
            shown.Append(value is >= 0x20 and <= 0x7E ? ((char)value).ToString() : $"\\x{value:x2}");
        return shown.ToString();
    }

    private static long Octal(byte[] block, int start, int length, string what, long offset)
    {
        ReadOnlySpan<byte> field = block.AsSpan(start, length);
        InvalidDataException Refuse(string problem) => new(
            $"the tar header of '{Shown(FieldText(block.AsSpan(0, 100)))}' at byte {offset} has a {what} field " +
            $"'{Shown(FieldText(block.AsSpan(start, length)))}' that {problem}");
        if (field.Length > 0 && (field[0] & 0x80) != 0)
        {
            // Base-256, for a value too large for its octal field.
            if ((field[0] & 0x40) != 0)
                throw Refuse("is negative");
            ulong value = (ulong)(field[0] & 0x3F);
            foreach (byte next in field[1..])
            {
                if (value > (ulong.MaxValue - next) / 256)
                    throw Refuse("is too large");
                value = value * 256 + next;
            }
            if (value > MaxSize)
                throw Refuse("is too large");
            return (long)value;
        }
        ReadOnlySpan<byte> text = FieldText(field);
        int first = text.IndexOfAnyExcept((byte)' ');
        if (first < 0)
            return 0;
        text = text[first..];
        int stop = text.IndexOf((byte)' ');
        ReadOnlySpan<byte> digits = stop < 0 ? text : text[..stop];
        if (digits.IsEmpty)
            return 0;
        long parsed = 0;
        foreach (byte digit in digits)
        {
            if (digit is < (byte)'0' or > (byte)'7')
                throw Refuse("is not an octal number");
            if (parsed > (long.MaxValue >> 3))
                throw Refuse("is too large");
            parsed = (parsed << 3) | (long)(digit - '0');
        }
        return parsed <= MaxSize ? parsed : throw Refuse("is too large");
    }

    private static void CheckChecksum(byte[] block, long offset)
    {
        long stored = Octal(block, 148, 8, "checksum", offset);
        long unsigned = 0, signed = 0;
        for (int index = 0; index < Block; index++)
        {
            bool inChecksum = index is >= 148 and < 156;
            unsigned += inChecksum ? ' ' : block[index];
            signed += inChecksum ? ' ' : (sbyte)block[index];
        }
        if (stored != unsigned && stored != signed)
            throw new InvalidDataException("a tar header's checksum does not match its bytes");
    }

    private static string HeaderName(byte[] block)
    {
        string name = Utf8(FieldText(block.AsSpan(0, 100)), "member name");
        // POSIX ustar splits a long name into prefix and name, while GNU uses those bytes for other fields.
        bool posix = block.AsSpan(257, PosixMagic.Length).SequenceEqual(PosixMagic);
        ReadOnlySpan<byte> prefix = posix ? FieldText(block.AsSpan(345, 155)) : [];
        return prefix.IsEmpty ? name : Utf8(prefix, "member name prefix") + "/" + name;
    }

    /// <summary>The `path` and `size` records of a PAX header, each record prefixed by its whole length.</summary>
    private static (string? Path, long? Size) PaxRecords(byte[] records, long offset)
    {
        string? path = null;
        long? size = null;
        int position = 0;
        while (position < records.Length)
        {
            int space = records.AsSpan(position).IndexOf((byte)' ');
            if (space < 0)
                throw new InvalidDataException("a PAX record has no length");
            int length = ParseDecimal(records.AsSpan(position, space));
            if (length <= space + 1 || length > records.Length - position)
                throw new InvalidDataException("a PAX record's length is malformed");
            ReadOnlySpan<byte> record = records.AsSpan(position + space + 1, length - space - 1);
            if (record.EndsWith("\n"u8))
                record = record[..^1];
            if (record.StartsWith("path="u8))
                path = Utf8(record["path=".Length..], "PAX path");
            else if (record.StartsWith("size="u8))
            {
                ReadOnlySpan<byte> stated = record["size=".Length..];
                string refusal = $"the PAX header at byte {offset} has a size record '{Shown(stated)}' that is not a decimal number";
                size = ParseDecimal(stated, refusal);
                if (size > MaxSize)
                    throw new InvalidDataException(refusal);
            }
            position += length;
        }
        return (path, size);
    }

    private static int ParseDecimal(ReadOnlySpan<byte> digits) =>
        (int)Math.Min(ParseDecimal(digits, "a PAX record's length is malformed"), int.MaxValue);

    private static long ParseDecimal(ReadOnlySpan<byte> digits, string refusal)
    {
        if (digits.IsEmpty)
            throw new InvalidDataException(refusal);
        long value = 0;
        foreach (byte digit in digits)
        {
            if (digit is < (byte)'0' or > (byte)'9' || value > (long.MaxValue - 9) / 10)
                throw new InvalidDataException(refusal);
            value = value * 10 + (digit - '0');
        }
        return value;
    }

    private void SkipRemaining()
    {
        byte[] buffer = new byte[Block * 16];
        while (remaining > 0)
        {
            int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
                throw new EndOfStreamException();
            remaining -= read;
            position += read;
        }
    }

    /// <summary>The next header, or null at the end of the archive or of a header cut short.</summary>
    private byte[]? ReadBlock()
    {
        byte[] block = new byte[Block];
        int filled = source.ReadAtLeast(block, Block, throwOnEndOfStream: false);
        if (filled == 0)
            return null;
        if (filled < Block)
            throw new EndOfStreamException();
        position += filled;
        return block;
    }

    private byte[] ReadData(long size)
    {
        if (size > Array.MaxLength)
            throw new InvalidDataException("a tar extended header is too large");
        // The stated size is untrusted, so the buffer grows as the bytes arrive.
        using var data = new MemoryStream();
        var chunk = new byte[Block * 16];
        while (data.Length < size)
        {
            int read = source.Read(chunk, 0, (int)Math.Min(chunk.Length, size - data.Length));
            if (read == 0)
                throw new EndOfStreamException();
            data.Write(chunk, 0, read);
        }
        position += size;
        remaining = Padded(size) - size;
        SkipRemaining();
        return data.ToArray();
    }

    private sealed class MemberData(UnityTar reader, long size) : ForwardReadStream
    {
        private long left = size;

        public override int Read(Span<byte> buffer)
        {
            if (left == 0 || buffer.IsEmpty)
                return 0;
            int read = reader.Source.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
            if (read == 0)
                throw new EndOfStreamException();
            left -= read;
            reader.remaining -= read;
            reader.position += read;
            return read;
        }
    }
}
