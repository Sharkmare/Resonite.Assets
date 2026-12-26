using System.Buffers.Binary;
using System.Globalization;

using Resonite.Assets.Values;

namespace Resonite.Assets.Unity;

/// <summary>Three numbers kept as written.</summary>
public sealed record UnityMeshVector(string X, string Y, string Z);

/// <summary>A bounding box as a center and half extents, kept as written.</summary>
public sealed record UnityMeshBox(UnityMeshVector Center, UnityMeshVector Extent);

/// <summary>A bone's bounding box as its smallest and largest corner, kept as written.</summary>
public sealed record UnityMeshRange(UnityMeshVector Min, UnityMeshVector Max);

/// <summary>A run of the index buffer drawn as one topology, kept as written.</summary>
public sealed record UnityMeshSubMesh(string FirstByte, string IndexCount, string Topology, string BaseVertex, string FirstVertex, string VertexCount, UnityMeshBox Bounds);

/// <summary>Where one vertex attribute sits in the vertex data, kept as written, unused when its dimension is 0.</summary>
public sealed record UnityMeshChannelLayout(string Stream, string Offset, string Format, string Dimension);

/// <summary>One used vertex attribute decoded to numbers: float32 values, or integers for the integer formats.</summary>
public sealed record UnityMeshChannel(string Name, int Format, int Dimension, IReadOnlyList<double> Values);

/// <summary>One blend shape vertex: its delta, normal delta, tangent delta and the mesh vertex it moves.</summary>
public sealed record UnityMeshShapeVertex(UnityMeshVector Vertex, UnityMeshVector Normal, UnityMeshVector Tangent, string Index);

/// <summary>A frame's run of shape vertices.</summary>
public sealed record UnityMeshShape(string FirstVertex, string VertexCount, string HasNormals, string HasTangents);

/// <summary>A named blend shape and the frames it owns.</summary>
public sealed record UnityMeshShapeChannel(string Name, string NameHash, string FrameIndex, string FrameCount);

/// <summary>A Mesh asset with its vertex data and indices decoded and the rest as written.</summary>
public sealed class UnityMesh
{
    public const int MeshClassId = 43;
    public const int StreamAlignment = 16;
    public const int FormatFloat32 = 0;
    public const int FormatFloat16 = 1;
    public const int FormatUnorm8 = 2;
    public const int FormatSnorm8 = 3;
    public const int FormatUnorm16 = 4;
    public const int FormatSnorm16 = 5;
    public const int FirstIntegerFormat = 6;

    private static readonly string[] ChannelNames =
        ["position", "normal", "tangent", "color", "uv0", "uv1", "uv2", "uv3", "uv4", "uv5", "uv6", "uv7", "blend_weight", "blend_indices"];

    private static readonly string[] BindPoseKeys = [.. Enumerable.Range(0, 16).Select(slot => $"e{slot / 4}{slot % 4}")];

    public string Name { get; private init; } = "";

    public string SerializedVersion { get; private init; } = "";

    public string Compression { get; private init; } = "";

    public int IndexFormat { get; private init; }

    public int VertexCount { get; private init; }

    public UnityMeshBox Bounds { get; private init; } = null!;

    public IReadOnlyList<UnityMeshSubMesh> SubMeshes { get; private init; } = [];

    public IReadOnlyList<long> Indices { get; private init; } = [];

    public IReadOnlyList<UnityMeshChannelLayout> Layout { get; private init; } = [];

    public IReadOnlyList<UnityMeshChannel> Channels { get; private init; } = [];

    public IReadOnlyList<UnityMeshShapeVertex> ShapeVertices { get; private init; } = [];

    public IReadOnlyList<UnityMeshShape> Shapes { get; private init; } = [];

    public IReadOnlyList<UnityMeshShapeChannel> ShapeChannels { get; private init; } = [];

    public IReadOnlyList<string> FullWeights { get; private init; } = [];

    public IReadOnlyList<IReadOnlyList<string>> BindPoses { get; private init; } = [];

    public IReadOnlyList<UnityMeshRange> BonesBounds { get; private init; } = [];

    public string BoneNameHashes { get; private init; } = "";

    public string RootBoneNameHash { get; private init; } = "";

    public static UnityMesh ReadFile(string path) => Read(UnityFile.Read(path), Path.GetFileName(path));

