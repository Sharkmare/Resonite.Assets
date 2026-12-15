using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Resonite.Assets.Unity;

/// <summary>A {fileID: N} reference with guid and type for another asset (2 serialized, 3 imported, 0 built-in).</summary>
public sealed record UnityReference(long FileId, string? Guid, int? Type)
{
    public bool IsNull => FileId == 0 && Guid is null;

    public bool IsLocal => Guid is null;

    public static UnityReference? From(UnityYamlNode? node)
    {
        if (node is not UnityYamlMapping mapping || mapping.Get("fileID")?.Text is not string fileId)
            return null;
        if (!long.TryParse(fileId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsedFileId))
            return null;
        string? guid = mapping.Get("guid")?.Text;
        string? type = mapping.Get("type")?.Text;
        int? parsedType = int.TryParse(type, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;
        return new UnityReference(parsedFileId, string.IsNullOrEmpty(guid) ? null : guid, parsedType);
    }
}

/// <summary>One `--- !u!class &amp;fileID` document, a stripped one standing in for an object from the source asset.</summary>
public sealed record UnityDocument(int ClassId, long FileId, bool Stripped, string TypeName, UnityYamlNode Fields, int LineNumber)
{
    public UnityYamlNode? this[string key] => Fields[key];
}

/// <summary>A text-serialized Unity file split into documents, refusing a binary SerializedFile (no type tree).</summary>
public sealed class UnityFile
{
    public const string TagDirective = "%TAG !u! tag:unity3d.com,2011:";
    private static readonly Regex DocumentHeader = new(@"^--- !u!([0-9]+) &(-?[0-9]+)( stripped)?$", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public IReadOnlyList<UnityDocument> Documents { get; }

    private UnityFile(IReadOnlyList<UnityDocument> documents) => Documents = documents;

    public UnityDocument? Document(long fileId) => Documents.FirstOrDefault(document => document.FileId == fileId);

    public static UnityFile Read(string path) => Read(File.ReadAllBytes(path), Path.GetFileName(path));

    public static bool IsTextSerialized(ReadOnlySpan<byte> bytes) => StripBom(bytes).StartsWith("%YAML"u8);

    public static UnityFile Read(byte[] bytes, string source = "file")
    {
        if (!IsTextSerialized(bytes))
            throw new InvalidDataException($"{source} is not a text-serialized Unity file (it does not start with %YAML); a binary SerializedFile is not read.");
        string[] lines = Text(bytes, source).Split('\n');
        int index = 0;
        bool sawTag = false;
        for (; index < lines.Length && !lines[index].StartsWith("---", StringComparison.Ordinal); index++)
        {
            string directive = lines[index].TrimEnd(' ');
            if (directive.Length == 0 || directive.StartsWith('#'))
                continue;
            if (directive.StartsWith("%YAML 1.", StringComparison.Ordinal))
                continue;
            if (directive == TagDirective)
            {
                sawTag = true;
                continue;
            }
            throw UnityYaml.Refuse(source, index + 1, $"the directive '{directive}', where Unity writes only %YAML and its %TAG !u!");
        }
        if (!sawTag && index < lines.Length)
            throw UnityYaml.Refuse(source, index + 1, $"a document before the '{TagDirective}' directive");

        List<UnityDocument> documents = [];
        HashSet<long> fileIds = [];
        while (index < lines.Length)
        {
            int headerLine = index;
            Match header = DocumentHeader.Match(lines[index].TrimEnd(' '));
            if (!header.Success)
                throw UnityYaml.Refuse(source, index + 1, $"'{lines[index]}' is not a '--- !u!<class> &<fileID>' document header");
            index++;
            int bodyStart = index;
            while (index < lines.Length && !lines[index].StartsWith("---", StringComparison.Ordinal))
            {
                if (lines[index].StartsWith("...", StringComparison.Ordinal))
                    throw UnityYaml.Refuse(source, index + 1, "a document end marker ('...'), which Unity does not write");
                index++;
            }
            if (!int.TryParse(header.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int classId)
                || !long.TryParse(header.Groups[2].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long fileId))
                throw UnityYaml.Refuse(source, headerLine + 1, "a class id or fileID out of range");
            if (!fileIds.Add(fileId))
                throw UnityYaml.Refuse(source, headerLine + 1, $"the fileID {fileId} is given to two documents");
            string body = string.Join('\n', lines, bodyStart, index - bodyStart);
            UnityYamlNode node = UnityYaml.Parse(body, source, bodyStart + 1);
            (string typeName, UnityYamlNode fields) = node switch
            {
                UnityYamlMapping { Entries.Count: 1 } mapping => (mapping.Entries[0].Key, mapping.Entries[0].Value),
                UnityYamlScalar { Value.Length: 0 } => (string.Empty, (UnityYamlNode)new UnityYamlMapping([])),
                _ => throw UnityYaml.Refuse(source, bodyStart + 1, "a document whose body is not one 'TypeName:' mapping"),
            };
            if (fields is UnityYamlScalar { Value.Length: 0 })
                fields = new UnityYamlMapping([]);
            documents.Add(new UnityDocument(classId, fileId, header.Groups[3].Success, typeName, fields, headerLine + 1));
        }
        return new UnityFile(documents);
    }

    /// <summary>A .meta file: one mapping with no document header.</summary>
    public static UnityYamlMapping ReadMeta(byte[] bytes, string source = "meta")
    {
        UnityYamlNode node = UnityYaml.Parse(Text(bytes, source), source);
        return node as UnityYamlMapping ?? throw new InvalidDataException($"{source} is not a mapping of import settings.");
    }

    private static ReadOnlySpan<byte> StripBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;

    internal static string Text(byte[] bytes, string source)
    {
        try
        {
            return StrictUtf8.GetString(StripBom(bytes)).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"{source} is not UTF-8: {error.Message}", error);
        }
    }
}
