using System.Buffers.Binary;
using System.Globalization;
using System.Text;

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

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static DataTreeNode Read(ReadOnlySpan<byte> bson)
    {
        int position = 0;
        DataTreeDictionary root = new();
        ReadDocument(bson, ref position, (key, value) => root.Add(key, value));
        if (position != bson.Length)
            throw new InvalidDataException($"{bson.Length - position} bytes follow the BSON document.");
        return root;
    }

    public static byte[] Write(DataTreeNode root)
    {
        if (root is not (DataTreeDictionary or DataTreeList))
            throw new ArgumentException("A BSON document root must be a dictionary or a list.", nameof(root));
        var output = new GrowableBuffer();
        WriteDocument(output, root);
        return output.ToArray();
    }

    private static void ReadDocument(ReadOnlySpan<byte> bson, ref int position, Action<string, DataTreeNode> add)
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
            string key = ReadCString(bson, ref position);
            add(key, ReadElement(bson, ref position, kind));
        }
        if (position != end)
            throw new InvalidDataException($"BSON document at {start} ends at {position}, its length says {end}.");
    }

    private static DataTreeNode ReadElement(ReadOnlySpan<byte> bson, ref int position, ElementKind kind)
    {
        switch (kind)
        {
            case ElementKind.Double:
                double number = BinaryPrimitives.ReadDoubleLittleEndian(bson[position..]);
                position += 8;
                return new DataTreeValue(number);
            case ElementKind.String:
                int byteLength = ReadInt32(bson, ref position);
                if (byteLength < 1 || bson[position + byteLength - 1] != 0)
                    throw new InvalidDataException("BSON string is not null terminated.");
                string text = StrictUtf8.GetString(bson.Slice(position, byteLength - 1));
                position += byteLength;
                return new DataTreeValue(text);
            case ElementKind.Document:
                var dictionary = new DataTreeDictionary();
                ReadDocument(bson, ref position, dictionary.Add);
                return dictionary;
            case ElementKind.Array:
                var list = new DataTreeList();
                ReadDocument(bson, ref position, (_, value) => list.Add(value));
                return list;
            case ElementKind.Binary:
                int binaryLength = ReadInt32(bson, ref position);
                position++;
                byte[] bytes = bson.Slice(position, binaryLength).ToArray();
                position += binaryLength;
                return new DataTreeValue(bytes);
            case ElementKind.Boolean:
                return new DataTreeValue(bson[position++] != 0);
            case ElementKind.DateTime:
                long milliseconds = BinaryPrimitives.ReadInt64LittleEndian(bson[position..]);
                position += 8;
                return new DataTreeValue(DateTime.UnixEpoch.AddMilliseconds(milliseconds));
            case ElementKind.Null:
                return DataTreeValue.Null;
            case ElementKind.Int32:
                return new DataTreeValue(ReadInt32(bson, ref position));
            case ElementKind.Int64:
                long integer = BinaryPrimitives.ReadInt64LittleEndian(bson[position..]);
                position += 8;
                return new DataTreeValue(integer);
            default:
                throw new InvalidDataException($"BSON element type 0x{(byte)kind:X2} does not occur in a data tree.");
        }
    }

    private static void WriteDocument(GrowableBuffer output, DataTreeNode node)
    {
        int start = output.Position;
        output.WriteInt32(0);
        if (node is DataTreeDictionary dictionary)
        {
            foreach ((string key, DataTreeNode value) in dictionary.Children)
                WriteElement(output, key, value);
        }
        else
        {
            List<DataTreeNode> children = ((DataTreeList)node).Children;
            for (int index = 0; index < children.Count; index++)
                WriteElement(output, index.ToString(CultureInfo.InvariantCulture), children[index]);
        }
        output.WriteByte(0);
        output.PatchInt32(start, output.Position - start);
    }

    private static void WriteElement(GrowableBuffer output, string key, DataTreeNode node)
    {
        switch (node)
        {
            case DataTreeDictionary:
                WriteHeader(output, ElementKind.Document, key);
                WriteDocument(output, node);
                return;
            case DataTreeList:
                WriteHeader(output, ElementKind.Array, key);
                WriteDocument(output, node);
                return;
        }
        object? value = ((DataTreeValue)node).Value;
        switch (value)
        {
            case null:
                WriteHeader(output, ElementKind.Null, key);
                break;
            case bool flag:
                WriteHeader(output, ElementKind.Boolean, key);
                output.WriteByte(flag ? (byte)1 : (byte)0);
                break;
            case int integer:
                WriteHeader(output, ElementKind.Int32, key);
                output.WriteInt32(integer);
                break;
            case long integer:
                WriteHeader(output, ElementKind.Int64, key);
                output.WriteInt64(integer);
                break;
            case double number:
                WriteHeader(output, ElementKind.Double, key);
                output.WriteInt64(BitConverter.DoubleToInt64Bits(number));
                break;
            case string text:
                WriteHeader(output, ElementKind.String, key);
                byte[] encoded = StrictUtf8.GetBytes(text);
                output.WriteInt32(encoded.Length + 1);
                output.Write(encoded);
                output.WriteByte(0);
                break;
            case DateTime time:
                WriteHeader(output, ElementKind.DateTime, key);
                output.WriteInt64((long)(time.ToUniversalTime() - DateTime.UnixEpoch).TotalMilliseconds);
                break;
            case byte[] bytes:
                WriteHeader(output, ElementKind.Binary, key);
                output.WriteInt32(bytes.Length);
                output.WriteByte(0);
                output.Write(bytes);
                break;
        }
    }

    private static void WriteHeader(GrowableBuffer output, ElementKind kind, string key)
    {
        if (key.Contains('\0'))
            throw new InvalidDataException($"BSON keys cannot contain a null character: '{key}'.");
        output.WriteByte((byte)kind);
        output.Write(StrictUtf8.GetBytes(key));
        output.WriteByte(0);
    }

    private static int ReadInt32(ReadOnlySpan<byte> bson, ref int position)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(bson[position..]);
        position += 4;
        return value;
    }

    private static string ReadCString(ReadOnlySpan<byte> bson, ref int position)
    {
        int terminator = bson[position..].IndexOf((byte)0);
        if (terminator < 0)
            throw new InvalidDataException("BSON key is not null terminated.");
        string key = StrictUtf8.GetString(bson.Slice(position, terminator));
        position += terminator + 1;
        return key;
    }

    private sealed class GrowableBuffer
    {
        private byte[] _buffer = new byte[4096];

        public int Position { get; private set; }

        public void WriteByte(byte value)
        {
            Ensure(1);
            _buffer[Position++] = value;
        }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            Ensure(bytes.Length);
            bytes.CopyTo(_buffer.AsSpan(Position));
            Position += bytes.Length;
        }

        public void WriteInt32(int value)
        {
            Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(Position), value);
            Position += 4;
        }

        public void WriteInt64(long value)
        {
            Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(Position), value);
            Position += 8;
        }

        public void PatchInt32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(at), value);

        public byte[] ToArray() => _buffer.AsSpan(0, Position).ToArray();

        private void Ensure(int extra)
        {
            if (Position + extra > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, Position + extra));
        }
    }
}