    /// <summary>The one Mesh document of a file, such as a .asset.</summary>
    public static UnityMesh Read(UnityFile file, string source = "file")
    {
        List<UnityDocument> meshes = [.. file.Documents.Where(document => document.ClassId == MeshClassId)];
        return meshes.Count switch
        {
            0 => throw new InvalidDataException($"{source}: holds no Mesh document (class 43)."),
            > 1 => throw new InvalidDataException($"{source}: holds {meshes.Count} Mesh documents, expected one."),
            _ => FromDocument(meshes[0], source),
        };
    }

    public static UnityMesh FromDocument(UnityDocument document, string source = "file")
    {
        if (document.Stripped)
            throw new InvalidDataException($"{source}: the Mesh document is stripped, a stand-in for an object from a prefab source.");
        UnityYamlNode fields = document.Fields;
        string compression = Text(fields, "m_MeshCompression", source);
        if (compression is not ("0" or "1" or "2" or "3"))
            throw new InvalidDataException($"{source}: m_MeshCompression is {compression}, expected 0 to 3.");
        if (Text(Mapping(fields, "m_StreamData", source), "size", $"{source}: m_StreamData") != "0")
            throw new InvalidDataException($"{source}: the vertex data is stored in an external stream, which is not read yet.");
        int indexFormat = Integer(fields, "m_IndexFormat", source);
        if (indexFormat is not (0 or 1))
            throw new InvalidDataException($"{source}: m_IndexFormat is {indexFormat}, expected 0 or 1.");
        UnityYamlNode vertexData = Mapping(fields, "m_VertexData", source);
        string vertexWhere = $"{source}: m_VertexData";
        UnityMeshChannelLayout[] layout =
        [.. Items(vertexData, "m_Channels", vertexWhere).Select((channel, index) =>
        {
            string where = $"{source}: m_VertexData.m_Channels[{index}]";
            return new UnityMeshChannelLayout(Text(channel, "stream", where), Text(channel, "offset", where), Text(channel, "format", where), Text(channel, "dimension", where));
        })];
        if (layout.Length != ChannelNames.Length)
            throw new InvalidDataException($"{source}: m_VertexData.m_Channels holds {layout.Length} channels, expected {ChannelNames.Length}.");
        UnityMeshSubMesh[] subMeshes = [.. Items(fields, "m_SubMeshes", source).Select((item, index) => SubMesh(item, $"{source}: m_SubMeshes[{index}]"))];
        int vertexCount;
        IReadOnlyList<long> indices;
        IReadOnlyList<UnityMeshChannel> channels;
        if (compression == "0")
        {
            vertexCount = Integer(vertexData, "m_VertexCount", vertexWhere);
            if (vertexCount < 0)
                throw new InvalidDataException($"{vertexWhere}.m_VertexCount is negative: {vertexCount}.");
            indices = DecodeIndices(Text(fields, "m_IndexBuffer", source), indexFormat, subMeshes, source);
            channels = DecodeChannels(vertexData, layout, vertexCount, source);
        }
        else
        {
            (vertexCount, indices, channels) = DecodeCompressed(Mapping(fields, "m_CompressedMesh", source), indexFormat, subMeshes, source);
        }
        UnityYamlNode shapes = Mapping(fields, "m_Shapes", source);
        string shapesWhere = $"{source}: m_Shapes";
        return new UnityMesh
        {
            Name = Text(fields, "m_Name", source),
            SerializedVersion = Text(fields, "serializedVersion", source),
            Compression = compression,
            IndexFormat = indexFormat,
            VertexCount = vertexCount,
            Bounds = Box(Mapping(fields, "m_LocalAABB", source), "m_Center", "m_Extent", $"{source}: m_LocalAABB"),
            SubMeshes = subMeshes,
            Indices = indices,
            Layout = layout,
            Channels = channels,
            ShapeVertices = [.. Items(shapes, "vertices", shapesWhere).Select((item, index) =>
            {
                string where = $"{shapesWhere}.vertices[{index}]";
                return new UnityMeshShapeVertex(Vector(item, "vertex", where), Vector(item, "normal", where), Vector(item, "tangent", where), Text(item, "index", where));
            })],
            Shapes = [.. Items(shapes, "shapes", shapesWhere).Select((item, index) =>
            {
                string where = $"{shapesWhere}.shapes[{index}]";
                return new UnityMeshShape(Text(item, "firstVertex", where), Text(item, "vertexCount", where), Text(item, "hasNormals", where), Text(item, "hasTangents", where));
            })],
            ShapeChannels = [.. Items(shapes, "channels", shapesWhere).Select((item, index) =>
            {
                string where = $"{shapesWhere}.channels[{index}]";
                return new UnityMeshShapeChannel(Text(item, "name", where), Text(item, "nameHash", where), Text(item, "frameIndex", where), Text(item, "frameCount", where));
            })],
            FullWeights = Scalars(shapes, "fullWeights", shapesWhere),
            BindPoses = [.. Items(fields, "m_BindPose", source).Select((item, index) =>
                (IReadOnlyList<string>)[.. BindPoseKeys.Select(key => Text(item, key, $"{source}: m_BindPose[{index}]"))])],
            BonesBounds = [.. Items(fields, "m_BonesAABB", source).Select((item, index) =>
                new UnityMeshRange(Vector(item, "m_Min", $"{source}: m_BonesAABB[{index}]"), Vector(item, "m_Max", $"{source}: m_BonesAABB[{index}]")))],
            BoneNameHashes = Text(fields, "m_BoneNameHashes", source),
            RootBoneNameHash = Text(fields, "m_RootBoneNameHash", source),
        };
    }

