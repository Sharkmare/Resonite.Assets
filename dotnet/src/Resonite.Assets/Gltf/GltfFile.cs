using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Resonite.Assets.Gltf;

// A glTF 2.0 asset from a .glb, or a .gltf with its buffers beside it or embedded as data URIs.
public sealed class GltfFile : IDisposable
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;
    private const string Base64Marker = ";base64,";

    // Storage-changing extensions read here, so any other required extension makes the file unreadable.
    private static readonly HashSet<string> ReadableExtensions = ["KHR_mesh_quantization", "KHR_materials_unlit", "KHR_texture_transform"];

    // The most components one accessor may hold, so a hostile count is refused before allocation.
    private const long MaximumComponents = 0x7FFFFFC7;

    private readonly JsonDocument document;
    private readonly byte[][] buffers;

    // JsonElement indexes an array of objects by walking it, so each collection is listed once.
    private readonly ConcurrentDictionary<string, JsonElement[]> collections = new(StringComparer.Ordinal);

    private Dictionary<int, MeshPlacement>? placements;

    // What partial reads and checks learn once per file, so each further mesh costs only what it uses.
    private readonly ConcurrentDictionary<int, long[]> sparseEntries = new();

    internal ConcurrentDictionary<(int Joints, int Weights), SkinSetValues> SkinSets { get; } = new();

    private readonly ConcurrentDictionary<string, ILookup<string, int>> indicesByName = new(StringComparer.Ordinal);

    private GltfFile(JsonDocument document, byte[][] buffers)
    {
        this.document = document;
        this.buffers = buffers;
    }

    public JsonElement Root => document.RootElement;

    // The bytes of one buffer as loaded: the GLB binary chunk, a data URI or a file beside the .gltf.
    public ReadOnlyMemory<byte> Buffer(int index) =>
        index >= 0 && index < buffers.Length ? buffers[index] : throw new InvalidDataException($"buffers[{index}] does not exist.");

    public static GltfFile Read(string path)
    {
        using FileStream input = File.OpenRead(path);
        return Read(input, Path.GetDirectoryName(Path.GetFullPath(path)));
    }

    // baseDirectory resolves buffer URIs that name files, and a null one refuses them.
    public static GltfFile Read(Stream input, string? baseDirectory)
    {
        // Sized up front, a large file is not copied again as the buffer grows.
        int expected = input.CanSeek ? (int)Math.Clamp(input.Length - input.Position, 0, Array.MaxLength) : 0;
        using var copy = new MemoryStream(expected);
        input.CopyTo(copy);
        byte[] bytes = copy.Length == copy.Capacity ? copy.GetBuffer() : copy.ToArray();
        (byte[] json, byte[]? glbBinary) = bytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == GlbMagic
            ? SplitGlb(bytes)
            : (bytes, null);
        JsonInput.Validate(json);
        JsonDocument document = Parse(json);
        try
        {
            RequireVersion(document.RootElement);
            RequireReadable(document.RootElement);
            if (RequireIntegers(document.RootElement))
            {
                JsonDocument plain = Parse(WithPlainIntegers(document.RootElement));
                document.Dispose();
                document = plain;
            }
            return new GltfFile(document, LoadBuffers(document.RootElement, glbBinary, baseDirectory));
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    public void Dispose() => document.Dispose();

    public int Count(string collection) => Root.TryGetProperty(collection, out JsonElement items) ? items.GetArrayLength() : 0;

    public JsonElement Item(string collection, int index)
    {
        JsonElement[] items = collections.GetOrAdd(collection, name =>
            Root.TryGetProperty(name, out JsonElement array) && array.ValueKind == JsonValueKind.Array ? [.. array.EnumerateArray()] : []);
        if (index < 0 || index >= items.Length)
            throw new InvalidDataException($"{collection}[{index}] does not exist.");
        return items[index];
    }

    // Names are listed once per collection, so choosing every item of a file by name stays linear.
    public IReadOnlyList<int> IndicesNamed(string collection, string name)
    {
        ILookup<string, int> lookup = indicesByName.GetOrAdd(collection, key =>
            Enumerable.Range(0, Count(key)).ToLookup(index => GltfToMesh.NameOf(Item(key, index)), StringComparer.Ordinal));
        return [.. lookup[name]];
    }

    // Read from the nodes once, so converting every mesh of a file stays linear.
    // The one item a caller's index or name picks, or the only one when neither is given.
    internal int Select(string collection, string singular, int? chosenIndex, string? chosenName)
    {
        int count = Count(collection);
        if (chosenIndex is int index)
            return index >= 0 && index < count ? index : throw new ArgumentException($"{singular} {index} does not exist; the file has {count}.");
        if (chosenName is string name)
        {
            IReadOnlyList<int> matches = IndicesNamed(collection, name);
            return matches.Count == 1 ? matches[0] : throw new ArgumentException($"{matches.Count} {collection} are named '{name}'.");
        }
        return count switch
        {
            1 => 0,
            0 => throw new InvalidDataException($"The file has no {collection}."),
            _ => throw new ArgumentException($"The file has {count} {collection} ({string.Join(", ", Enumerable.Range(0, count).Select(candidate => $"{candidate}: '{GltfToMesh.NameOf(Item(collection, candidate))}'"))}); choose one by index or name."),
        };
    }

    internal MeshPlacement PlacementOf(int meshIndex) =>
        LazyInitializer.EnsureInitialized(ref placements, () => MeshPlacement.ByMesh(this)).GetValueOrDefault(meshIndex);

    public int AccessorCount(int accessor) => Item("accessors", accessor).GetProperty("count").GetInt32();

    public int AccessorComponents(int accessor) => ComponentsOf(Item("accessors", accessor).GetProperty("type").GetString());

    // Every component as a float, normalized integers scaled as the glTF specification says.
    public float[] ReadFloats(int accessor) => ReadFloats(accessor, null);

    // Only the named elements are read, and null means all of them.
    internal float[] ReadFloats(int accessor, int[]? elements)
    {
        JsonElement description = Item("accessors", accessor);
        int componentType = description.GetProperty("componentType").GetInt32();
        bool normalized = description.TryGetProperty("normalized", out JsonElement flag) && flag.GetBoolean();
        return ReadComponents(accessor, description, elements, (bytes, offset) => ReadFloat(bytes, offset, componentType, normalized));
    }

    // Reads unsigned integer components (indices, joints) and refuses floats.
    public uint[] ReadUnsigned(int accessor) => ReadUnsigned(accessor, (int[]?)null);

    internal uint[] ReadUnsigned(int accessor, int[]? elements)
    {
        JsonElement description = Item("accessors", accessor);
        int componentType = description.GetProperty("componentType").GetInt32();
        if (componentType is not (ComponentType.UnsignedByte or ComponentType.UnsignedShort or ComponentType.UnsignedInt))
            throw new InvalidDataException($"Accessor {accessor} has component type {componentType}, expected an unsigned integer.");
        return ReadComponents(accessor, description, elements, (bytes, offset) => ReadUnsigned(bytes, offset, componentType));
    }

    private T[] ReadComponents<T>(int accessor, JsonElement description, int[]? elements, Func<byte[], int, T> read)
    {
        int count = description.GetProperty("count").GetInt32();
        int components = ComponentsOf(description.GetProperty("type").GetString());
        int componentType = description.GetProperty("componentType").GetInt32();
        int componentSize = ComponentType.Size(componentType);
        if (count < 0 || (long)count * components > MaximumComponents)
            throw new InvalidDataException($"Accessor count {count} is out of range.");
        int length = elements?.Length ?? count;
        var values = new T[length * components];
        if (description.TryGetProperty("bufferView", out JsonElement view))
        {
            int accessorOffset = description.TryGetProperty("byteOffset", out JsonElement offset) ? offset.GetInt32() : 0;
            int elementSize = components * componentSize;
            (byte[] bytes, int start, int stride, int viewLength) = View(view.GetInt32(), elementSize);
            if (accessorOffset < 0 || (count > 0 && accessorOffset + (long)(count - 1) * stride + elementSize > viewLength))
                throw new InvalidDataException($"An accessor of {count} elements reads past the end of buffer view {view.GetInt32()}.");
            start += accessorOffset;
            for (int row = 0; row < length; row++)
            {
                int element = start + (elements is null ? row : elements[row]) * stride;
                for (int component = 0; component < components; component++)
                    values[row * components + component] = read(bytes, element + component * componentSize);
            }
        }
        if (description.TryGetProperty("sparse", out JsonElement sparse))
            ApplySparse(accessor, sparse, count, elements, values, components, componentSize, read);
        return values;
    }

    private void ApplySparse<T>(int accessor, JsonElement sparse, int elements, int[]? picked, T[] values, int components, int componentSize, Func<byte[], int, T> read)
    {
        int count = sparse.GetProperty("count").GetInt32();
        if (count < 0 || count > elements)
            throw new InvalidDataException($"A sparse accessor replaces {count} of its {elements} elements.");
        JsonElement indices = sparse.GetProperty("indices");
        int indexType = indices.GetProperty("componentType").GetInt32();
        int indexSize = ComponentType.Size(indexType);
        int indexStart = SparseStart(indices, indexSize, count);
        int valueStart = SparseStart(sparse.GetProperty("values"), components * componentSize, count);
        byte[] indexBytes = buffers[BufferOf(indices.GetProperty("bufferView").GetInt32())];
        byte[] valueBytes = buffers[BufferOf(sparse.GetProperty("values").GetProperty("bufferView").GetInt32())];
        uint Element(int entry)
        {
            uint element = ReadUnsigned(indexBytes, indexStart + entry * indexSize, indexType);
            return element < elements ? element : throw new InvalidDataException($"A sparse accessor names element {element} of {elements}.");
        }
        void Replace(int row, int entry)
        {
            for (int component = 0; component < components; component++)
                values[row * components + component] = read(valueBytes, valueStart + (entry * components + component) * componentSize);
        }
        if (picked is null)
        {
            for (int entry = 0; entry < count; entry++)
                Replace((int)Element(entry), entry);
            return;
        }
        // Each entry as element and then position, sorted, so the last entry naming an element wins.
        long[] sorted = sparseEntries.GetOrAdd(accessor, _ =>
        {
            var packed = new long[count];
            for (int entry = 0; entry < count; entry++)
                packed[entry] = ((long)Element(entry) << 32) | (uint)entry;
            Array.Sort(packed);
            return packed;
        });
        for (int row = 0; row < picked.Length; row++)
        {
            // No packed entry has all low bits set, as a position is below the count.
            int after = ~Array.BinarySearch(sorted, ((long)picked[row] << 32) | uint.MaxValue);
            if (after > 0 && (int)(sorted[after - 1] >> 32) == picked[row])
                Replace(row, (int)sorted[after - 1]);
        }
    }

    // The start in the buffer of tightly packed sparse data, checked to lie inside its buffer view.
    private int SparseStart(JsonElement part, int elementSize, int count)
    {
        int viewIndex = part.GetProperty("bufferView").GetInt32();
        (_, int start, _, int length) = View(viewIndex, elementSize);
        int offset = part.TryGetProperty("byteOffset", out JsonElement byteOffset) ? byteOffset.GetInt32() : 0;
        if (offset < 0 || offset + (long)count * elementSize > length)
            throw new InvalidDataException($"Sparse data of {count} elements reads past the end of buffer view {viewIndex}.");
        return start + offset;
    }

    private int BufferOf(int viewIndex) => Item("bufferViews", viewIndex).GetProperty("buffer").GetInt32();

    // The view's buffer, start, stride and length, after checking the view lies inside its buffer.
    private (byte[] Bytes, int Start, int Stride, int Length) View(int index, int packedElementSize)
    {
        JsonElement view = Item("bufferViews", index);
        int buffer = view.GetProperty("buffer").GetInt32();
        if (buffer < 0 || buffer >= buffers.Length)
            throw new InvalidDataException($"Buffer view {index} names buffer {buffer}, which does not exist.");
        int start = view.TryGetProperty("byteOffset", out JsonElement offset) ? offset.GetInt32() : 0;
        int length = view.GetProperty("byteLength").GetInt32();
        if (start < 0 || length < 0 || (long)start + length > buffers[buffer].Length)
            throw new InvalidDataException($"Buffer view {index} runs past the end of buffer {buffer}.");
        int stride = view.TryGetProperty("byteStride", out JsonElement byteStride) ? byteStride.GetInt32() : packedElementSize;
        if (stride < packedElementSize)
            throw new InvalidDataException($"Buffer view {index} has a stride of {stride} bytes, under the {packedElementSize} of one element.");
        return (buffers[buffer], start, stride, length);
    }

    private static float ReadFloat(byte[] bytes, int offset, int componentType, bool normalized) => componentType switch
    {
        ComponentType.Float => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset)),
        ComponentType.UnsignedByte => normalized ? bytes[offset] / 255f : bytes[offset],
        ComponentType.Byte => normalized ? MathF.Max((sbyte)bytes[offset] / 127f, -1f) : (sbyte)bytes[offset],
        ComponentType.UnsignedShort => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)),
        ComponentType.Short => normalized ? MathF.Max(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset)) / 32767f, -1f) : BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset)),
        ComponentType.UnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)),
        _ => throw new InvalidDataException($"Unknown accessor component type {componentType}."),
    };

    private static uint ReadUnsigned(byte[] bytes, int offset, int componentType) => componentType switch
    {
        ComponentType.UnsignedByte => bytes[offset],
        ComponentType.UnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset)),
        ComponentType.UnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)),
        _ => throw new InvalidDataException($"Component type {componentType} is not an unsigned integer."),
    };

    private static int ComponentsOf(string? type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => throw new NotSupportedException($"Accessor type {type} is not read."),
    };

    private static (byte[] Json, byte[]? Binary) SplitGlb(byte[] bytes)
    {
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        if (version != 2)
            throw new NotSupportedException($"GLB version {version}; only 2 is read.");
        int length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)), (uint)bytes.Length);
        byte[]? json = null, binary = null;
        for (int position = 12; position + 8 <= length;)
        {
            uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
            if (declaredLength > length - position - 8)
                throw new InvalidDataException($"A GLB chunk of {declaredLength} bytes runs past the end of the file.");
            int chunkLength = (int)declaredLength;
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position + 4));
            byte[] chunk = bytes.AsSpan(position + 8, chunkLength).ToArray();
            if (chunkType == JsonChunk)
                json ??= chunk;
            else if (chunkType == BinaryChunk)
                binary ??= chunk;
            position += 8 + chunkLength;
        }
        return (json ?? throw new InvalidDataException("GLB has no JSON chunk."), binary);
    }

    // Every member read as an integer, where * stands for each entry of an array or object.
    private static readonly string[] IntegerMembers =
    [
        "scenes.*.nodes.*", "nodes.*.mesh", "nodes.*.skin", "nodes.*.children.*",
        "skins.*.inverseBindMatrices", "skins.*.skeleton", "skins.*.joints.*",
        "buffers.*.byteLength", "bufferViews.*.buffer", "bufferViews.*.byteOffset", "bufferViews.*.byteLength", "bufferViews.*.byteStride",
        "accessors.*.bufferView", "accessors.*.byteOffset", "accessors.*.componentType", "accessors.*.count", "accessors.*.sparse.count",
        "accessors.*.sparse.indices.bufferView", "accessors.*.sparse.indices.byteOffset", "accessors.*.sparse.indices.componentType",
        "accessors.*.sparse.values.bufferView", "accessors.*.sparse.values.byteOffset",
        "meshes.*.primitives.*.indices", "meshes.*.primitives.*.material", "meshes.*.primitives.*.mode",
        "meshes.*.primitives.*.attributes.*", "meshes.*.primitives.*.targets.*.*",
        "animations.*.channels.*.sampler", "animations.*.channels.*.target.node", "animations.*.samplers.*.input", "animations.*.samplers.*.output",
        "images.*.bufferView",
    ];

    private static JsonDocument Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"The glTF JSON cannot be read: {error.Message}", error);
        }
    }

    // True when an integer is written like 3.0 or 3e0, which GetInt32 cannot read.
    private static bool RequireIntegers(JsonElement root)
    {
        bool rewritten = false;
        foreach (string member in IntegerMembers)
            RequireIntegers(root, member.Split('.'), 0, "", ref rewritten);
        return rewritten;
    }

    // Written member by member, as a JsonNode tree refuses a repeated key.
    private static byte[] WithPlainIntegers(JsonElement root)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
            WritePlain(writer, root, [.. IntegerMembers.Select(member => member.Split('.'))], 0);
        return output.ToArray();
    }

    private static void WritePlain(Utf8JsonWriter writer, JsonElement element, string[][] members, int depth)
    {
        if (members.Any(parts => parts.Length == depth))
            writer.WriteNumberValue((int)element.GetDouble());
        else if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty entry in element.EnumerateObject())
            {
                writer.WritePropertyName(entry.Name);
                WritePlain(writer, entry.Value, [.. members.Where(parts => parts[depth] == "*" || entry.NameEquals(parts[depth]))], depth + 1);
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            string[][] inside = [.. members.Where(parts => parts[depth] == "*")];
            writer.WriteStartArray();
            foreach (JsonElement entry in element.EnumerateArray())
                WritePlain(writer, entry, inside, depth + 1);
            writer.WriteEndArray();
        }
        else
            element.WriteTo(writer);
    }

    internal static int Int32Of(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double value) && value == Math.Floor(value) && value >= int.MinValue && value <= int.MaxValue
            ? (int)value
            : throw new InvalidDataException($"{path} is {element.GetRawText()}, not a 32-bit integer.");

    private static void RequireIntegers(JsonElement element, string[] parts, int depth, string path, ref bool rewritten)
    {
        if (depth == parts.Length)
        {
            Int32Of(element, path);
            rewritten |= !int.TryParse(element.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
            return;
        }
        string part = parts[depth];
        if (part == "*" && element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement entry in element.EnumerateArray())
                RequireIntegers(entry, parts, depth + 1, $"{path}[{index++}]", ref rewritten);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in element.EnumerateObject())
                if (part == "*" || entry.NameEquals(part))
                    RequireIntegers(entry.Value, parts, depth + 1, path.Length == 0 ? entry.Name : $"{path}.{entry.Name}", ref rewritten);
        }
    }

    private static void RequireVersion(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("asset", out JsonElement asset) && asset.ValueKind == JsonValueKind.Object
            && asset.TryGetProperty("version", out JsonElement version) && version.ValueKind == JsonValueKind.String
            && version.GetString()!.Split('.')[0] == "1")
            throw new NotSupportedException($"glTF version {version.GetString()}; only 2 is read.");
    }

    private static void RequireReadable(JsonElement root)
    {
        if (!root.TryGetProperty("extensionsRequired", out JsonElement required))
            return;
        string[] unreadable = [.. required.EnumerateArray().Select(name => name.GetString() ?? "").Where(name => !ReadableExtensions.Contains(name))];
        if (unreadable.Length > 0)
            throw new NotSupportedException($"The file requires glTF extensions this library does not read: {string.Join(", ", unreadable)}.");
    }

    private static byte[][] LoadBuffers(JsonElement root, byte[]? glbBinary, string? baseDirectory)
    {
        if (!root.TryGetProperty("buffers", out JsonElement buffers))
            return [];
        var loaded = new byte[buffers.GetArrayLength()][];
        int index = 0;
        foreach (JsonElement buffer in buffers.EnumerateArray())
        {
            loaded[index] = buffer.TryGetProperty("uri", out JsonElement uri)
                ? LoadUri(uri.GetString() ?? "", baseDirectory)
                : index == 0 && glbBinary is not null ? glbBinary : throw new InvalidDataException($"Buffer {index} has no uri and no GLB binary chunk.");
            index++;
        }
        return loaded;
    }

    private static byte[] LoadUri(string uri, string? baseDirectory)
    {
        if (uri.StartsWith("data:", StringComparison.Ordinal))
        {
            int marker = uri.IndexOf(Base64Marker, StringComparison.Ordinal);
            if (marker < 0)
                throw new NotSupportedException("A data URI buffer that is not base64.");
            return Convert.FromBase64String(uri[(marker + Base64Marker.Length)..]);
        }
        if (baseDirectory is null)
            throw new InvalidDataException($"Buffer '{uri}' is a separate file, and no folder was given to find it in.");
        return File.ReadAllBytes(Path.Combine(baseDirectory, Uri.UnescapeDataString(uri)));
    }

    /// <summary>A GLB 2.0 file of a JSON chunk and a binary chunk, left out when empty.</summary>
    public static byte[] GlbContainer(ReadOnlySpan<byte> json, ReadOnlySpan<byte> binaryChunk)
    {
        int jsonLength = (json.Length + 3) & ~3;
        int binaryLength = (binaryChunk.Length + 3) & ~3;
        int total = 12 + 8 + jsonLength + (binaryLength > 0 ? 8 + binaryLength : 0);
        var bytes = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)jsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), JsonChunk);
        json.CopyTo(bytes.AsSpan(20));
        bytes.AsSpan(20 + json.Length, jsonLength - json.Length).Fill((byte)' ');
        if (binaryLength > 0)
        {
            int start = 20 + jsonLength;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(start), (uint)binaryLength);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(start + 4), BinaryChunk);
            binaryChunk.CopyTo(bytes.AsSpan(start + 8));
        }
        return bytes;
    }

    internal static class ComponentType
    {
        public const int Byte = 5120;
        public const int UnsignedByte = 5121;
        public const int Short = 5122;
        public const int UnsignedShort = 5123;
        public const int UnsignedInt = 5125;
        public const int Float = 5126;

        public static int Size(int componentType) => componentType switch
        {
            Byte or UnsignedByte => 1,
            Short or UnsignedShort => 2,
            UnsignedInt or Float => 4,
            _ => throw new InvalidDataException($"Unknown accessor component type {componentType}."),
        };
    }
}
