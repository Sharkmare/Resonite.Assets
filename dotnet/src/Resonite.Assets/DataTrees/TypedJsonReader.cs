using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Resonite.Assets.DataTrees;

// Input rules, syntax, then tree: three passes keep the order of errors.
internal static class TypedJsonReader
{
    public const int DefaultBufferBytes = 1 << 16;

    private static readonly JsonReaderOptions Options = new() { MaxDepth = DataTreeJson.MaxDepth };

    // A date, an optional time with optional seconds and fraction, and after a time an optional zone.
    private static readonly Regex IsoTime = new(
        @"\A([0-9]{4})-([0-9]{2})-([0-9]{2})(?:T([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,7}))?)?(?:Z|([+-])([0-9]{2}):([0-9]{2}))?)?\z",
        RegexOptions.CultureInvariant);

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
        // Reading on past the root makes the reader refuse whatever follows it.
        public bool Take(ref Utf8JsonReader reader) => false;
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
                    return Number(ref reader);
            }
        }

        private DataTreeValue Number(ref Utf8JsonReader reader)
        {
            if (reader.ValueSpan.IndexOfAny(".eE"u8) >= 0)
            {
                double number = reader.GetDouble();
                return double.IsFinite(number) ? _leaves.Of(number) : throw Refused($"{Raw(ref reader)} is not a finite double.");
            }
            return reader.TryGetInt64(out long integer) ? _leaves.Of(integer) : throw Refused($"{Raw(ref reader)} does not fit a 64-bit integer.");
        }

        private static string Raw(ref Utf8JsonReader reader) => System.Text.Encoding.UTF8.GetString(reader.ValueSpan);

        // The path of the value in hand, from the containers still open around it.
        private InvalidDataException Refused(string reason)
        {
            var path = new System.Text.StringBuilder("$");
            foreach (Frame frame in _frames.Take(_depth))
            {
                if (frame.IsList)
                    path.Append('[').Append(frame.List!.Children.Count).Append(']');
                else
                    path.Append('.').Append(frame.Name);
            }
            return new InvalidDataException($"{path}: {reason}");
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
                        long integer => throw Refused($"{integer} does not fit a 32-bit integer."),
                        _ => throw Refused("$int32 does not hold an integer."),
                    };
                case DataTreeJson.DateTag:
                    return new DataTreeValue(Date(Text(tag, value)));
                case DataTreeJson.BinaryTag:
                    if (value is not string)
                        throw Refused("$binary does not hold a string.");
                    return new DataTreeValue(bytes ?? throw Refused("$binary is not base64."));
                default:
                    return _leaves.Of(Double(Text(tag, value)));
            }
        }

        private string Text(string tag, object? value) =>
            value as string ?? throw Refused($"{tag} does not hold a string.");

        // Only the named values, which have no digits, may be NaN or an infinity.
        private double Double(string text)
        {
            if (!double.TryParse(text, CultureInfo.InvariantCulture, out double number))
                throw Refused($"'{text}' is not a double.");
            return double.IsFinite(number) || !text.Any(char.IsAsciiDigit) ? number : throw Refused($"'{text}' is not a finite double.");
        }

        private DateTime Date(string text)
        {
            Match match = IsoTime.Match(text);
            if (!match.Success)
                throw Refused($"'{text}' is not an ISO 8601 date and time.");
            int Part(int group) => match.Groups[group].Success ? int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;
            int year = Part(1), month = Part(2), day = Part(3), hour = Part(4), minute = Part(5), second = Part(6);
            int offsetHours = Part(9), offsetMinutes = Part(10);
            if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
                || hour > 23 || minute > 59 || second > 59 || offsetHours > 14 || offsetMinutes > 59)
                throw Refused($"'{text}' is not an ISO 8601 date and time.");
            long fraction = long.Parse(match.Groups[7].Value.PadRight(7, '0'), CultureInfo.InvariantCulture);
            long offset = (offsetHours * TimeSpan.TicksPerHour + offsetMinutes * TimeSpan.TicksPerMinute) * (match.Groups[8].Value == "-" ? -1 : 1);
            long ticks = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).Ticks + fraction - offset;
            return ticks >= 0 && ticks <= DateTime.MaxValue.Ticks
                ? new DateTime(ticks, DateTimeKind.Utc)
                : throw Refused($"'{text}' is outside the range of DateTime.");
        }
    }
}