    private sealed record PackedBitVector(int Items, int BitSize, double Start, double Span, byte[] Data);

    private const int FirstUvPair = 5;

    private static PackedBitVector Packed(UnityYamlNode compressed, string key, bool ranged, string source)
    {
        string where = $"{source}: m_CompressedMesh.{key}";
        UnityYamlNode node = Mapping(compressed, key, $"{source}: m_CompressedMesh");
        int items = Integer(node, "m_NumItems", where);
        int bitSize = Integer(node, "m_BitSize", where);
        byte[] data = HexBytes(Text(node, "m_Data", where), $"{key}.m_Data", source);
        if (items < 0 || bitSize is < 0 or > 32 || (items > 0 && bitSize == 0))
            throw new InvalidDataException($"{where}: {items} items of {bitSize} bits is not a packed bit vector.");
        long needed = ((long)items * bitSize + 7) / 8;
        if (data.Length != needed)
            throw new InvalidDataException($"{where}: m_Data holds {data.Length} bytes, not the {needed} that {items} items of {bitSize} bits need.");
        double start = 0, span = 0;
        if (ranged)
        {
            start = UnityText.Single(Text(node, "m_Start", where), $"{where}.m_Start");
            span = UnityText.Single(Text(node, "m_Range", where), $"{where}.m_Range");
        }
        return new PackedBitVector(items, bitSize, start, span, data);
    }

    private static List<long> PackedIntegers(PackedBitVector vector)
    {
        List<long> values = new(vector.Items);
        long mask = (1L << vector.BitSize) - 1;
        long accumulator = 0;
        int held = 0;
        foreach (byte next in vector.Data)
        {
            accumulator |= (long)next << held;
            held += 8;
            while (held >= vector.BitSize && values.Count < vector.Items)
            {
                values.Add(accumulator & mask);
                accumulator >>= vector.BitSize;
                held -= vector.BitSize;
            }
        }
        return values;
    }

    private static List<double> PackedFloats(PackedBitVector vector)
    {
        double scale = Math.Pow(2, vector.BitSize) - 1;
        return [.. PackedIntegers(vector).Select(raw => (double)(float)(vector.Start + raw / scale * vector.Span))];
    }

    private static double UnitThirdAxis(double first, double second, bool negative)
    {
        float squared = (float)((float)(1f - (float)(first * first)) - (float)(second * second));
        double root = squared > 0 ? (float)Math.Sqrt(squared) : 0;
        return negative ? -root : root;
    }

