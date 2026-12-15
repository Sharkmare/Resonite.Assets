using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Resonite.Assets.Tests.Fixtures;

// Assembles glTF files for fixtures by hand, apart from the library's writer, so a writer defect cannot hide in its own input.
public sealed class TestGltf
{
    public const int Byte = 5120;
    public const int UnsignedByte = 5121;
    public const int UnsignedShort = 5123;
    public const int UnsignedInt = 5125;
    public const int Float = 5126;

    private readonly List<byte> binary = [];

    public JsonObject Root { get; } = new() { ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "Resonite.Assets fixtures" } };

    public JsonArray Array(string name)
    {
        if (Root[name] is not JsonArray array)
            Root[name] = array = [];
        return array;
    }

    public int Add(string collection, JsonObject item)
    {
        JsonArray array = Array(collection);
        array.Add(item);
        return array.Count - 1;
    }

    public int Floats(float[] values, string type, bool withBounds = false)
    {
        int view = View(values.SelectMany(BitConverter.GetBytes).ToArray(), null);
        var accessor = new JsonObject { ["bufferView"] = view, ["componentType"] = Float, ["count"] = values.Length / Components(type), ["type"] = type };
        if (withBounds)
            AddBounds(accessor, values, Components(type));
        return Add("accessors", accessor);
    }

    public int Integers(int componentType, long[] values, string type, bool normalized = false)
    {
        byte[] bytes = [.. values.SelectMany(value => Encode(componentType, value))];
        var accessor = new JsonObject { ["bufferView"] = View(bytes, null), ["componentType"] = componentType, ["count"] = values.Length / Components(type), ["type"] = type };
        if (normalized)
            accessor["normalized"] = true;
        return Add("accessors", accessor);
    }

    // Several float attributes in one buffer view with a byte stride; returns one accessor per attribute.
    public int[] Interleaved(int count, params (float[] Values, string Type)[] attributes)
    {
        int stride = attributes.Sum(attribute => Components(attribute.Type) * 4);
        var bytes = new byte[stride * count];
        int offset = 0;
        foreach ((float[] values, string type) in attributes)
        {
            int components = Components(type);
            for (int element = 0; element < count; element++)
                for (int component = 0; component < components; component++)
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(element * stride + offset + component * 4), values[element * components + component]);
            offset += components * 4;
        }
        int view = View(bytes, stride);
        offset = 0;
        var accessors = new int[attributes.Length];
        for (int index = 0; index < attributes.Length; index++)
        {
            (float[] values, string type) = attributes[index];
            var accessor = new JsonObject { ["bufferView"] = view, ["byteOffset"] = offset, ["componentType"] = Float, ["count"] = count, ["type"] = type };
            if (index == 0)
                AddBounds(accessor, values, Components(type));
            accessors[index] = Add("accessors", accessor);
            offset += Components(type) * 4;
        }
        return accessors;
    }

    // An accessor with no buffer view: zeros everywhere except the listed elements.
    // An accessor with neither bufferView nor sparse: glTF reads every element as zero.
    public int Zeros(int count, string type) =>
        Add("accessors", new JsonObject { ["componentType"] = Float, ["count"] = count, ["type"] = type });

    public int Sparse(int count, string type, int[] elements, float[] values)
    {
        int indexView = View([.. elements.SelectMany(element => BitConverter.GetBytes((ushort)element))], null);
        int valueView = View([.. values.SelectMany(BitConverter.GetBytes)], null);
        var dense = new float[count * Components(type)];
        for (int entry = 0; entry < elements.Length; entry++)
            for (int component = 0; component < Components(type); component++)
                dense[elements[entry] * Components(type) + component] = values[entry * Components(type) + component];
        var accessor = new JsonObject
        {
            ["componentType"] = Float,
            ["count"] = count,
            ["type"] = type,
            ["sparse"] = new JsonObject
            {
                ["count"] = elements.Length,
                ["indices"] = new JsonObject { ["bufferView"] = indexView, ["componentType"] = UnsignedShort },
                ["values"] = new JsonObject { ["bufferView"] = valueView },
            },
        };
        AddBounds(accessor, dense, Components(type));
        return Add("accessors", accessor);
    }

    public int Image(byte[] bytes, string mimeType) =>
        Add("images", new JsonObject { ["bufferView"] = View(bytes, null), ["mimeType"] = mimeType });

    public byte[] Glb()
    {
        JsonObject root = Finished(uri: null);
        byte[] json = Encoding.UTF8.GetBytes(root.ToJsonString());
        int jsonLength = (json.Length + 3) & ~3;
        int binaryLength = (binary.Count + 3) & ~3;
        var bytes = new byte[12 + 8 + jsonLength + 8 + binaryLength];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)jsonLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 0x4E4F534A);
        json.CopyTo(bytes, 20);
        bytes.AsSpan(20 + json.Length, jsonLength - json.Length).Fill((byte)' ');
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20 + jsonLength), (uint)binaryLength);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24 + jsonLength), 0x004E4942);
        binary.ToArray().CopyTo(bytes, 28 + jsonLength);
        return bytes;
    }

    public (byte[] Json, byte[] Binary) Separate(string binaryName) =>
        (Encoding.UTF8.GetBytes(Finished(binaryName).ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" })), binary.ToArray());

    public byte[] Embedded() =>
        Encoding.UTF8.GetBytes(Finished("data:application/octet-stream;base64," + Convert.ToBase64String(binary.ToArray())).ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }));

    private JsonObject Finished(string? uri)
    {
        var root = (JsonObject)Root.DeepClone();
        var buffer = new JsonObject { ["byteLength"] = binary.Count };
        if (uri is not null)
            buffer["uri"] = uri;
        root["buffers"] = new JsonArray(buffer);
        return root;
    }

    private int View(byte[] bytes, int? stride)
    {
        while (binary.Count % 4 != 0)
            binary.Add(0);
        var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = binary.Count, ["byteLength"] = bytes.Length };
        if (stride is int value)
            view["byteStride"] = value;
        binary.AddRange(bytes);
        return Add("bufferViews", view);
    }

    private static void AddBounds(JsonObject accessor, float[] values, int components)
    {
        int count = values.Length / components;
        accessor["min"] = new JsonArray([.. Enumerable.Range(0, components).Select(component => (JsonNode)Enumerable.Range(0, count).Min(element => values[element * components + component]))]);
        accessor["max"] = new JsonArray([.. Enumerable.Range(0, components).Select(component => (JsonNode)Enumerable.Range(0, count).Max(element => values[element * components + component]))]);
    }

    private static byte[] Encode(int componentType, long value) => componentType switch
    {
        Byte => [(byte)(sbyte)value],
        UnsignedByte => [(byte)value],
        UnsignedShort => BitConverter.GetBytes((ushort)value),
        UnsignedInt => BitConverter.GetBytes((uint)value),
        _ => throw new ArgumentException($"Component type {componentType}."),
    };

    private static int Components(string type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => throw new ArgumentException(type),
    };
}
