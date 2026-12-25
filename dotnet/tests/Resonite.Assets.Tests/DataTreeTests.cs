using Newtonsoft.Json;
using Newtonsoft.Json.Bson;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public class DataTreeTests
{
    // Newtonsoft.Json.Bson is what DataTreeConverter writes with, so its bytes are the reference.
    [Fact]
    public void Bson_matches_what_Newtonsoft_writes_for_the_same_tree()
    {
        DataTreeDictionary tree = FixtureCatalog.DataTrees["every_value_kind"]();
        using var reference = new MemoryStream();
        using (var writer = new BsonDataWriter(reference) { DateTimeKindHandling = DateTimeKind.Utc })
            WriteWithNewtonsoft(writer, tree);

        Assert.Equal(reference.ToArray(), Bson.Write(tree));
    }

    [Fact]
    public void Newtonsoft_reads_every_value_back()
    {
        byte[] bson = Bson.Write(FixtureCatalog.DataTrees["every_value_kind"]());
        using var reader = new BsonDataReader(new MemoryStream(bson)) { DateTimeKindHandling = DateTimeKind.Utc };
        var tokens = new List<(JsonToken, object?)>();
        while (reader.Read())
            tokens.Add((reader.TokenType, reader.Value));

        Assert.Contains((JsonToken.Integer, (object?)(1L << 40)), tokens);
        Assert.Contains((JsonToken.String, (object?)"Schlüssel 鍵 🔑"), tokens);
        Assert.Contains((JsonToken.Date, (object?)new DateTime(2026, 6, 24, 17, 26, 6, 326, DateTimeKind.Utc)), tokens);
    }

    [Fact]
    public void Typed_json_round_trips_a_tree_256_levels_deep()
    {
        var root = new DataTreeDictionary();
        DataTreeDictionary current = root;
        for (int level = 0; level < 256; level++)
        {
            var child = new DataTreeDictionary();
            current.Add("Child", child);
            current = child;
        }

        Assert.Equal(Bson.Write(root), Bson.Write(DataTreeJson.Parse(DataTreeJson.ToJson(root))));
    }

    [Fact]
    public void Typed_json_date_without_a_zone_is_utc()
    {
        var tree = (DataTreeDictionary)DataTreeJson.Parse("{\"Date\": {\"$date\": \"2026-06-24T17:26:06.326\"}}");

        Assert.Equal(new DateTime(2026, 6, 24, 17, 26, 6, 326, DateTimeKind.Utc), ((DataTreeValue)tree["Date"]).Value);
        Assert.Equal(DateTimeKind.Utc, ((DateTime)((DataTreeValue)tree["Date"]).Value!).Kind);
    }

    [Fact]
    public void Typed_json_keeps_integer_width_dates_and_whole_doubles()
    {
        DataTreeDictionary tree = FixtureCatalog.DataTrees["every_value_kind"]();
        string json = DataTreeJson.ToJson(tree, indented: false);

        Assert.Contains("\"Int32\":{\"$int32\":-7}", json);
        Assert.Contains("\"WholeDouble\":3.0", json);
        Assert.Equal(Bson.Write(tree), Bson.Write(DataTreeJson.Parse(json)));
    }

    [Fact]
    public void Headerless_file_needs_its_compression_named()
    {
        using var file = new MemoryStream();
        DataTreeFile.Write(file, FixtureCatalog.DataTrees["every_value_kind"](), DataTreeCompression.Lzma);
        byte[] withoutHeader = file.ToArray()[9..];

        Assert.Throws<InvalidDataException>(() => DataTreeFile.Read(new MemoryStream(withoutHeader)));
        Assert.NotNull(DataTreeFile.Read(new MemoryStream(withoutHeader), DataTreeCompression.Lzma));
    }

    [Fact]
    public void Uncompressed_data_tree_is_refused_like_the_engine_does()
    {
        Assert.Throws<NotSupportedException>(() => DataTreeFile.ToArray(new DataTreeDictionary(), DataTreeCompression.None));
    }

    private static void WriteWithNewtonsoft(JsonWriter writer, DataTreeNode node)
    {
        switch (node)
        {
            case DataTreeDictionary dictionary:
                writer.WriteStartObject();
                foreach ((string key, DataTreeNode child) in dictionary.Children)
                {
                    writer.WritePropertyName(key);
                    WriteWithNewtonsoft(writer, child);
                }
                writer.WriteEndObject();
                break;
            case DataTreeList list:
                writer.WriteStartArray();
                foreach (DataTreeNode child in list.Children)
                    WriteWithNewtonsoft(writer, child);
                writer.WriteEndArray();
                break;
            case DataTreeValue { IsNull: true }:
                writer.WriteNull();
                break;
            case DataTreeValue value:
                writer.WriteValue(value.Value);
                break;
        }
    }

    [Fact]
    public void A_large_tree_leaves_the_JSON_writer_in_pieces_with_the_same_text()
    {
        var list = new DataTreeList();
        for (int index = 0; index < 40_000; index++)
            list.Add(new DataTreeValue($"Schl\u00fcssel \U0001F511 {index}"));
        var tree = new DataTreeDictionary();
        tree.Add("List", list);
        string expected = DataTreeJson.ToJson(tree);

        var bytes = new LargestWrite();
        DataTreeJson.Write(bytes, tree);
        var characters = new StringWriter();
        DataTreeJson.Write(characters, tree);

        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(bytes.ToArray()));
        Assert.Equal(expected, characters.ToString());
        Assert.InRange(bytes.Largest, 1, 1 << 17);
    }

    public static TheoryData<string> OddJson =>
    [
        "{}", "[]", "1", "\"text\"", "{} trailing", "{\"a\":1,}", "[01]", "", "  ", "{\"a\":1,\"a\":2}", "{\"$int32\":5}", "{\"$int32\":-0}", "{\"$int32\":5.0}", "{\"$int32\":1e2}",
        "{\"$int32\":3000000000}", "{\"$int32\":\"5\"}", "{\"$int32\":{}}", "{\"$int32\":null}", "{\"$int32\":5,\"b\":1}", "{\"b\":1,\"$int32\":\"x\"}", "{\"$int32\":\"x\",\"$int32\":1}",
        "{\"$double\":\"NaN\"}", "{\"$double\":null}", "{\"$double\":1}", "{\"$date\":\"2026-06-24T17:26:06.326\"}", "{\"$date\":\"never\"}", "{\"$binary\":\"AQID\"}", "{\"$binary\":\"AQ ID\"}",
        "{\"$binary\":\"!\"}", "{\"$binary\":7}", "{\"$binary\":\"!\",\"c\":[]}", "{\"long\":99999999999999999999}", "{\"a\":\"\\ud83d\\udd11 Schl\u00fcssel \U0001F511 and more text\"}",
        "{\"a\":\"\\ud800\"}", "{\"a\":\"padding padding\\udc00\"}", "{\"x\":1,\"x\":2} [", "{\"x\":1,\"x\":2,", "\uFEFF{}",
    ];

    [Theory]
    [MemberData(nameof(OddJson))]
    public void A_stream_read_in_small_pieces_gives_what_the_whole_text_gives(string json)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
        string expected = Outcome(() => DataTreeJson.Parse(utf8));
        foreach (int bufferBytes in (int[])[16, 17, 23, 64, 4096])
            Assert.Equal(expected, Outcome(() => TypedJsonReader.Read(new MemoryStream(utf8), bufferBytes)));
    }

    private static string Outcome(Func<DataTreeNode> read)
    {
        try
        {
            return Convert.ToBase64String(Bson.Write(new DataTreeList { Children = { read() } }));
        }
        catch (Exception error)
        {
            return $"{error.GetType().Name}: {(error is InvalidDataException ? error.Message : "")}";
        }
    }

    private sealed class LargestWrite : MemoryStream
    {
        public int Largest { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Largest = Math.Max(Largest, count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Largest = Math.Max(Largest, buffer.Length);
            base.Write(buffer);
        }
    }
}