    private static (int VertexCount, IReadOnlyList<long> Indices, IReadOnlyList<UnityMeshChannel> Channels) DecodeCompressed(
        UnityYamlNode compressed, int indexFormat, UnityMeshSubMesh[] subMeshes, string source)
    {
        string where = $"{source}: m_CompressedMesh";
        foreach (string key in new[] { "m_Weights", "m_BoneIndices" })
            if (Packed(compressed, key, false, source).Items > 0)
                throw new InvalidDataException($"{where}.{key} is not empty, and compressed skin weights are not read yet.");
        if (compressed["m_Colors"] is not null && Packed(compressed, "m_Colors", false, source).Items > 0)
            throw new InvalidDataException($"{where}.m_Colors is not empty, and the byte-packed vertex colors are not read yet.");
        List<double> positions = PackedFloats(Packed(compressed, "m_Vertices", true, source));
        if (positions.Count % 3 != 0)
            throw new InvalidDataException($"{where}.m_Vertices holds {positions.Count} items, not a multiple of 3.");
        int vertexCount = positions.Count / 3;
        List<UnityMeshChannel> decoded = [new("position", FormatFloat32, 3, positions)];
        PackedBitVector normals = Packed(compressed, "m_Normals", true, source);
        if (normals.Items > 0)
        {
            List<long> signs = PackedIntegers(Packed(compressed, "m_NormalSigns", false, source));
            if (signs.Count != vertexCount || normals.Items != vertexCount * 2)
                throw new InvalidDataException($"{where}.m_Normals holds {normals.Items} items and m_NormalSigns {signs.Count} for {vertexCount} vertices.");
            List<double> axes = PackedFloats(normals);
            List<double> values = new(vertexCount * 3);
            for (int vertex = 0; vertex < vertexCount; vertex++)
                values.AddRange([axes[vertex * 2], axes[vertex * 2 + 1], UnitThirdAxis(axes[vertex * 2], axes[vertex * 2 + 1], signs[vertex] == 0)]);
            decoded.Add(new("normal", FormatFloat32, 3, values));
        }
        PackedBitVector tangents = Packed(compressed, "m_Tangents", true, source);
        if (tangents.Items > 0)
        {
            List<long> signs = PackedIntegers(Packed(compressed, "m_TangentSigns", false, source));
            if (signs.Count != vertexCount * 2 || tangents.Items != vertexCount * 2)
                throw new InvalidDataException($"{where}.m_Tangents holds {tangents.Items} items and m_TangentSigns {signs.Count} for {vertexCount} vertices, expected two each.");
            List<double> axes = PackedFloats(tangents);
            List<double> values = new(vertexCount * 4);
            for (int vertex = 0; vertex < vertexCount; vertex++)
                values.AddRange([axes[vertex * 2], axes[vertex * 2 + 1], UnitThirdAxis(axes[vertex * 2], axes[vertex * 2 + 1], signs[vertex * 2] == 0), signs[vertex * 2 + 1] == 0 ? -1 : 1]);
            decoded.Add(new("tangent", FormatFloat32, 4, values));
        }
        PackedBitVector colors = Packed(compressed, "m_FloatColors", true, source);
        if (colors.Items > 0)
        {
            if (colors.Items != vertexCount * 4)
                throw new InvalidDataException($"{where}.m_FloatColors holds {colors.Items} items for {vertexCount} vertices, expected four each.");
            List<double> channels = PackedFloats(colors);
            int bad = channels.FindIndex(value => !double.IsFinite(value));
            if (bad >= 0)
                throw new InvalidDataException($"{where}.m_FloatColors item {bad} is {NumberWords.Of(channels[bad])}; a colour must be finite.");
            decoded.Add(new("color", FormatFloat32, 4,
                [.. channels.Select(value => (double)(float)(Math.Min(255, Math.Max(0, Math.Floor(value * 255 + 0.5))) / 255))]));
        }
        PackedBitVector uv = Packed(compressed, "m_UV", true, source);
        int uvInfo = Integer(compressed, "m_UVInfo", where);
        if (uv.Items > 0)
        {
            if (uvInfo != FirstUvPair || uv.Items != vertexCount * 2)
                throw new InvalidDataException($"{where}: m_UVInfo {uvInfo} with {uv.Items} UV items for {vertexCount} vertices is not one two-dimensional uv0, the only form read.");
            decoded.Add(new("uv0", FormatFloat32, 2, PackedFloats(uv)));
        }
        else if (uvInfo != 0)
            throw new InvalidDataException($"{where}: m_UVInfo is {uvInfo} with no UV items.");
        List<long> indices = PackedIntegers(Packed(compressed, "m_Triangles", false, source));
        if (indices.Any(index => index >= vertexCount))
            throw new InvalidDataException($"{where}.m_Triangles names a vertex past the {vertexCount} the mesh holds.");
        int width = indexFormat == 0 ? 2 : 4;
        for (int position = 0; position < subMeshes.Length; position++)
        {
            RequireReach(subMeshes[position], width, indices.Count * (long)width, $"{source}: m_SubMeshes[{position}]", "m_CompressedMesh.m_Triangles");
        }
        return (vertexCount, indices, decoded);
    }

