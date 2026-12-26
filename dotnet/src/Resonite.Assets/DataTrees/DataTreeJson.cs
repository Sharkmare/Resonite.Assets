using System.Globalization;
using System.Text.Json;

namespace Resonite.Assets.DataTrees;

public static class DataTreeJson
{
    internal const string Int32Tag = "$int32";
    internal const string DateTag = "$date";
    internal const string BinaryTag = "$binary";
    internal const string DoubleTag = "$double";

    // DataTreeConverter has no depth limit, but System.Text.Json stops at 64 (docs/formats/datatree.md).
    public const int MaxDepth = 1024;
    private const int FlushBytes = 1 << 16;

    // The engine's double.NaN, the only NaN the name in typed JSON reads back as.
    private const long CanonicalNaNBits = unchecked((long)0xFFF8000000000000);

    public static void Write(Stream output, DataTreeNode node, bool indented = true)
    {
        RequireCanonicalNaNs(node, "$");
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = MaxDepth, Indented = indented, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        WriteNode(json, node);
    }

    public static void Write(TextWriter output, DataTreeNode node, bool indented = true)
    {
        using var decoded = new DecodingStream(output);
        Write(decoded, node, indented);
    }

    public static string ToJson(DataTreeNode node, bool indented = true)
    {
        using var buffer = new MemoryStream();
        Write(buffer, node, indented);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static DataTreeNode Parse(ReadOnlySpan<byte> utf8Json) => TypedJsonReader.Read(utf8Json);

    public static DataTreeNode Parse(string json) => Parse(System.Text.Encoding.UTF8.GetBytes(json));

    public static DataTreeNode Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        return TypedJsonReader.Read(file);
    }

    private static void RequireCanonicalNaNs(DataTreeNode node, string path)
    {
        switch (node)
        {
            case DataTreeDictionary dictionary:
                foreach ((string key, DataTreeNode child) in dictionary.Children)
                    RequireCanonicalNaNs(child, $"{path}.{key}");
                break;
            case DataTreeList list:
                for (int index = 0; index < list.Children.Count; index++)
                    RequireCanonicalNaNs(list.Children[index], $"{path}[{index}]");
                break;
            case DataTreeValue { Value: double number } when double.IsNaN(number) && BitConverter.DoubleToInt64Bits(number) != CanonicalNaNBits:
                throw new InvalidDataException($"{path}: typed JSON holds no NaN but the engine's FFF8000000000000, and this one has the bits {BitConverter.DoubleToInt64Bits(number):X16}.");
        }
    }

    private static void WriteNode(Utf8JsonWriter json, DataTreeNode node)
    {
        switch (node)
        {
            case DataTreeDictionary dictionary:
                json.WriteStartObject();
                foreach ((string key, DataTreeNode child) in dictionary.Children)
                {
                    json.WritePropertyName(key);
                    WriteNode(json, child);
                    FlushWhenFull(json);
                }
                json.WriteEndObject();
                return;
            case DataTreeList list:
                json.WriteStartArray();
                foreach (DataTreeNode child in list.Children)
                {
                    WriteNode(json, child);
                    FlushWhenFull(json);
                }
                json.WriteEndArray();
                return;
        }
        switch (((DataTreeValue)node).Value)
        {
            case null:
                json.WriteNullValue();
                break;
            case bool flag:
                json.WriteBooleanValue(flag);
                break;
            case int integer:
                WriteTagged(json, Int32Tag, () => json.WriteNumberValue(integer));
                break;
            case long integer:
                json.WriteNumberValue(integer);
                break;
            case double number when double.IsFinite(number):
                string digits = number.ToString("R", CultureInfo.InvariantCulture);
                json.WriteRawValue(digits.AsSpan().IndexOfAny('.', 'E') >= 0 ? digits : digits + ".0");
                break;
            case double number:
                WriteTagged(json, DoubleTag, () => json.WriteStringValue(number.ToString(CultureInfo.InvariantCulture)));
                break;
            case string text:
                json.WriteStringValue(text);
                break;
            case DateTime time:
                WriteTagged(json, DateTag, () => json.WriteStringValue(time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                break;
            case byte[] bytes:
                WriteTagged(json, BinaryTag, () => json.WriteBase64StringValue(bytes));
                break;
        }
    }

    // Utf8JsonWriter holds everything written to a Stream until it is flushed.
    private static void FlushWhenFull(Utf8JsonWriter json)
    {
        if (json.BytesPending >= FlushBytes)
            json.Flush();
    }

    private static void WriteTagged(Utf8JsonWriter json, string tag, Action writeValue)
    {
        json.WriteStartObject();
        json.WritePropertyName(tag);
        writeValue();
        json.WriteEndObject();
    }

    private sealed class DecodingStream(TextWriter output) : Stream
    {
        private readonly System.Text.Decoder _decoder = System.Text.Encoding.UTF8.GetDecoder();
        private char[] _characters = [];

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_characters.Length < buffer.Length + 1)
                _characters = new char[Math.Max(buffer.Length + 1, FlushBytes * 2)];
            output.Write(_characters, 0, _decoder.GetChars(buffer, _characters, flush: false));
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
