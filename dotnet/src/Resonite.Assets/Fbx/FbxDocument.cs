using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Resonite.Assets.Fbx;

// One property of a node. Binary documents carry the type code they were written with: Y short, C bool, I int, F float,
// D double, L long, S string, R byte[], and arrays f float[], d double[], l long[], i int[], b bool[]. ASCII documents
// carry no types, so an integer is L, any other number D, quoted or bare text S, and an array l or d.
public sealed record FbxProperty(char Type, object Value);

public sealed record FbxNode(string Name, IReadOnlyList<FbxProperty> Properties, IReadOnlyList<FbxNode> Children)
{
    public FbxNode? Child(string name) => Children.FirstOrDefault(child => child.Name == name);
}

// The node tree of an FBX file, binary or ASCII, as Assimp's FBX tokenizers read it (code/AssetLib/FBX/FBXBinaryTokenizer.cpp
// and FBXTokenizer.cpp). Nothing is interpreted: objects, connections and properties are left to the caller.
public sealed class FbxDocument
{
    private const string BinaryMagic = "Kaydara FBX Binary  \0";
    private const int MagicLength = 23;
    private const int HeaderLength = MagicLength + 4;
    private const int WideRecordsFrom = 7500;
    private const int MaximumDepth = 256;
    private const uint RawEncoding = 0;
    private const uint DeflateEncoding = 1;
    // The most elements one array may claim, so a hostile count is refused before anything is allocated.
    private const long MaximumArrayBytes = 0x7FFFFFC7;
    // Deflate cannot expand data by more than 1032 to 1, so a count beyond that is refused before its buffer is made.
    private const long MaximumDeflateRatio = 1032;
    private const long DeflateSlack = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public bool IsBinary { get; }
    // The binary header's version; for ASCII, FBXHeaderExtension/FBXVersion, or 0 when the file has none.
    public int Version { get; }
    public IReadOnlyList<FbxNode> Nodes { get; }

    private FbxDocument(bool isBinary, int version, IReadOnlyList<FbxNode> nodes)
    {
        IsBinary = isBinary;
        Version = version;
        Nodes = nodes;
    }

    public FbxNode? Node(string name) => Nodes.FirstOrDefault(node => node.Name == name);

    public static FbxDocument Read(string path) => Read(File.ReadAllBytes(path));

    public static FbxDocument Read(byte[] bytes)
    {
        if (bytes.Length >= MagicLength && Encoding.ASCII.GetString(bytes, 0, BinaryMagic.Length) == BinaryMagic)
            return new BinaryTokenizer(bytes).Document();
        if (bytes.Length >= BinaryMagic.Length && bytes.AsSpan(0, "Kaydara".Length).SequenceEqual("Kaydara"u8))
            throw new InvalidDataException("The file starts like a binary FBX but its header is not 'Kaydara FBX Binary  '.");
        IReadOnlyList<FbxNode> nodes = new AsciiTokenizer(Utf8(bytes, "An ASCII FBX")).Document();
        return new FbxDocument(false, AsciiVersion(nodes), nodes);
    }