    private static string Text(UnityYamlNode scope, string key, string where) => scope[key] switch
    {
        null => throw new InvalidDataException($"{where} has no {key}."),
        UnityYamlSequence { Items.Count: 0 } => "",
        UnityYamlScalar scalar => scalar.Value,
        _ => throw new InvalidDataException($"{where}.{key} is not a scalar."),
    };

    private static int Integer(UnityYamlNode scope, string key, string where) => UnityText.Int32(Text(scope, key, where), $"{where}.{key}");

    private static UnityYamlNode Mapping(UnityYamlNode scope, string key, string where) =>
        scope[key] is UnityYamlMapping mapping ? mapping : throw new InvalidDataException($"{where}.{key} is not a mapping.");

    private static IReadOnlyList<UnityYamlNode> Items(UnityYamlNode scope, string key, string where) => scope[key] switch
    {
        null => throw new InvalidDataException($"{where} has no {key}."),
        UnityYamlScalar { Value: "" } => [],
        UnityYamlSequence sequence when sequence.Items.All(item => item is UnityYamlMapping) => sequence.Items,
        _ => throw new InvalidDataException($"{where}.{key} is not a list of mappings."),
    };

    private static IReadOnlyList<string> Scalars(UnityYamlNode scope, string key, string where) => scope[key] switch
    {
        null => throw new InvalidDataException($"{where} has no {key}."),
        UnityYamlScalar { Value: "" } => [],
        UnityYamlSequence sequence when sequence.Items.All(item => item is UnityYamlScalar) => [.. sequence.Items.Select(item => ((UnityYamlScalar)item).Value)],
        _ => throw new InvalidDataException($"{where}.{key} is not a list of scalars."),
    };

    private static UnityMeshVector Vector(UnityYamlNode scope, string key, string where)
    {
        UnityYamlNode node = Mapping(scope, key, where);
        return new UnityMeshVector(Text(node, "x", $"{where}.{key}"), Text(node, "y", $"{where}.{key}"), Text(node, "z", $"{where}.{key}"));
    }

    private static UnityMeshBox Box(UnityYamlNode scope, string centerKey, string extentKey, string where) =>
        new(Vector(scope, centerKey, where), Vector(scope, extentKey, where));

    private static UnityMeshSubMesh SubMesh(UnityYamlNode item, string where) => new(
        Text(item, "firstByte", where), Text(item, "indexCount", where), Text(item, "topology", where), Text(item, "baseVertex", where),
        Text(item, "firstVertex", where), Text(item, "vertexCount", where),
        Box(Mapping(item, "localAABB", where), "m_Center", "m_Extent", $"{where}.localAABB"));

