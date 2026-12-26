using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using static Resonite.Assets.Binary.TextEncodings;

namespace Resonite.Assets.DataTrees;

public static class Bson
{
    private enum ElementKind : byte
    {
        Double = 0x01,
        String = 0x02,
        Document = 0x03,
        Array = 0x04,
        Binary = 0x05,
        Boolean = 0x08,
        DateTime = 0x09,
        Null = 0x0A,
        Int32 = 0x10,
        Int64 = 0x12,
    }


    // Past this a document is only counted and then written once, so no larger buffer is grown and copied.
    private const int GrowLimit = 1 << 26;

    public static DataTreeNode Read(ReadOnlySpan<byte> bson)
    {
        int position = 0;
        DataTreeDictionary root = new();
        ReadDocument(bson, ref position, new SharedLeaves(), root.Add, null);
        if (position != bson.Length)
            throw new InvalidDataException($"{bson.Length - position} bytes follow the BSON document.");
        return root;
    }

    private static readonly long MinUnixMilliseconds = (DateTime.MinValue - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond;
    private static readonly long MaxUnixMilliseconds = (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond;

    public static byte[] Write(DataTreeNode root)
    {
        if (root is not (DataTreeDictionary or DataTreeList))
            throw new ArgumentException("A BSON document root must be a dictionary or a list.", nameof(root));
        var output = new Output(new byte[4096], GrowLimit);
        WriteDocument(ref output, root);
        if (output.Buffer is { } grown)
            return grown.AsSpan(0, output.Position).ToArray();
        var exact = new Output(new byte[output.Position], 0);
        WriteDocument(ref exact, root);
        return exact.Buffer!;
    }

    // A dictionary takes addMember and a list addItem, whose keys are checked and never made into strings.
    private static void ReadDocument(ReadOnlySpan<byte> bson, ref int position, SharedLeaves leaves, Action<string, DataTreeNode>? addMember, Action<DataTreeNode>? addItem)
    {
        int start = position;
        int length = ReadInt32(bson, ref position);
        int end = start + length;
        if (length < 5 || end > bson.Length)
            throw new InvalidDataException($"BSON document at {start} claims {length} bytes.");
        while (true)
        {
            var kind = (ElementKind)bson[position++];
            if (kind == 0)
                break;
            ReadOnlySpan<byte> name = ReadCString(bson, ref position);
            if (addMember is null)
            {
                if (!Utf8.IsValid(name))
                    StrictUtf8.GetString(name);
                addItem!(ReadElement(bson, ref position, kind, leaves));
            }
            else
            {
                string key = StrictUtf8.GetString(name);
                addMember(key, ReadElement(bson, ref position, kind, leaves));
            }
        }
        if (position != end)
            throw new InvalidDataException($"BSON document at {start} ends at {position}, its length says {end}.");
    }

    private static DataTreeNode ReadElement(ReadOnlySpan<byte> bson, ref int position, ElementKind kind, SharedLeaves leaves)
    {
        switch (kind)
        {
            case ElementKind.Double:
                double number = BinaryPrimitives.ReadDoubleLittleEndian(bson[position..]);
                position += 8;
                return leaves.Of(number);
            case ElementKind.String:
                int byteLength = ReadInt32(bson, ref position);
                if (byteLength < 1 || byteLength > bson.Length - position)
                    throw new InvalidDataException($"BSON string at byte {position - 4} claims {byteLength} bytes.");
                if (bson[position + byteLength - 1] != 0)
                    throw new InvalidDataException("BSON string is not null terminated.");
                string text = StrictUtf8.GetString(bson.Slice(position, byteLength - 1));
                position += byteLength;
                return new DataTreeValue(text);
            case ElementKind.Document:
                var dictionary = new DataTreeDictionary();
                ReadDocument(bson, ref position, leaves, dictionary.Add, null);
                return dictionary;
            case ElementKind.Array:
                var list = new DataTreeList();
                ReadDocument(bson, ref position, leaves, null, list.Add);
                return list;
            case ElementKind.Binary:
                int binaryLength = ReadInt32(bson, ref position);
                position++;
                if (binaryLength < 0 || binaryLength > bson.Length - position)
                    throw new InvalidDataException($"BSON binary at byte {position - 5} claims {binaryLength} bytes.");
                byte[] bytes = bson.Slice(position, binaryLength).ToArray();
                position += binaryLength;
                return new DataTreeValue(bytes);
            case ElementKind.Boolean:
                return SharedLeaves.Of(bson[position++] != 0);
            case ElementKind.DateTime:
                long milliseconds = BinaryPrimitives.ReadInt64LittleEndian(bson[position..]);
                if (milliseconds < MinUnixMilliseconds || milliseconds > MaxUnixMilliseconds)
                    throw new InvalidDataException($"BSON date {milliseconds} ms at byte {position} is outside the range of DateTime.");
                position += 8;
                return new DataTreeValue(DateTime.UnixEpoch.AddMilliseconds(milliseconds));
            case ElementKind.Null:
                return DataTreeValue.Null;
            case ElementKind.Int32:
                return leaves.Of(ReadInt32(bson, ref position));
            case ElementKind.Int64:
                long integer = BinaryPrimitives.ReadInt64LittleEndian(bson[position..]);
                position += 8;
                return leaves.Of(integer);
            default:
                throw new InvalidDataException($"BSON element type 0x{(byte)kind:X2} does not occur in a data tree.");
        }
    }

    private static void WriteDocument(ref Output output, DataTreeNode node)
    {
        int start = output.Position;
        output.WriteInt32(0);
        if (node is DataTreeDictionary dictionary)
        {
            foreach ((string key, DataTreeNode value) in dictionary.Children)
                WriteElement(ref output, key, value);
        }
        else
        {
            List<DataTreeNode> children = ((DataTreeList)node).Children;
            Span<char> digits = stackalloc char[11];
            for (int index = 0; index < children.Count; index++)
            {
                index.TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture);
                WriteElement(ref output, digits[..written], children[index]);
            }
        }
        output.WriteByte(0);
        output.PatchInt32(start, output.Position - start);
    }

    private static void WriteElement(ref Output output, ReadOnlySpan<char> key, DataTreeNode node)
    {
        switch (node)
        {
            case DataTreeDictionary:
                WriteHeader(ref output, ElementKind.Document, key);
                WriteDocument(ref output, node);
                return;
            case DataTreeList:
                WriteHeader(ref output, ElementKind.Array, key);
                WriteDocument(ref output, node);
                return;
        }
        object? value = ((DataTreeValue)node).Value;
        switch (value)
        {
            case null:
                WriteHeader(ref output, ElementKind.Null, key);
                break;
            case bool flag:
                WriteHeader(ref output, ElementKind.Boolean, key);
                output.WriteByte(flag ? (byte)1 : (byte)0);
                break;
            case int integer:
                WriteHeader(ref output, ElementKind.Int32, key);
                output.WriteInt32(integer);
                break;
            case long integer:
                WriteHeader(ref output, ElementKind.Int64, key);
                output.WriteInt64(integer);
                break;
            case double number:
                WriteHeader(ref output, ElementKind.Double, key);
                output.WriteInt64(BitConverter.DoubleToInt64Bits(number));
                break;
            case string text:
                WriteHeader(ref output, ElementKind.String, key);
                output.WriteInt32(StrictUtf8.GetByteCount(text) + 1);
                output.WriteUtf8(text);
                output.WriteByte(0);
                break;
            case DateTime time:
                WriteHeader(ref output, ElementKind.DateTime, key);
                output.WriteInt64(UnixMilliseconds(time.ToUniversalTime() - DateTime.UnixEpoch));
                break;
            case byte[] bytes:
                WriteHeader(ref output, ElementKind.Binary, key);
                output.WriteInt32(bytes.Length);
                output.WriteByte(0);
                output.Write(bytes);
                break;
        }
    }

    // The engine's double division rounds the last tick of year 9999 up into a date nothing reads.
    private static long UnixMilliseconds(TimeSpan since)
    {
        long rounded = (long)since.TotalMilliseconds;
        return rounded <= MaxUnixMilliseconds ? rounded : since.Ticks / TimeSpan.TicksPerMillisecond;
    }

    private static void WriteHeader(ref Output output, ElementKind kind, ReadOnlySpan<char> key)
    {
        if (key.Contains('\0'))
            throw new InvalidDataException($"BSON keys cannot contain a null character: '{key}'.");
        output.WriteByte((byte)kind);
        output.WriteUtf8(key);
        output.WriteByte(0);
    }

    private static int ReadInt32(ReadOnlySpan<byte> bson, ref int position)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(bson[position..]);
        position += 4;
        return value;
    }