    private static string Utf8(ReadOnlySpan<byte> bytes, string what)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"{what} is not UTF-8: {error.Message}", error);
        }
    }

    private static int AsciiVersion(IReadOnlyList<FbxNode> nodes)
    {
        FbxProperty? version = nodes.FirstOrDefault(node => node.Name == "FBXHeaderExtension")?.Child("FBXVersion")?.Properties.FirstOrDefault();
        return version is { Value: long value } && value is >= 0 and <= int.MaxValue ? (int)value : 0;
    }

    private sealed class BinaryTokenizer(byte[] bytes)
    {
        private bool wide;

        public FbxDocument Document()
        {
            if (bytes.Length < HeaderLength || bytes[MagicLength - 2] != 0x1A || bytes[MagicLength - 1] != 0x00)
                throw new InvalidDataException("The binary FBX header is cut short.");
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(MagicLength));
            wide = version >= WideRecordsFrom;
            var nodes = new List<FbxNode>();
            long offset = HeaderLength;
            while (ReadRecord(ref offset, bytes.Length, 0) is FbxNode node)
                nodes.Add(node);
            return new FbxDocument(true, version, nodes);
        }

        // Null at the zero record that ends a list, or at the end of the file for the top level of a file with no footer.
        private FbxNode? ReadRecord(ref long offset, long limit, int depth)
        {
            if (depth == 0 && offset == bytes.Length)
                return null;
            if (depth > MaximumDepth)
                throw new InvalidDataException($"Nodes nest deeper than {MaximumDepth}.");
            int countSize = wide ? 8 : 4;
            Require(offset, 3 * countSize + 1, limit, "a node record");
            long end = Count(offset);
            long propertyCount = Count(offset + countSize);
            long propertyLength = Count(offset + 2 * countSize);
            int nameLength = bytes[offset + 3 * countSize];
            offset += 3 * countSize + 1;
            if (end == 0 && propertyCount == 0 && propertyLength == 0 && nameLength == 0)
                return null;
            if (end < offset || end > limit)
                throw new InvalidDataException($"A node ends at {end}, outside {offset}..{limit}.");
            Require(offset, nameLength, end, "a node name");
            string name = Utf8(bytes.AsSpan((int)offset, nameLength), "A node name");
            offset += nameLength;
            long propertiesEnd = offset + propertyLength;
            if (propertyLength < 0 || propertiesEnd > end)
                throw new InvalidDataException($"Node '{name}' has {propertyLength} bytes of properties, past its end.");
            var properties = new List<FbxProperty>();
            for (long index = 0; index < propertyCount; index++)
                properties.Add(ReadProperty(ref offset, propertiesEnd, name));
            if (offset != propertiesEnd)
                throw new InvalidDataException($"Node '{name}' says {propertyLength} bytes of properties but they take {offset - (propertiesEnd - propertyLength)}.");
            var children = new List<FbxNode>();
            while (offset < end)
            {
                if (ReadRecord(ref offset, end, depth + 1) is not FbxNode child)
                    break;
                children.Add(child);
            }
            if (offset != end)
                throw new InvalidDataException($"Node '{name}' says it ends at {end} but its children end at {offset}.");
            return new FbxNode(name, properties, children);
        }

        private long Count(long at) =>
            wide ? CheckedCount(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan((int)at))) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)at));

        private static long CheckedCount(ulong value) =>
            value <= long.MaxValue ? (long)value : throw new InvalidDataException($"A record count {value} is out of range.");

        private void Require(long offset, long length, long limit, string what)
        {
            if (length < 0 || offset + length > limit)
                throw new InvalidDataException($"{what} at {offset} needs {length} bytes, past {limit}.");
        }

        private FbxProperty ReadProperty(ref long offset, long limit, string node)
        {
            Require(offset, 1, limit, $"a property of '{node}'");
            char type = (char)bytes[offset++];
            ReadOnlySpan<byte> rest = bytes.AsSpan((int)offset);
            object value;
            switch (type)
            {
                case 'Y': Require(offset, 2, limit, "a short"); value = BinaryPrimitives.ReadInt16LittleEndian(rest); offset += 2; break;
                case 'C': Require(offset, 1, limit, "a bool"); value = bytes[offset] != 0; offset += 1; break;
                case 'I': Require(offset, 4, limit, "an int"); value = BinaryPrimitives.ReadInt32LittleEndian(rest); offset += 4; break;
                case 'F': Require(offset, 4, limit, "a float"); value = BinaryPrimitives.ReadSingleLittleEndian(rest); offset += 4; break;
                case 'D': Require(offset, 8, limit, "a double"); value = BinaryPrimitives.ReadDoubleLittleEndian(rest); offset += 8; break;
                case 'L': Require(offset, 8, limit, "a long"); value = BinaryPrimitives.ReadInt64LittleEndian(rest); offset += 8; break;
                case 'S':
                case 'R':
                {
                    Require(offset, 4, limit, "a length");
                    long length = BinaryPrimitives.ReadUInt32LittleEndian(rest);
                    Require(offset + 4, length, limit, type == 'S' ? "a string" : "raw bytes");
                    byte[] data = bytes.AsSpan((int)offset + 4, (int)length).ToArray();
                    value = type == 'S' ? Utf8(data, $"A string of '{node}'") : data;
                    offset += 4 + length;
                    break;
                }
                case 'f': value = ReadArray(ref offset, limit, 4, data => Convert(data, 4, BinaryPrimitives.ReadSingleLittleEndian)); break;
                case 'd': value = ReadArray(ref offset, limit, 8, data => Convert(data, 8, BinaryPrimitives.ReadDoubleLittleEndian)); break;
                case 'l': value = ReadArray(ref offset, limit, 8, data => Convert(data, 8, BinaryPrimitives.ReadInt64LittleEndian)); break;
                case 'i': value = ReadArray(ref offset, limit, 4, data => Convert(data, 4, BinaryPrimitives.ReadInt32LittleEndian)); break;
                case 'b': value = ReadArray(ref offset, limit, 1, data => data.Select(element => element != 0).ToArray()); break;
                default: throw new InvalidDataException($"Node '{node}' has a property of unknown type '{type}' (0x{(int)type:X2}).");
            }
            return new FbxProperty(type, value);
        }

        private static T[] Convert<T>(byte[] data, int size, ReadSpan<T> read)
        {
            var values = new T[data.Length / size];
            for (int index = 0; index < values.Length; index++)
                values[index] = read(data.AsSpan(index * size, size));
            return values;
        }

        private delegate T ReadSpan<T>(ReadOnlySpan<byte> source);

        private object ReadArray(ref long offset, long limit, int elementSize, Func<byte[], object> convert)
        {
            Require(offset, 12, limit, "an array header");
            ReadOnlySpan<byte> header = bytes.AsSpan((int)offset, 12);
            long count = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint encoding = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long stored = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            offset += 12;
            Require(offset, stored, limit, "array data");
            long expected = count * elementSize;
            if (expected > MaximumArrayBytes)
                throw new InvalidDataException($"An array of {count} elements is larger than {MaximumArrayBytes} bytes.");
            if (encoding == DeflateEncoding && expected > stored * MaximumDeflateRatio + DeflateSlack)
                throw new InvalidDataException($"An array claims {count} elements from {stored} compressed bytes, more than deflate can hold.");
            byte[] data = encoding switch
            {
                RawEncoding => bytes.AsSpan((int)offset, (int)stored).ToArray(),
                DeflateEncoding => Inflate(bytes.AsSpan((int)offset, (int)stored).ToArray(), expected),
                _ => throw new InvalidDataException($"An array has unknown encoding {encoding}."),
            };
            if (data.Length != expected)
                throw new InvalidDataException($"An array says {count} elements ({expected} bytes) but holds {data.Length} bytes.");
            offset += stored;
            return convert(data);
        }

        // At most one byte past what the count promises is read, so a mismatch is seen without inflating a bomb.
        private static byte[] Inflate(byte[] compressed, long expected)
        {
            using var input = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
            var output = new byte[expected + 1];
            int total = 0;
            try
            {
                int read;
                while (total < output.Length && (read = input.Read(output, total, output.Length - total)) > 0)
                    total += read;
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"An array's zlib data is corrupt: {error.Message}", error);
            }
            return output.AsSpan(0, total).ToArray();
        }
    }

    // Assimp's ASCII tokenizer: ';' starts a comment to the end of the line, text in double quotes has no escapes, and
    // ',' ':' '{' '}' '*' separate tokens. A property list ends at a line break that does not follow a comma.
    private sealed class AsciiTokenizer(string text)
    {
        private int position;

        public IReadOnlyList<FbxNode> Document()
        {
            List<FbxNode> nodes = Nodes(0);
            SkipBlank(crossLines: true);
            if (position < text.Length)
                throw Error($"unexpected '{text[position]}'");
            return nodes;
        }

        private List<FbxNode> Nodes(int depth)
        {
            if (depth > MaximumDepth)
                throw Error($"nodes nest deeper than {MaximumDepth}");
            var nodes = new List<FbxNode>();
            while (true)
            {
                SkipBlank(crossLines: true);
                if (position >= text.Length || text[position] == '}')
                    return nodes;
                nodes.Add(Node(depth));
            }
        }

        private FbxNode Node(int depth)
        {
            string name = Word();
            if (name.Length == 0)
                throw Error("a node name was expected");
            SkipBlank(crossLines: false);
            Expect(':');
            var properties = new List<FbxProperty>();
            var children = new List<FbxNode>();
            SkipBlank(crossLines: false);
            if (Peek() == '*')
            {
                properties.Add(Array());
                return new FbxNode(name, properties, children);
            }
            while (position < text.Length && Peek() is not ('{' or '\n' or '\r' or '}'))
            {
                properties.Add(Value());
                SkipBlank(crossLines: false);
                if (Peek() != ',')
                    break;
                position++;
                SkipBlank(crossLines: true);
            }
            SkipBlank(crossLines: false);
            if (Peek() == '{')
            {
                position++;
                children = Nodes(depth + 1);
                SkipBlank(crossLines: true);
                Expect('}');
            }
            return new FbxNode(name, properties, children);
        }

        private FbxProperty Array()
        {
            Expect('*');
            string countText = Word();
            if (!long.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out long count))
                throw Error($"'{countText}' is not an array length");
            SkipBlank(crossLines: true);
            Expect('{');
            SkipBlank(crossLines: true);
            var numbers = new List<string>();
            if (Peek() != '}')
            {
                if (Word() != "a")
                    throw Error("an array's values start with 'a:'");
                SkipBlank(crossLines: false);
                Expect(':');
                SkipBlank(crossLines: true);
                while (Peek() != '}')
                {
                    numbers.Add(Word());
                    SkipBlank(crossLines: true);
                    if (Peek() == ',')
                    {
                        position++;
                        SkipBlank(crossLines: true);
                    }
                }
            }
            Expect('}');
            if (numbers.Count != count)
                throw Error($"an array says {count} values but holds {numbers.Count}");
            if (numbers.All(IsInteger))
                return new FbxProperty('l', numbers.Select(number => ParseInteger(number)).ToArray());
            return new FbxProperty('d', numbers.Select(ParseDouble).ToArray());
        }

        private FbxProperty Value()
        {
            if (Peek() == '"')
            {
                int close = text.IndexOf('"', position + 1);
                if (close < 0)
                    throw Error("a string is not closed");
                string value = text[(position + 1)..close];
                position = close + 1;
                return new FbxProperty('S', value);
            }
            string word = Word();
            if (word.Length == 0)
                throw Error("a property value was expected");
            if (IsInteger(word))
                return new FbxProperty('L', ParseInteger(word));
            if (IsDecimal(word))
                return new FbxProperty('D', ParseDouble(word));
            return new FbxProperty('S', word);
        }

        private static bool IsInteger(string word) =>
            word.Length > 0 && word.TrimStart('-', '+').Length > 0 && word.TrimStart('-', '+').All(char.IsAsciiDigit) && word.LastIndexOfAny(['-', '+']) <= 0;

        private long ParseInteger(string word) =>
            long.TryParse(word, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) ? value : throw Error($"'{word}' is out of range");

        private double ParseDouble(string word) =>
            IsDecimal(word) && double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : throw Error($"'{word}' is not a number");

        // An optional sign, digits with at most one point, and an optional exponent: no NaN, Infinity or separators.
        private static bool IsDecimal(string word)
        {
            string body = word.StartsWith('-') || word.StartsWith('+') ? word[1..] : word;
            int exponentAt = body.IndexOfAny(['e', 'E']);
            string mantissa = exponentAt < 0 ? body : body[..exponentAt];
            int point = mantissa.IndexOf('.');
            string digits = point < 0 ? mantissa : mantissa.Remove(point, 1);
            if (digits.Length == 0 || !digits.All(char.IsAsciiDigit))
                return false;
            if (exponentAt < 0)
                return true;
            string exponent = body[(exponentAt + 1)..];
            if (exponent.StartsWith('-') || exponent.StartsWith('+'))
                exponent = exponent[1..];
            return exponent.Length > 0 && exponent.All(char.IsAsciiDigit);
        }

        private string Word()
        {
            int start = position;
            while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not (',' or ':' or '{' or '}' or '*' or ';' or '"'))
                position++;
            return text[start..position];
        }

        private char Peek() => position < text.Length ? text[position] : '\0';

        private void Expect(char expected)
        {
            if (Peek() != expected)
                throw Error($"'{expected}' was expected");
            position++;
        }

        private void SkipBlank(bool crossLines)
        {
            while (position < text.Length)
            {
                char current = text[position];
                if (current == ';')
                {
                    while (position < text.Length && text[position] != '\n')
                        position++;
                }
                else if (current is ' ' or '\t' || (crossLines && current is '\n' or '\r'))
                    position++;
                else
                    return;
            }
        }

        private InvalidDataException Error(string message)
        {
            int line = 1 + text.AsSpan(0, Math.Min(position, text.Length)).Count('\n');
            return new InvalidDataException($"ASCII FBX line {line}: {message}.");
        }
    }
}