    private static byte[] HexBytes(string text, string key, string source)
    {
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            throw new InvalidDataException($"{source}: {key} is not hexadecimal.");
        }
    }

    // Divides rather than multiplies, so no count can wrap past the check.
    private static void RequireReach(UnityMeshSubMesh subMesh, int width, long length, string where, string buffer)
    {
        long firstByte = UnityText.Whole(subMesh.FirstByte, $"{where}.firstByte");
        long indexCount = UnityText.Whole(subMesh.IndexCount, $"{where}.indexCount");
        if (firstByte < 0 || indexCount < 0 || firstByte > length || indexCount > (length - firstByte) / width)
            throw new InvalidDataException($"{where} reaches past {buffer}: firstByte {firstByte}, indexCount {indexCount}.");
    }

    private static long[] DecodeIndices(string text, int indexFormat, UnityMeshSubMesh[] subMeshes, string source)
    {
        byte[] data = HexBytes(text, "m_IndexBuffer", source);
        int width = indexFormat == 0 ? 2 : 4;
        if (data.Length % width != 0)
            throw new InvalidDataException($"{source}: m_IndexBuffer holds {data.Length} bytes, not a multiple of {width}.");
        for (int index = 0; index < subMeshes.Length; index++)
        {
            RequireReach(subMeshes[index], width, data.Length, $"{source}: m_SubMeshes[{index}]", "m_IndexBuffer");
        }
        long[] indices = new long[data.Length / width];
        for (int index = 0; index < indices.Length; index++)
            indices[index] = width == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(index * 2)) : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(index * 4));
        return indices;
    }

    private static int FormatSize(int format) => format switch
    {
        0 or 10 or 11 => 4,
        1 or 4 or 5 or 8 or 9 => 2,
        2 or 3 or 6 or 7 => 1,
        _ => 0,
    };

    private static double Normalized(double value, double divisor) => (float)(value / divisor);

    private static double DecodeComponent(ReadOnlySpan<byte> data, int format) => format switch
    {
        FormatFloat32 => BinaryPrimitives.ReadSingleLittleEndian(data),
        FormatFloat16 => (double)BinaryPrimitives.ReadHalfLittleEndian(data),
        FormatUnorm8 => Normalized(data[0], 255),
        FormatSnorm8 => Normalized((sbyte)data[0], 127),
        FormatUnorm16 => Normalized(BinaryPrimitives.ReadUInt16LittleEndian(data), 65535),
        FormatSnorm16 => Normalized(BinaryPrimitives.ReadInt16LittleEndian(data), 32767),
        6 => data[0],
        7 => (sbyte)data[0],
        8 => BinaryPrimitives.ReadUInt16LittleEndian(data),
        9 => BinaryPrimitives.ReadInt16LittleEndian(data),
        10 => BinaryPrimitives.ReadUInt32LittleEndian(data),
        _ => BinaryPrimitives.ReadInt32LittleEndian(data),
    };

    private static List<UnityMeshChannel> DecodeChannels(UnityYamlNode vertexData, UnityMeshChannelLayout[] layout, int vertexCount, string source)
    {
        string where = $"{source}: m_VertexData";
        byte[] data = HexBytes(Text(vertexData, "_typelessdata", where), "_typelessdata", where);
        if (data.Length != Integer(vertexData, "m_DataSize", where))
            throw new InvalidDataException($"{where}._typelessdata holds {data.Length} bytes, not m_DataSize.");
        List<(int Slot, int Stream, int Offset, int Format, int Dimension)> used = [];
        for (int slot = 0; slot < layout.Length; slot++)
        {
            string channel = $"{where}.m_Channels[{slot}]";
            int stream = UnityText.Int32(layout[slot].Stream, $"{channel}.stream");
            int offset = UnityText.Int32(layout[slot].Offset, $"{channel}.offset");
            int format = UnityText.Int32(layout[slot].Format, $"{channel}.format");
            int dimension = UnityText.Int32(layout[slot].Dimension, $"{channel}.dimension");
            if (dimension == 0)
                continue;
            if (stream < 0 || offset < 0)
                throw new InvalidDataException($"{channel} has stream {stream} and offset {offset}, expected 0 or more.");
            if (dimension is < 1 or > 4)
                throw new InvalidDataException($"{where}: the {ChannelNames[slot]} channel has dimension {dimension}, expected 1 to 4.");
            if (FormatSize(format) == 0)
                throw new InvalidDataException($"{where}: the {ChannelNames[slot]} channel uses vertex format {format}, which is not a known format.");
            used.Add((slot, stream, offset, format, dimension));
        }
        SortedDictionary<int, long> strides = [];
        foreach ((int _, int stream, int offset, int format, int dimension) in used)
            strides[stream] = Math.Max(strides.GetValueOrDefault(stream), (long)offset + FormatSize(format) * dimension);
        Dictionary<int, long> starts = [];
        long position = 0;
        foreach ((int stream, long stride) in strides)
        {
            position = (position + StreamAlignment - 1) / StreamAlignment * StreamAlignment;
            starts[stream] = position;
            position += stride * vertexCount;
        }
        if (position != data.Length)
            throw new InvalidDataException($"{where}: its streams need {position} bytes, but _typelessdata holds {data.Length}.");
        List<UnityMeshChannel> decoded = [];
        foreach ((int slot, int stream, int offset, int format, int dimension) in used)
        {
            double[] values = new double[vertexCount * dimension];
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                for (int component = 0; component < dimension; component++)
                {
                    int at = (int)(starts[stream] + vertex * strides[stream] + offset + component * FormatSize(format));
                    values[vertex * dimension + component] = DecodeComponent(data.AsSpan(at), format);
                }
            }
            decoded.Add(new UnityMeshChannel(ChannelNames[slot], format, dimension, values));
        }
        return decoded;
    }
}
