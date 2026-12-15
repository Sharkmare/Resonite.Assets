using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace Resonite.Assets.ImageOracle;

/// <summary>A file on disk, or an image embedded in a .glb, named file#image-index.</summary>
public sealed record CorpusItem(string Name, Func<byte[]> Load);

public static class CorpusInputs
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;

    /// <summary>Sorted by path before every stride-th is taken, so a sample is the same on every run.</summary>
    public static List<CorpusItem> Collect(IEnumerable<string> roots, IReadOnlySet<string> extensions, bool includeGlb, bool glbOnly, int stride, int limit)
    {
        var paths = new List<string>();
        foreach (string root in roots)
        {
            if (File.Exists(root))
            {
                paths.Add(Path.GetFullPath(root));
                continue;
            }
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string path in Directory.EnumerateFiles(root, "*", options))
            {
                string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                if ((!glbOnly && extensions.Contains(extension)) || (includeGlb && extension == "glb")) paths.Add(path);
            }
        }
        paths.Sort(StringComparer.Ordinal);
        var items = new List<CorpusItem>();
        for (int index = 0; index < paths.Count && items.Count < limit; index += stride)
        {
            string path = paths[index];
            if (Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            {
                foreach (CorpusItem embedded in GlbImages(path, extensions))
                {
                    if (items.Count >= limit) break;
                    items.Add(embedded);
                }
            }
            else
            {
                items.Add(new CorpusItem(path, () => File.ReadAllBytes(path)));
            }
        }
        return items;
    }

    /// <summary>Read again at comparison, so many large .glb files are never held in memory at once.</summary>
    private static byte[] ReadRange(string path, long start, int length)
    {
        using var handle = File.OpenHandle(path);
        var bytes = new byte[length];
        RandomAccess.Read(handle, bytes, start);
        return bytes;
    }

    private static IEnumerable<CorpusItem> GlbImages(string path, IReadOnlySet<string> extensions)
    {
        byte[] file;
        JsonNode? json;
        int binaryStart, binaryLength;
        try
        {
            file = File.ReadAllBytes(path);
            if (file.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(file) != GlbMagic) yield break;
            int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(12));
            if (BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(16)) != JsonChunk) yield break;
            json = JsonNode.Parse(file.AsSpan(20, jsonLength));
            int binaryHeader = 20 + jsonLength;
            if (file.Length < binaryHeader + 8 || BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(binaryHeader + 4)) != BinaryChunk) yield break;
            binaryLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(binaryHeader));
            binaryStart = binaryHeader + 8;
        }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or ArgumentException)
        {
            yield break;
        }
        if (json?["images"] is not JsonArray images || json["bufferViews"] is not JsonArray views) yield break;
        for (int index = 0; index < images.Count; index++)
        {
            JsonNode? image = images[index];
            string mime = image?["mimeType"]?.GetValue<string>() ?? "";
            string extension = mime switch { "image/png" => "png", "image/jpeg" => "jpg", _ => "" };
            if (!extensions.Contains(extension) && !(extension == "jpg" && extensions.Contains("jpeg"))) continue;
            if (image?["bufferView"] is not JsonValue viewIndex) continue;
            JsonNode? view = views[viewIndex.GetValue<int>()];
            if (view?["buffer"]?.GetValue<int>() != 0) continue;
            int offset = view["byteOffset"]?.GetValue<int>() ?? 0;
            int length = view["byteLength"]!.GetValue<int>();
            if (offset + length > binaryLength) continue;
            int start = binaryStart + offset;
            yield return new CorpusItem($"{path}#{index}.{extension}", () => ReadRange(path, start, length));
        }
    }
}