    private static ReadOnlySpan<byte> ReadCString(ReadOnlySpan<byte> bson, ref int position)
    {
        int terminator = bson[position..].IndexOf((byte)0);
        if (terminator < 0)
            throw new InvalidDataException("BSON key is not null terminated.");
        ReadOnlySpan<byte> name = bson.Slice(position, terminator);
        position += terminator + 1;
        return name;
    }

    private struct Output(byte[] buffer, int growLimit)
    {
        private byte[]? _buffer = buffer;

        public readonly byte[]? Buffer => _buffer;

        public int Position { get; private set; }

        public void WriteByte(byte value)
        {
            if (Fits(1))
                _buffer![Position] = value;
            Advance(1);
        }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (Fits(bytes.Length))
                bytes.CopyTo(_buffer.AsSpan(Position));
            Advance(bytes.Length);
        }

        public void WriteUtf8(ReadOnlySpan<char> text)
        {
            int length = StrictUtf8.GetByteCount(text);
            if (Fits(length))
                StrictUtf8.GetBytes(text, _buffer.AsSpan(Position));
            Advance(length);
        }

        public void WriteInt32(int value)
        {
            if (Fits(4))
                BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(Position), value);
            Advance(4);
        }

        public void WriteInt64(long value)
        {
            if (Fits(8))
                BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(Position), value);
            Advance(8);
        }

        public readonly void PatchInt32(int at, int value)
        {
            if (_buffer is not null)
                BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(at), value);
        }

        private bool Fits(int count)
        {
            if (_buffer is null)
                return false;
            if (count <= _buffer.Length - Position)
                return true;
            if (count > growLimit - Position)
            {
                _buffer = null;
                return false;
            }
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Position + count));
            return true;
        }

        private void Advance(int count) => Position = checked(Position + count);
    }
}
