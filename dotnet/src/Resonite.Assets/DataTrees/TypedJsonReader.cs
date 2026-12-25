using System.Globalization;
using System.Text.Json;

namespace Resonite.Assets.DataTrees;

// Input rules, syntax, then tree: three passes keep the order of errors.
internal static class TypedJsonReader
{
    public const int DefaultBufferBytes = 1 << 16;

    private static readonly JsonReaderOptions Options = new() { MaxDepth = DataTreeJson.MaxDepth };

    private interface ITokenSink
    {
        bool Take(ref Utf8JsonReader reader);
    }

    public static DataTreeNode Read(Stream input, int bufferBytes = DefaultBufferBytes)
    {
        long start = input.Position;
        JsonInput.Validate(input, bufferBytes);
        input.Position = start;
        Pump(input, bufferBytes, new SyntaxCheck());
        input.Position = start;
        var builder = new TreeBuilder();
        Pump(input, bufferBytes, builder);
        return builder.Root!;
    }

    public static DataTreeNode Read(ReadOnlySpan<byte> utf8Json)
    {
        JsonInput.Validate(utf8Json);
        var check = new SyntaxCheck();
        var state = new JsonReaderState(Options);
        Drain(utf8Json, true, ref state, check);
        var builder = new TreeBuilder();
        state = new JsonReaderState(Options);
        Drain(utf8Json, true, ref state, builder);
        return builder.Root!;
    }

    private static void Pump(Stream input, int bufferBytes, ITokenSink sink)
    {
        byte[] buffer = new byte[bufferBytes];
        var state = new JsonReaderState(Options);
        int filled = 0;
        while (true)
        {
            int read = input.ReadAtLeast(buffer.AsSpan(filled), buffer.Length - filled, throwOnEndOfStream: false);
            filled += read;
            bool final = filled < buffer.Length;
            (bool done, int used) = Drain(buffer.AsSpan(0, filled), final, ref state, sink);
            if (done || final)
                return;
            buffer.AsSpan(used, filled - used).CopyTo(buffer);
            filled -= used;
            if (filled == buffer.Length)
                Array.Resize(ref buffer, checked((int)Math.Min(buffer.Length * 2L, Array.MaxLength)));
        }
    }

    // Stops after the first value, as JsonDocument.ParseValue does.
    private static (bool Done, int Used) Drain(ReadOnlySpan<byte> utf8Json, bool final, ref JsonReaderState state, ITokenSink sink)
    {
        var reader = new Utf8JsonReader(utf8Json, final, state);
        bool done = false;
        while (!done && reader.Read())
            done = sink.Take(ref reader);
        state = reader.CurrentState;
        return (done, (int)reader.BytesConsumed);
    }

    private sealed class SyntaxCheck : ITokenSink
    {
        public bool Take(ref Utf8JsonReader reader) =>
            reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray);
    }

    private sealed class Frame
    {
        public bool IsList;
        public DataTreeList? List;
        public DataTreeDictionary? Dictionary;
        public string? Name;
        public int Properties;
        // A lone tag name's value, a tagged value if the object ends here.
        public DataTreeNode? Held;
        public byte[]? HeldBytes;
    }

    private sealed class TreeBuilder : ITokenSink
    {
        private readonly SharedLeaves _leaves = new();
        private readonly List<Frame> _frames = [];
        private int _depth;

        public DataTreeNode? Root { get; private set; }

        public bool Take(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    Open(isList: false);
                    return false;
                case JsonTokenType.StartArray:
                    Open(isList: true);
                    return false;
                case JsonTokenType.PropertyName:
                    Name(reader.GetString()!);
                    return false;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    return Add(Close());
                default:
                    return Add(Leaf(ref reader));
            }
        }

        private void Open(bool isList)
        {
            if (_depth == _frames.Count)
                _frames.Add(new Frame());
            Frame frame = _frames[_depth++];
            (frame.IsList, frame.List, frame.Dictionary) = (isList, isList ? new DataTreeList() : null, null);
            (frame.Name, frame.Properties, frame.Held, frame.HeldBytes) = (null, 0, null, null);
        }

        private void Name(string name)
        {
            Frame frame = _frames[_depth - 1];
            // A second property makes the first an ordinary entry under its tag name.
            if (frame.Held is { } held)
            {
                Insert(frame, frame.Name!, held);
                frame.Held = null;
            }
            frame.Name = name;
            frame.Properties++;
        }

        private static void Insert(Frame frame, string name, DataTreeNode node) => (frame.Dictionary ??= new DataTreeDictionary()).Add(name, node);

        private bool Add(DataTreeNode node)
        {
            if (_depth == 0)
            {
                Root = node;
                return true;
            }
            Frame frame = _frames[_depth - 1];
            if (frame.IsList)
                frame.List!.Add(node);
            else if (frame.Properties == 1 && IsTag(frame.Name!))
                frame.Held = node;
            else
                Insert(frame, frame.Name!, node);
            return false;
        }

        private DataTreeNode Close()
        {
            Frame frame = _frames[--_depth];
            if (frame.IsList)
                return frame.List!;
            if (frame.Held is { } held)
                return Tagged(frame.Name!, held, frame.HeldBytes);
            return frame.Dictionary ?? new DataTreeDictionary();
        }

        private DataTreeNode Leaf(ref Utf8JsonReader reader)
        {
            Frame? frame = _depth > 0 ? _frames[_depth - 1] : null;
            bool onlyProperty = frame is { IsList: false, Properties: 1 };
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    if (onlyProperty && frame!.Name == DataTreeJson.BinaryTag)
                        frame.HeldBytes = reader.TryGetBytesFromBase64(out byte[]? bytes) ? bytes : null;
                    return new DataTreeValue(reader.GetString()!);
                case JsonTokenType.True:
                case JsonTokenType.False:
                    return SharedLeaves.Of(reader.GetBoolean());
                case JsonTokenType.Null:
                    return DataTreeValue.Null;
                default:
                    return reader.ValueSpan.IndexOfAny(".eE"u8) >= 0 ? _leaves.Of(reader.GetDouble()) : _leaves.Of(reader.GetInt64());
            }
        }

        private static bool IsTag(string name) => name is DataTreeJson.Int32Tag or DataTreeJson.DateTag or DataTreeJson.BinaryTag or DataTreeJson.DoubleTag;

        // The exceptions are the ones the JsonElement getters threw for the same input.
        private DataTreeNode Tagged(string tag, DataTreeNode content, byte[]? bytes)
        {
            object? value = content is DataTreeValue leaf ? leaf.Value : content;
            switch (tag)
            {
                case DataTreeJson.Int32Tag:
                    return value switch
                    {
                        long integer when integer is >= int.MinValue and <= int.MaxValue => _leaves.Of((int)integer),
                        long or double => throw new FormatException("$int32 does not hold a 32-bit integer."),
                        _ => throw new InvalidOperationException("$int32 does not hold a number."),
                    };
                case DataTreeJson.DateTag:
                    return new DataTreeValue(DateTime.Parse(Text(tag, value)!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
                case DataTreeJson.BinaryTag:
                    if (value is not string)
                        throw new InvalidOperationException("$binary does not hold a string.");
                    return new DataTreeValue(bytes ?? throw new FormatException("$binary is not base64."));
                default:
                    return _leaves.Of(double.Parse(Text(tag, value)!, CultureInfo.InvariantCulture));
            }
        }

        private static string? Text(string tag, object? value) =>
            value is null or string ? (string?)value : throw new InvalidOperationException($"{tag} does not hold a string.");
    }
}
