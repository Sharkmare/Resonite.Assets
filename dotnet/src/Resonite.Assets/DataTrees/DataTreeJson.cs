using System.Globalization;
using System.Text.Json;

namespace Resonite.Assets.DataTrees;

public static class DataTreeJson
{
    private const string Int32Tag = "$int32";
    private const string DateTag = "$date";
    private const string BinaryTag = "$binary";
    private const string DoubleTag = "$double";

    // DataTreeConverter has no depth limit, but System.Text.Json stops at 64 (docs/formats/datatree.md).
    public const int MaxDepth = 1024;
    private const int FlushBytes = 1 << 16;

    public static void Write(Stream output, DataTreeNode node, bool indented = true)
    {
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

    public static DataTreeNode Parse(ReadOnlySpan<byte> utf8Json)
    {
        JsonInput.Validate(utf8Json);
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = MaxDepth });
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        return ReadNode(document.RootElement, new SharedLeaves());
    }

    public static DataTreeNode Parse(string json) => Parse(System.Text.Encoding.UTF8.GetBytes(json));

    public static DataTreeNode Read(string path)
    {
        long length = new FileInfo(path).Length;
        if (length > Array.MaxLength)
            throw new InvalidDataException($"{Path.GetFileName(path)} is {length} bytes of typed JSON; reading more than {Array.MaxLength} bytes is not supported.");
        return Parse(File.ReadAllBytes(path));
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

    private static DataTreeNode ReadNode(JsonElement element, SharedLeaves leaves)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (TryReadTagged(element, leaves, out DataTreeValue? tagged))
                    return tagged;
                var dictionary = new DataTreeDictionary();
                foreach (JsonProperty property in element.EnumerateObject())
                    dictionary.Add(property.Name, ReadNode(property.Value, leaves));
                return dictionary;
            case JsonValueKind.Array:
                var list = new DataTreeList();
                foreach (JsonElement child in element.EnumerateArray())
                    list.Add(ReadNode(child, leaves));
                return list;
            case JsonValueKind.String:
                return new DataTreeValue(element.GetString()!);
            case JsonValueKind.True:
            case JsonValueKind.False:
                return SharedLeaves.Of(element.GetBoolean());
            case JsonValueKind.Null:
                return DataTreeValue.Null;
            case JsonValueKind.Number:
                string raw = element.GetRawText();
                return raw.AsSpan().IndexOfAny(".eE") >= 0
                    ? leaves.Of(element.GetDouble())
                    : leaves.Of(element.GetInt64());
            default:
                throw new InvalidDataException($"Unexpected JSON {element.ValueKind}.");
        }
    }

    private static bool TryReadTagged(JsonElement element, SharedLeaves leaves, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DataTreeValue? value)
    {
        value = null;
        using JsonElement.ObjectEnumerator properties = element.EnumerateObject();
        if (!properties.MoveNext())
            return false;
        JsonProperty only = properties.Current;
        if (properties.MoveNext())
            return false;
        value = only.Name switch
        {
            Int32Tag => leaves.Of(only.Value.GetInt32()),
            DateTag => new DataTreeValue(DateTime.Parse(only.Value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)),
            BinaryTag => new DataTreeValue(only.Value.GetBytesFromBase64()),
            DoubleTag => leaves.Of(double.Parse(only.Value.GetString()!, CultureInfo.InvariantCulture)),
            _ => null,
        };
        return value is not null;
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
