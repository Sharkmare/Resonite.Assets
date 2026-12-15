using System.Globalization;
using System.Text;

namespace Resonite.Assets.Unity;

/// <summary>A Unity YAML node with text scalars, as only the reading field knows if On is a bool or a name.</summary>
public abstract record UnityYamlNode
{
    public UnityYamlNode? this[string key] => this is UnityYamlMapping mapping ? mapping.Get(key) : null;

    public string? Text => (this as UnityYamlScalar)?.Value;
}

public sealed record UnityYamlScalar(string Value) : UnityYamlNode
{
    public static readonly UnityYamlScalar Empty = new(string.Empty);
}

public sealed record UnityYamlSequence(IReadOnlyList<UnityYamlNode> Items) : UnityYamlNode;

public sealed record UnityYamlMapping(IReadOnlyList<KeyValuePair<string, UnityYamlNode>> Entries) : UnityYamlNode
{
    public bool HasRepeatedKeys => Entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != Entries.Count;

    /// <summary>Every value under the key in file order, more than one only in Unity 5's repeated `data:` maps.</summary>
    public IEnumerable<UnityYamlNode> GetAll(string key) => Entries.Where(entry => entry.Key == key).Select(entry => entry.Value);

    /// <summary>The first value given under the key.</summary>
    public UnityYamlNode? Get(string key)
    {
        foreach (KeyValuePair<string, UnityYamlNode> entry in Entries)
        {
            if (entry.Key == key)
                return entry.Value;
        }
        return null;
    }
}

/// <summary>Only the YAML Unity writes, keeping a repeated key because Unity 5 wrote material maps that way.</summary>
public static class UnityYaml
{
    /// <summary>Parses one document body: the lines after a `--- !u!` header, or a whole .meta file.</summary>
    public static UnityYamlNode Parse(string body, string source = "document", int firstLineNumber = 1) =>
        new BlockParser(body, source, firstLineNumber).Document();

    /// <summary>Nesting past this is refused so a crafted file cannot exhaust the stack (Unity nests a few dozen).</summary>
    public const int MaximumDepth = 256;

    internal static InvalidDataException Refuse(string source, int lineNumber, string reason) =>
        new($"{source}, line {lineNumber.ToString(CultureInfo.InvariantCulture)}: {reason}");

    private sealed class BlockParser
    {
        private readonly string[] lines;
        private readonly string source;
        private readonly int firstLineNumber;
        private int line;
        /// <summary>The column after a sequence entry's "- ", where its content is parsed as a line of its own.</summary>
        private int column;
        private int depth;

        public BlockParser(string body, string source, int firstLineNumber)
        {
            lines = body.Split('\n');
            this.source = source;
            this.firstLineNumber = firstLineNumber;
        }

        public UnityYamlNode Document()
        {
            SkipEmptyLines();
            if (AtEnd)
                return UnityYamlScalar.Empty;
            UnityYamlNode node = BlockNode(-1);
            SkipEmptyLines();
            if (!AtEnd)
                throw Error("content after the end of the document's top node");
            return node;
        }

        private bool AtEnd => line >= lines.Length;

        private InvalidDataException Error(string reason) => Refuse(source, firstLineNumber + Math.Min(line, lines.Length - 1), reason);

        private (int Indent, string Text) Current()
        {
            string raw = lines[line];
            int indent = column;
            while (indent < raw.Length && raw[indent] == ' ')
                indent++;
            if (indent < raw.Length && raw[indent] == '\t' && raw.AsSpan(column, indent - column).IsWhiteSpace())
                throw Error("a tab in indentation");
            return (indent, raw[indent..].TrimEnd(' ', '\t'));
        }

        private void NextLine()
        {
            line++;
            column = 0;
        }

        private static bool IsEmptyOrComment(string raw)
        {
            string trimmed = raw.TrimStart(' ', '\t');
            return trimmed.Length == 0 || trimmed[0] == '#';
        }

        private void SkipEmptyLines()
        {
            if (!AtEnd && column > 0)
            {
                if (!IsEmptyOrComment(lines[line][column..]))
                    return;
                NextLine();
            }
            while (!AtEnd && IsEmptyOrComment(lines[line]))
                NextLine();
        }

        private static bool IsSequenceEntry(string text) => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

        /// <summary>The node that starts at the current line, which must be indented past its owner.</summary>
        private UnityYamlNode BlockNode(int ownerIndent) => Nested(() =>
        {
            (int indent, string text) = Current();
            if (IsSequenceEntry(text))
                return Sequence(indent);
            if (SplitKey(text) is not null)
                return Mapping(indent);
            return InlineValue(text, indent, ownerIndent);
        });

