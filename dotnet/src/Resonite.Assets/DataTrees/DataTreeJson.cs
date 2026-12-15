using System.Globalization;
using System.Text.Json;

namespace Resonite.Assets.DataTrees;

public static class DataTreeJson
{
    private const string Int32Tag = "$int32";
    private const string DateTag = "$date";
    private const string BinaryTag = "$binary";
    private const string DoubleTag = "$double";

    // DataTreeConverter reads BSON with no depth limit; System.Text.Json stops at 64 by default, about 30 nested slots. Every implementation accepts at least 256 levels (conformance/README.md).
    public const int MaxDepth = 1024;

    public static void Write(Stream output, DataTreeNode node, bool indented = true)
    {
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = MaxDepth, Indented = indented, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        WriteNode(json, node);
    }

    public static string ToJson(DataTreeNode node, bool indented = true)
    {
        using var buffer = new MemoryStream();
        Write(buffer, node, indented);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static DataTreeNode Parse(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = MaxDepth });
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        return ReadNode(document.RootElement);
    }

    public static DataTreeNode Parse(string json) => Parse(System.Text.Encoding.UTF8.GetBytes(json));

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
                }
                json.WriteEndObject();
                return;
            case DataTreeList list:
                json.WriteStartArray();
                foreach (DataTreeNode child in list.Children)
                    WriteNode(json, child);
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

    private static void WriteTagged(Utf8JsonWriter json, string tag, Action writeValue)
    {
        json.WriteStartObject();
        json.WritePropertyName(tag);
        writeValue();
        json.WriteEndObject();
    }

    private static DataTreeNode ReadNode(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (TryReadTagged(element, out DataTreeValue? tagged))
                    return tagged;
                var dictionary = new DataTreeDictionary();
                foreach (JsonProperty property in element.EnumerateObject())
                    dictionary.Add(property.Name, ReadNode(property.Value));
                return dictionary;
            case JsonValueKind.Array:
                var list = new DataTreeList();
                foreach (JsonElement child in element.EnumerateArray())
                    list.Add(ReadNode(child));
                return list;
            case JsonValueKind.String:
                return new DataTreeValue(element.GetString()!);
            case JsonValueKind.True:
            case JsonValueKind.False:
                return new DataTreeValue(element.GetBoolean());
            case JsonValueKind.Null:
                return DataTreeValue.Null;
            case JsonValueKind.Number:
                string raw = element.GetRawText();
                return raw.AsSpan().IndexOfAny(".eE") >= 0
                    ? new DataTreeValue(element.GetDouble())
                    : new DataTreeValue(element.GetInt64());
            default:
                throw new InvalidDataException($"Unexpected JSON {element.ValueKind}.");
        }
    }

    private static bool TryReadTagged(JsonElement element, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DataTreeValue? value)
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
            Int32Tag => new DataTreeValue(only.Value.GetInt32()),
            DateTag => new DataTreeValue(DateTime.Parse(only.Value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)),
            BinaryTag => new DataTreeValue(only.Value.GetBytesFromBase64()),
            DoubleTag => new DataTreeValue(double.Parse(only.Value.GetString()!, CultureInfo.InvariantCulture)),
            _ => null,
        };
        return value is not null;
    }
}
