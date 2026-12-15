using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Resonite.Assets.Gltf;

// A glTF 2.0 asset, from a .glb container or a .gltf file with its buffers beside it or embedded as data URIs.
public sealed class GltfFile : IDisposable
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;
    private const string Base64Marker = ";base64,";

    // Extensions that change how data is stored; any other required extension makes the file unreadable here.
    private static readonly HashSet<string> ReadableExtensions = ["KHR_mesh_quantization", "KHR_materials_unlit", "KHR_texture_transform"];

    private readonly JsonDocument document;
    private readonly byte[][] buffers;

    private GltfFile(JsonDocument document, byte[][] buffers)
    {
        this.document = document;
        this.buffers = buffers;
    }

    public JsonElement Root => document.RootElement;

    public static GltfFile Read(string path)
    {
        using FileStream input = File.OpenRead(path);
        return Read(input, Path.GetDirectoryName(Path.GetFullPath(path)));
    }

    // baseDirectory resolves buffer URIs that name files; null refuses them.
    public static GltfFile Read(Stream input, string? baseDirectory)
    {
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        (byte[] json, byte[]? glbBinary) = bytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == GlbMagic
            ? SplitGlb(bytes)
            : (bytes, null);
        JsonDocument document = JsonDocument.Parse(json);
        try
        {
            RequireReadable(document.RootElement);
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

    public JsonElement Item(string collection, int index) => Root.GetProperty(collection)[index];

    public int AccessorCount(int accessor) => Item("accessors", accessor).GetProperty("count").GetInt32();

    public int AccessorComponents(int accessor) => ComponentsOf(Item("accessors", accessor).GetProperty("type").GetString());

    // Every component as a float: normalized integers scaled as the glTF specification says, others converted as they are.
    public float[] ReadFloats(int accessor)
    {
        JsonElement description = Item("accessors", accessor);
        int componentType = description.GetProperty("componentType").GetInt32();
        bool normalized = description.TryGetProperty("normalized", out JsonElement flag) && flag.GetBoolean();
        return ReadComponents(description, (bytes, offset) => ReadFloat(bytes, offset, componentType, normalized));
    }

    // Unsigned integer components (indices, joints); floats are refused.
    public uint[] ReadUnsigned(int accessor)
    {
        JsonElement description = Item("accessors", accessor);
        int componentType = description.GetProperty("componentType").GetInt32();
        if (componentType is not (ComponentType.UnsignedByte or ComponentType.UnsignedShort or ComponentType.UnsignedInt))
            throw new InvalidDataException($"Accessor {accessor} has component type {componentType}, expected an unsigned integer.");
        return ReadComponents(description, (bytes, offset) => ReadUnsigned(bytes, offset, componentType));
    }

    private T[] ReadComponents<T>(JsonElement description, Func<byte[], int, T> read)
    {
        int count = description.GetProperty("count").GetInt32();
        int components = ComponentsOf(description.GetProperty("type").GetString());
        int componentType = description.GetProperty("componentType").GetInt32();
        int componentSize = ComponentType.Size(componentType);
        var values = new T[count * components];
        if (description.TryGetProperty("bufferView", out JsonElement view))
        {
            int accessorOffset = description.TryGetProperty("byteOffset", out JsonElement offset) ? offset.GetInt32() : 0;
            (byte[] bytes, int start, int stride) = View(view.GetInt32(), components * componentSize);
            for (int element = 0; element < count; element++)
                for (int component = 0; component < components; component++)
                    values[element * components + component] = read(bytes, start + accessorOffset + element * stride + component * componentSize);
        }
        if (description.TryGetProperty("sparse", out JsonElement sparse))
            ApplySparse(sparse, values, components, componentSize, read);
        return values;
    }

    private void ApplySparse<T>(JsonElement sparse, T[] values, int components, int componentSize, Func<byte[], int, T> read)
    {
        int count = sparse.GetProperty("count").GetInt32();
        JsonElement indices = sparse.GetProperty("indices");
        int indexType = indices.GetProperty("componentType").GetInt32();
        (byte[] indexBytes, int indexStart, _) = View(indices.GetProperty("bufferView").GetInt32(), ComponentType.Size(indexType));
        indexStart += indices.TryGetProperty("byteOffset", out JsonElement indexOffset) ? indexOffset.GetInt32() : 0;
        JsonElement sparseValues = sparse.GetProperty("values");
        (byte[] valueBytes, int valueStart, _) = View(sparseValues.GetProperty("bufferView").GetInt32(), components * componentSize);
        valueStart += sparseValues.TryGetProperty("byteOffset", out JsonElement valueOffset) ? valueOffset.GetInt32() : 0;
        for (int entry = 0; entry < count; entry++)
        {
            uint element = ReadUnsigned(indexBytes, indexStart + entry * ComponentType.Size(indexType), indexType);
            for (int component = 0; component < components; component++)
                values[element * components + component] = read(valueBytes, valueStart + (entry * components + component) * componentSize);
        }
    }

    private (byte[] Bytes, int Start, int Stride) View(int index, int packedElementSize)
    {
        JsonElement view = Item("bufferViews", index);
        int start = view.TryGetProperty("byteOffset", out JsonElement offset) ? offset.GetInt32() : 0;
        int stride = view.TryGetProperty("byteStride", out JsonElement byteStride) ? byteStride.GetInt32() : packedElementSize;
        return (buffers[view.GetProperty("buffer").GetInt32()], start, stride);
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
            int chunkLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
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