        private T Nested<T>(Func<T> parse)
        {
            if (++depth > MaximumDepth)
                throw Error($"nodes nest deeper than {MaximumDepth.ToString(CultureInfo.InvariantCulture)}");
            try
            {
                return parse();
            }
            finally
            {
                depth--;
            }
        }

        private UnityYamlMapping Mapping(int indent)
        {
            List<KeyValuePair<string, UnityYamlNode>> entries = [];
            while (true)
            {
                SkipEmptyLines();
                if (AtEnd)
                    break;
                (int lineIndent, string text) = Current();
                if (lineIndent < indent || (lineIndent == indent && IsSequenceEntry(text)))
                    break;
                if (lineIndent > indent)
                    throw Error("a line indented deeper than the mapping it is in");
                (string key, int valueOffset) = SplitKey(text) ?? throw Error($"'{Shorten(text)}' is not a 'key: value' line");
                entries.Add(new(key, ValueAfterIndicator(text, lineIndent, valueOffset, indentlessSequenceAllowed: true)));
            }
            return new UnityYamlMapping(entries);
        }

        private UnityYamlSequence Sequence(int indent)
        {
            List<UnityYamlNode> items = [];
            while (true)
            {
                SkipEmptyLines();
                if (AtEnd)
                    break;
                (int lineIndent, string text) = Current();
                if (lineIndent != indent || !IsSequenceEntry(text))
                {
                    if (lineIndent > indent)
                        throw Error("a line indented deeper than the sequence it is in");
                    break;
                }
                items.Add(ValueAfterIndicator(text, lineIndent, 1, indentlessSequenceAllowed: false));
            }
            return new UnityYamlSequence(items);
        }

        /// <summary>The value after a key's colon or an entry's dash, starting on the same line or the next one.</summary>
        private UnityYamlNode ValueAfterIndicator(string text, int ownerIndent, int offset, bool indentlessSequenceAllowed)
        {
            int spaces = 0;
            while (offset + spaces < text.Length && text[offset + spaces] == ' ')
                spaces++;
            string rest = text[(offset + spaces)..];
            if (rest.Length > 0 && rest[0] != '#')
            {
                if (offset + spaces > offset)
                {
                    column = ownerIndent + offset + spaces;
                    // A mapping value cannot open a block collection on its key's line, though a sequence entry can.
                    if (indentlessSequenceAllowed && (IsSequenceEntry(rest) || SplitKey(rest) is not null))
                        throw Error($"a block collection on the same line as its key ('{Shorten(text)}')");
                    return BlockNode(ownerIndent);
                }
                throw Error($"'{Shorten(text)}' needs a space after its indicator");
            }
            NextLine();
            SkipEmptyLines();
            if (AtEnd)
                return UnityYamlScalar.Empty;
            (int nextIndent, string next) = Current();
            if (nextIndent > ownerIndent)
                return BlockNode(ownerIndent);
            if (indentlessSequenceAllowed && nextIndent == ownerIndent && IsSequenceEntry(next))
                return Sequence(nextIndent);
            return UnityYamlScalar.Empty;
        }

        /// <summary>A scalar or flow collection starting on this line, continuing on lines indented past the owner.</summary>
        private UnityYamlNode InlineValue(string text, int indent, int ownerIndent)
        {
            char first = text[0];
            switch (first)
            {
                case '|':
                case '>':
                    throw Error("a block scalar ('|' or '>'), which Unity does not write");
                case '&':
                    throw Error("an anchor ('&'), which Unity writes only in document headers");
                case '*':
                    throw Error("an alias ('*'), which Unity does not write");
                case '!':
                    throw Error("a tag ('!'), which Unity writes only in document headers");
                case '%':
                case '@':
                case '`':
                    throw Error($"a value starting with the reserved indicator '{first}'");
                case '?' when text.Length == 1 || text[1] == ' ':
                    throw Error("a complex key ('?'), which Unity does not write");
                case '-' when text.Length == 1 || text[1] == ' ':
                    throw Error("a sequence entry where a value of a mapping key was expected");
                case ',' or ']' or '}':
                    throw Error($"a value starting with the flow indicator '{first}'");
                case ':' when text.Length == 1 || text[1] == ' ':
                    throw Error("a value starting with ': '");
            }
            if (first is '{' or '[' or '"' or '\'')
                return QuotedOrFlow(indent);
            return PlainScalar(text, ownerIndent);
        }

        private UnityYamlNode QuotedOrFlow(int indent)
        {
            // Line breaks are kept, as quoted scalars fold them and flow collections read them as spaces.
            StringBuilder gathered = new(lines[line][indent..]);
            int startLine = line;
            while (true)
            {
                int end = ClosingPosition(gathered.ToString());
                if (end >= 0)
                {
                    string all = gathered.ToString();
                    string trailing = all[(end + 1)..].TrimStart(' ', '\t');
                    if (trailing.Length > 0 && trailing[0] != '#')
                        throw Error($"text '{Shorten(trailing)}' after a closed value");
                    NextLine();
                    return new FlowParser(all[..(end + 1)], this).Node();
                }
                if (line + 1 >= lines.Length)
                    throw Refuse(source, firstLineNumber + startLine, "a quoted scalar or flow collection that is never closed");
                line++;
                gathered.Append('\n').Append(lines[line]);
            }
        }

        /// <summary>The index of the character closing the quoted scalar or flow collection the text starts with, or -1.</summary>
        private static int ClosingPosition(string text)
        {
            int depth = 0;
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                if (character == '\'')
                {
                    index++;
                    while (index < text.Length && !(text[index] == '\'' && (index + 1 >= text.Length || text[index + 1] != '\'')))
                        index += text[index] == '\'' ? 2 : 1;
                    if (index >= text.Length)
                        return -1;
                }
                else if (character == '"')
                {
                    index++;
                    while (index < text.Length && text[index] != '"')
                        index += text[index] == '\\' ? 2 : 1;
                    if (index >= text.Length)
                        return -1;
                }
                else if (character is '{' or '[')
                {
                    depth++;
                }
                else if (character is '}' or ']')
                {
                    depth--;
                }
                else if (character == '#' && depth > 0 && index > 0 && text[index - 1] is ' ' or '\n')
                {
                    int lineEnd = text.IndexOf('\n', index);
                    if (lineEnd < 0)
                        return -1;
                    index = lineEnd;
                    continue;
                }
                if (depth == 0)
                    return index;
            }
            return -1;
        }

        private UnityYamlScalar PlainScalar(string firstText, int ownerIndent)
        {
            StringBuilder value = new(PlainLine(firstText));
            NextLine();
            int pendingBreaks = 0;
            while (!AtEnd)
            {
                string raw = lines[line];
                if (raw.Trim(' ', '\t').Length == 0)
                {
                    pendingBreaks++;
                    line++;
                    continue;
                }
                int indent = 0;
                while (indent < raw.Length && raw[indent] == ' ')
                    indent++;
                string content = raw[indent..].TrimEnd(' ', '\t');
                if (indent <= ownerIndent || content[0] == '#')
                    break;
                value.Append(pendingBreaks == 0 ? " " : new string('\n', pendingBreaks));
                pendingBreaks = 0;
                value.Append(PlainLine(content));
                line++;
            }
            // Blank lines after the scalar belong to the layout, so step back to skip them as layout.
            line -= pendingBreaks;
            column = 0;
            return new UnityYamlScalar(value.ToString());
        }

        private string PlainLine(string text)
        {
            int comment = text.IndexOf(" #", StringComparison.Ordinal);
            string value = (comment >= 0 ? text[..comment] : text).TrimEnd(' ', '\t');
            if (value.Contains(": ", StringComparison.Ordinal) || value.EndsWith(':'))
                throw Error($"a plain scalar holding ': ' ('{Shorten(value)}'), which YAML reads as a nested mapping");
            return value;
        }

        /// <summary>The key of a 'key: value' line and the offset of the character after its colon, or null.</summary>
        private (string Key, int ValueOffset)? SplitKey(string text)
        {
            if (text.Length == 0 || IsSequenceEntry(text))
                return null;
            if (text[0] is '"' or '\'')
            {
                int end = ClosingPosition(text);
                if (end < 0 || end + 1 >= text.Length || text[end + 1] != ':' || (end + 2 < text.Length && text[end + 2] != ' '))
                    return null;
                string key = ((UnityYamlScalar)new FlowParser(text[..(end + 1)], this).Node()).Value;
                return (key, end + 2);
            }
            if (text[0] is '{' or '[' or '#' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`')
                return null;
            if (text[0] == '?' && (text.Length == 1 || text[1] == ' '))
                return null;
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] == '#' && index > 0 && text[index - 1] == ' ')
                    return null;
                if (text[index] == ':' && (index + 1 == text.Length || text[index + 1] == ' '))
                    return (text[..index].TrimEnd(' '), index + 1);
            }
            return null;
        }

        private static string Shorten(string text) => text.Length <= 60 ? text : text[..57] + "...";

        /// <summary>Flow collections and quoted scalars, from their gathered text (line breaks included).</summary>
        private sealed class FlowParser(string text, BlockParser owner)
        {
            private int position;

            public UnityYamlNode Node()
            {
                UnityYamlNode node = Value();
                SkipSpace();
                if (position != text.Length)
                    throw owner.Error($"text after the end of a flow value: '{Shorten(text[position..])}'");
                return node;
            }

            private void SkipSpace()
            {
                while (position < text.Length)
                {
                    char character = text[position];
                    if (character is ' ' or '\t' or '\n')
                    {
                        position++;
                    }
                    else if (character == '#' && (position == 0 || text[position - 1] is ' ' or '\n'))
                    {
                        int lineEnd = text.IndexOf('\n', position);
                        position = lineEnd < 0 ? text.Length : lineEnd;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            private UnityYamlNode Value()
            {
                SkipSpace();
                if (position >= text.Length)
                    return UnityYamlScalar.Empty;
                return text[position] switch
                {
                    '{' => owner.Nested(FlowMapping),
                    '[' => owner.Nested(FlowSequence),
                    '\'' => new UnityYamlScalar(SingleQuoted()),
                    '"' => new UnityYamlScalar(DoubleQuoted()),
                    '&' => throw owner.Error("an anchor ('&') in a flow collection"),
                    '*' => throw owner.Error("an alias ('*') in a flow collection"),
                    '!' => throw owner.Error("a tag ('!') in a flow collection"),
                    '|' or '>' => throw owner.Error("a block scalar indicator in a flow collection"),
                    _ => new UnityYamlScalar(FlowPlain()),
                };
            }

            private UnityYamlMapping FlowMapping()
            {
                position++;
                List<KeyValuePair<string, UnityYamlNode>> entries = [];
                while (true)
                {
                    SkipSpace();
                    if (position >= text.Length)
                        throw owner.Error("a flow mapping that is never closed");
                    if (text[position] == '}')
                    {
                        position++;
                        return new UnityYamlMapping(entries);
                    }
                    if (text[position] == '?' && position + 1 < text.Length && text[position + 1] is ' ' or '\n')
                        throw owner.Error("a complex key ('?') in a flow mapping");
                    UnityYamlNode keyNode = text[position] switch
                    {
                        '\'' => new UnityYamlScalar(SingleQuoted()),
                        '"' => new UnityYamlScalar(DoubleQuoted()),
                        '{' or '[' => throw owner.Error("a collection used as a key"),
                        _ => new UnityYamlScalar(FlowPlain()),
                    };
                    string key = ((UnityYamlScalar)keyNode).Value;
                    SkipSpace();
                    UnityYamlNode value = UnityYamlScalar.Empty;
                    if (position < text.Length && text[position] == ':')
                    {
                        position++;
                        SkipSpace();
                        if (position < text.Length && text[position] is not (',' or '}'))
                            value = Value();
                    }
                    entries.Add(new(key, value));
                    SkipSpace();
                    if (position < text.Length && text[position] == ',')
                        position++;
                    else if (position >= text.Length || text[position] != '}')
                        throw owner.Error("a flow mapping entry not followed by ',' or '}'");
                }
            }

            private UnityYamlSequence FlowSequence()
            {
                position++;
                List<UnityYamlNode> items = [];
                while (true)
                {
                    SkipSpace();
                    if (position >= text.Length)
                        throw owner.Error("a flow sequence that is never closed");
                    if (text[position] == ']')
                    {
                        position++;
                        return new UnityYamlSequence(items);
                    }
                    UnityYamlNode item = Value();
                    SkipSpace();
                    if (position < text.Length && text[position] == ':')
                        throw owner.Error("a single-pair mapping inside a flow sequence, which Unity does not write");
                    items.Add(item);
                    if (position < text.Length && text[position] == ',')
                        position++;
                    else if (position >= text.Length || text[position] != ']')
                        throw owner.Error("a flow sequence entry not followed by ',' or ']'");
                }
            }

            /// <summary>A plain scalar inside a flow collection ends at a flow indicator, at ': ' and at a comment.</summary>
            private string FlowPlain()
            {
                int start = position;
                while (position < text.Length)
                {
                    char character = text[position];
                    if (character is ',' or '[' or ']' or '{' or '}')
                        break;
                    if (character == ':' && (position + 1 >= text.Length || text[position + 1] is ' ' or '\n' or ',' or '}' or ']'))
                        break;
                    if (character == '#' && position > start && text[position - 1] is ' ' or '\n')
                        break;
                    position++;
                }
                return FoldPlain(text[start..position]);
            }

            private static string FoldPlain(string raw)
            {
                string[] parts = raw.Split('\n');
                StringBuilder folded = new(parts[0].Trim(' ', '\t'));
                int breaks = 0;
                for (int index = 1; index < parts.Length; index++)
                {
                    string part = parts[index].Trim(' ', '\t');
                    if (part.Length == 0)
                    {
                        breaks++;
                        continue;
                    }
                    folded.Append(breaks == 0 ? " " : new string('\n', breaks)).Append(part);
                    breaks = 0;
                }
                return folded.ToString();
            }

            private string SingleQuoted()
            {
                position++;
                StringBuilder value = new();
                // Literal white space is held until something follows it: before a line break it is folded away.
                StringBuilder pending = new();
                while (true)
                {
                    if (position >= text.Length)
                        throw owner.Error("a single-quoted scalar that is never closed");
                    char character = text[position];
                    if (character == '\'')
                    {
                        value.Append(pending);
                        pending.Clear();
                        if (position + 1 < text.Length && text[position + 1] == '\'')
                        {
                            value.Append('\'');
                            position += 2;
                            continue;
                        }
                        position++;
                        return value.ToString();
                    }
                    if (character == '\n')
                    {
                        pending.Clear();
                        FoldLineBreak(value);
                        continue;
                    }
                    if (character is ' ' or '\t')
                    {
                        pending.Append(character);
                    }
                    else
                    {
                        value.Append(pending);
                        pending.Clear();
                        value.Append(character);
                    }
                    position++;
                }
            }

            private string DoubleQuoted()
            {
                position++;
                StringBuilder value = new();
                StringBuilder pending = new();
                while (true)
                {
                    if (position >= text.Length)
                        throw owner.Error("a double-quoted scalar that is never closed");
                    char character = text[position];
                    if (character == '\n')
                    {
                        pending.Clear();
                        FoldLineBreak(value);
                        continue;
                    }
                    if (character is ' ' or '\t')
                    {
                        pending.Append(character);
                        position++;
                        continue;
                    }
                    value.Append(pending);
                    pending.Clear();
                    if (character == '"')
                    {
                        position++;
                        return value.ToString();
                    }
                    if (character != '\\')
                    {
                        value.Append(character);
                        position++;
                        continue;
                    }
                    position++;
                    if (position >= text.Length)
                        throw owner.Error("a double-quoted scalar ending in '\\'");
                    char escape = text[position++];
                    switch (escape)
                    {
                        case '\n':
                            // An escaped line break joins the lines with nothing between them.
                            while (position < text.Length && text[position] is ' ' or '\t')
                                position++;
                            break;
                        case '0': value.Append('\0'); break;
                        case 'a': value.Append('\a'); break;
                        case 'b': value.Append('\b'); break;
                        case 't': case '\t': value.Append('\t'); break;
                        case 'n': value.Append('\n'); break;
                        case 'v': value.Append('\v'); break;
                        case 'f': value.Append('\f'); break;
                        case 'r': value.Append('\r'); break;
                        case 'e': value.Append('\u001b'); break;
                        case ' ': value.Append(' '); break;
                        case '"': value.Append('"'); break;
                        case '/': value.Append('/'); break;
                        case '\\': value.Append('\\'); break;
                        case 'N': value.Append('\u0085'); break;
                        case '_': value.Append('\u00a0'); break;
                        case 'L': value.Append('\u2028'); break;
                        case 'P': value.Append('\u2029'); break;
                        case 'x': value.Append(HexEscape(2)); break;
                        case 'u': value.Append(HexEscape(4)); break;
                        case 'U': value.Append(HexEscape(8)); break;
                        default: throw owner.Error($"an unknown escape '\\{escape}' in a double-quoted scalar");
                    }
                }
            }

            private string HexEscape(int digits)
            {
                if (position + digits > text.Length
                    || !int.TryParse(text.AsSpan(position, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int codePoint)
                    || codePoint > 0x10FFFF || codePoint is >= 0xD800 and <= 0xDFFF)
                    throw owner.Error($"a '\\x', '\\u' or '\\U' escape without {digits} hex digits naming a character");
                position += digits;
                return char.ConvertFromUtf32(codePoint);
            }

            /// <summary>In quotes a break folds to a space, or a line feed per empty line after it, after the caller's trim.</summary>
            private void FoldLineBreak(StringBuilder value)
            {
                int breaks = 0;
                while (position < text.Length && text[position] == '\n')
                {
                    position++;
                    while (position < text.Length && text[position] is ' ' or '\t')
                        position++;
                    breaks++;
                }
                value.Append(breaks == 1 ? " " : new string('\n', breaks - 1));
            }
        }
    }
}
