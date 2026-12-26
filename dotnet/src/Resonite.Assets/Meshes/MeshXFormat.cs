using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;
using Resonite.Assets.Values;

namespace Resonite.Assets.Meshes;

public static class MeshXFormat
{
    public const string Magic = "MeshX";
    public const int Version = 8;
    public const int FirstSparseBlendShapeVersion = 8;

    private static readonly byte[] MagicHeader = [5, .. Encoding.ASCII.GetBytes(Magic)];

    public static Mesh Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Read(file);
    }

    public static Mesh Read(Stream input)
    {
        BinaryExtensions.RequireLittleEndian();
        Stream source = input;
        long start = input.CanSeek ? input.Position : 0;
        Span<byte> magic = stackalloc byte[MagicHeader.Length];
        input.ReadExactly(magic);
        if (!magic.SequenceEqual(MagicHeader))
        {
            // MeshX.Decode retries a file that is LZ4 framed as a whole.
            if (!input.CanSeek)
                throw new InvalidDataException("Not a MeshX file, and the stream cannot be rewound to try it as LZ4.");
            input.Position = start;
            source = new MemoryStream(Lz4Chunks.Decompress(input), writable: false);
            source.ReadExactly(magic);
            if (!magic.SequenceEqual(MagicHeader))
                throw new InvalidDataException("Invalid MeshX header.");
        }
        return ReadAfterMagic(source);
    }

    public static void Write(string path, Mesh mesh, AssetEncoding encoding = AssetEncoding.Lz4)
    {
        StagedFile.Write(path, staged =>
        {
            using FileStream file = File.Create(staged);
            Write(file, mesh, encoding);
        });
    }

    public static byte[] ToArray(Mesh mesh, AssetEncoding encoding = AssetEncoding.Lz4)
    {
        using var buffer = new MemoryStream();
        Write(buffer, mesh, encoding);
        return buffer.ToArray();
    }

    public static void Write(Stream output, Mesh mesh, AssetEncoding encoding = AssetEncoding.Lz4)
    {
        BinaryExtensions.RequireLittleEndian();
        mesh.Validate();
        int uvChannelCount = TrimmedUvChannelCount(mesh);

        using (var header = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            header.Write(Magic);
            header.Write(Version);
            header.Write(PackFlags(mesh.Normals is not null, mesh.Tangents is not null, mesh.Colors is not null, mesh.BoneBindings is not null));
            header.WriteVarUInt((ulong)mesh.VertexCount);
            header.WriteVarUInt((ulong)mesh.Submeshes.Count);
            header.WriteVarUInt((ulong)mesh.Bones.Count);
            header.WriteVarUInt((ulong)mesh.BlendShapes.Count);
            header.WriteVarUInt((ulong)uvChannelCount);
            for (int channel = 0; channel < uvChannelCount; channel++)
                header.Write((byte)mesh.UvChannels[channel].Dimension);
            header.WriteEnumName(mesh.ColorProfile);
            header.WriteVarUInt((ulong)encoding);
        }

        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
            WriteBody(writer, mesh, uvChannelCount);
        AssetPayload.Write(output, body.GetBuffer().AsSpan(0, (int)body.Length), encoding);
    }

    private static Mesh ReadAfterMagic(Stream source)
    {
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var mesh = new Mesh();
        int version = reader.ReadInt32();
        if (version > Version)
            throw new InvalidDataException($"MeshX version {version} is newer than the supported {Version}.");
        uint flags = reader.ReadUInt32();
        int vertexCount = reader.ReadVarCount();
        if (vertexCount == 0)
            return mesh;

        int submeshCount = 0, legacyTriangleCount = 0, blendShapeCount = 0, legacyMaterialCount = 1;
        if (version >= 3)
            submeshCount = reader.ReadVarCount();
        else
            legacyTriangleCount = reader.ReadVarCount();
        int boneCount = reader.ReadVarCount();
        if (version >= 4)
            blendShapeCount = reader.ReadVarCount();
        if (version is >= 1 and < 3)
            legacyMaterialCount = reader.ReadVarCount();
        var uvDimensions = new List<int>();
        if (version >= 6)
        {
            int uvChannelCount = reader.ReadVarCount();
            for (int channel = 0; channel < uvChannelCount; channel++)
                uvDimensions.Add(reader.ReadByte());
        }

        bool hasNormals = TakeFlag(ref flags), hasTangents = TakeFlag(ref flags);
        bool hasColors = TakeFlag(ref flags), hasBoneBindings = TakeFlag(ref flags);
        if (version < 6)
        {
            for (int channel = 0; channel < 4; channel++)
            {
                if (!TakeFlag(ref flags))
                    continue;
                while (uvDimensions.Count <= channel)
                    uvDimensions.Add(0);
                uvDimensions[channel] = 2;
            }
        }
        mesh.ColorProfile = version > 6 ? reader.ReadEnumName<ColorProfile>() : ColorProfile.sRGB;

        BinaryReader body = reader;
        MemoryStream? decoded = null;
        if (version >= 2)
        {
            // MeshX.Encoding is an int enum, so only the low 32 bits of the stored varint count.
            int stored = unchecked((int)reader.ReadVarUInt());
            if (stored is < (int)AssetEncoding.Plain or > (int)AssetEncoding.Lzma)
                throw new InvalidDataException($"Unknown body encoding {stored}.");
            var encoding = (AssetEncoding)stored;
            if (encoding != AssetEncoding.Plain)
            {
                decoded = new MemoryStream(AssetPayload.Read(source, encoding), writable: false);
                body = new BinaryReader(decoded, Encoding.UTF8);
            }
        }

        try
        {
            ReadBody(body, mesh, version, vertexCount, hasNormals, hasTangents, hasColors, hasBoneBindings,
                uvDimensions, submeshCount, legacyTriangleCount, legacyMaterialCount, boneCount, blendShapeCount);
        }
        finally
        {
            if (decoded is not null)
                body.Dispose();
        }
        return mesh;
    }

    private static void ReadBody(
        BinaryReader reader, Mesh mesh, int version, int vertexCount,
        bool hasNormals, bool hasTangents, bool hasColors, bool hasBoneBindings,
        List<int> uvDimensions, int submeshCount, int legacyTriangleCount, int legacyMaterialCount,
        int boneCount, int blendShapeCount)
    {
        mesh.Positions = reader.ReadUnmanagedArray<Float3>(vertexCount);
        if (hasNormals)
            mesh.Normals = reader.ReadUnmanagedArray<Float3>(vertexCount);
        if (hasTangents)
            mesh.Tangents = reader.ReadUnmanagedArray<Float4>(vertexCount);
        if (hasColors)
            mesh.Colors = reader.ReadUnmanagedArray<Color>(vertexCount);
        if (hasBoneBindings)
        {
            var bindings = new BoneBinding[vertexCount];
            for (int vertex = 0; vertex < vertexCount; vertex++)
                bindings[vertex] = ReadBoneBinding(reader);
            // Weights were not normalized on write before version 5, so MeshX.Decode normalizes them on read.
            if (version < 5)
            {
                for (int vertex = 0; vertex < vertexCount; vertex++)
                    bindings[vertex] = bindings[vertex].Normalized();
            }
            mesh.BoneBindings = bindings;
        }
        foreach (int dimension in uvDimensions)
        {
            var channel = new UvChannel(dimension, []);
            mesh.UvChannels.Add(channel.StoresData ? channel with { Values = reader.ReadUnmanagedArray<float>(dimension * vertexCount) } : channel);
        }

        if (version >= 3)
        {
            for (int index = 0; index < submeshCount; index++)
                mesh.Submeshes.Add(ReadSubmesh(reader));
        }
        else
        {
            ReadLegacyTriangles(reader, mesh, legacyTriangleCount, legacyMaterialCount);
        }

        for (int index = 0; index < boneCount; index++)
            mesh.Bones.Add(new Bone(reader.ReadString(), ValueCodec<Float4x4>.Default.Read(reader)));

        for (int index = 0; index < blendShapeCount; index++)
        {
            var shape = new BlendShape(reader.ReadString());
            if (version >= FirstSparseBlendShapeVersion)
                shape.Storage = (BlendShapeStorage)reader.ReadVarUInt();
            ReadBlendShape(reader, shape, vertexCount);
            mesh.BlendShapes.Add(shape);
        }
    }

    private static Submesh? ReadSubmesh(BinaryReader reader)
    {
        string topologyName = reader.ReadString();
        if (topologyName.Length == 0)
            return null;
        if (!Enum.TryParse(topologyName, out SubmeshTopology topology))
            throw new InvalidDataException($"Unknown submesh topology '{topologyName}'.");
        int elementCount = reader.ReadVarCount();
        int indicesPerElement = topology == SubmeshTopology.Triangles ? 3 : 1;
        return new Submesh(topology, reader.ReadUnmanagedArray<int>(IndexCount(elementCount, indicesPerElement)));
    }

    private static int IndexCount(int elementCount, int indicesPerElement) =>
        elementCount <= int.MaxValue / indicesPerElement ? elementCount * indicesPerElement
            : throw new InvalidDataException($"Submesh of {elementCount} elements is too large.");

    private static void ReadLegacyTriangles(BinaryReader reader, Mesh mesh, int triangleCount, int materialCount)
    {
        int[] indices = reader.ReadUnmanagedArray<int>(IndexCount(triangleCount, 3));
        if (materialCount == 1)
        {
            mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, indices));
            return;
        }
        int[] materials = reader.ReadUnmanagedArray<int>(triangleCount);
        var perMaterial = Enumerable.Range(0, materialCount).Select(_ => new List<int>()).ToArray();
        for (int triangle = 0; triangle < triangleCount; triangle++)
            perMaterial[materials[triangle]].AddRange(indices.AsSpan(triangle * 3, 3));
        foreach (List<int> materialIndices in perMaterial)
            mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, [.. materialIndices]));
    }

    private static void ReadBlendShape(BinaryReader reader, BlendShape shape, int vertexCount)
    {
        uint flags = (uint)reader.ReadVarUInt();
        shape.HasNormals = TakeFlag(ref flags);
        shape.HasTangents = TakeFlag(ref flags);
        int frameCount = reader.ReadVarCount();
        for (int index = 0; index < frameCount; index++)
        {
            var frame = new BlendShapeFrame(reader.ReadSingle());
            bool sparse = shape.Storage == BlendShapeStorage.Sparse;
            int entryCount = sparse ? reader.ReadVarCount() : vertexCount;
            frame.PositionDeltas = reader.ReadUnmanagedArray<Float3>(entryCount);
            if (shape.HasNormals)
                frame.NormalDeltas = reader.ReadUnmanagedArray<Float3>(entryCount);
            if (shape.HasTangents)
                frame.TangentDeltas = reader.ReadUnmanagedArray<Float3>(entryCount);
            if (sparse)
            {
                int rangeCount = reader.ReadVarCount();
                frame.Ranges = new List<SparseRange>(rangeCount);
                for (int range = 0; range < rangeCount; range++)
                    frame.Ranges.Add(new SparseRange(reader.ReadVarCount(), reader.ReadVarCount(), reader.ReadVarCount()));
            }
            shape.Frames.Add(frame);
        }
    }

    private static void WriteBody(BinaryWriter writer, Mesh mesh, int uvChannelCount)
    {
        writer.WriteUnmanagedArray<Float3>(mesh.Positions);
        if (mesh.Normals is not null)
            writer.WriteUnmanagedArray<Float3>(mesh.Normals);
        if (mesh.Tangents is not null)
            writer.WriteUnmanagedArray<Float4>(mesh.Tangents);
        if (mesh.Colors is not null)
            writer.WriteUnmanagedArray<Color>(mesh.Colors);
        if (mesh.BoneBindings is not null)
        {
            foreach (BoneBinding binding in mesh.BoneBindings)
                WriteBoneBinding(writer, binding);
        }
        for (int channel = 0; channel < uvChannelCount; channel++)
            writer.WriteUnmanagedArray<float>(mesh.UvChannels[channel].Values);

        foreach (Submesh? submesh in mesh.Submeshes)
        {
            if (submesh is null)
            {
                writer.Write("");
                continue;
            }
            writer.Write(submesh.Topology.ToString());
            writer.WriteVarUInt((ulong)submesh.ElementCount);
            writer.WriteUnmanagedArray<int>(submesh.Indices);
        }

        foreach (Bone bone in mesh.Bones)
        {
            writer.Write(bone.Name);
            ValueCodec<Float4x4>.Default.Write(writer, bone.BindPose);
        }

        foreach (BlendShape shape in mesh.BlendShapes)
        {
            writer.Write(shape.Name);
            writer.WriteVarUInt((ulong)shape.Storage);
            writer.WriteVarUInt(PackFlags(shape.HasNormals, shape.HasTangents));
            writer.WriteVarUInt((ulong)shape.Frames.Count);
            foreach (BlendShapeFrame frame in shape.Frames)
                WriteBlendShapeFrame(writer, shape, frame);
        }
        writer.Flush();
    }

    private static void WriteBlendShapeFrame(BinaryWriter writer, BlendShape shape, BlendShapeFrame frame)
    {
        writer.Write(frame.Weight);
        if (frame.Ranges is not null)
            writer.WriteVarUInt((ulong)frame.PositionDeltas.Length);
        writer.WriteUnmanagedArray<Float3>(frame.PositionDeltas);
        if (shape.HasNormals)
            writer.WriteUnmanagedArray<Float3>(frame.NormalDeltas!);
        if (shape.HasTangents)
            writer.WriteUnmanagedArray<Float3>(frame.TangentDeltas!);
        if (frame.Ranges is null)
            return;
        writer.WriteVarUInt((ulong)frame.Ranges.Count);
        foreach (SparseRange range in frame.Ranges)
        {
            writer.WriteVarUInt((ulong)range.DataIndex);
            writer.WriteVarUInt((ulong)range.StartVertex);
            writer.WriteVarUInt((ulong)range.Length);
        }
    }

    // An unused influence slot holds bone index -1.
    private static BoneBinding ReadBoneBinding(BinaryReader reader) => new(
        reader.ReadVarInt32(), reader.ReadVarInt32(), reader.ReadVarInt32(), reader.ReadVarInt32(),
        reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static void WriteBoneBinding(BinaryWriter writer, BoneBinding binding)
    {
        writer.WriteVarInt32(binding.BoneIndex0);
        writer.WriteVarInt32(binding.BoneIndex1);
        writer.WriteVarInt32(binding.BoneIndex2);
        writer.WriteVarInt32(binding.BoneIndex3);
        writer.Write(binding.Weight0);
        writer.Write(binding.Weight1);
        writer.Write(binding.Weight2);
        writer.Write(binding.Weight3);
    }

    // MeshX.TrimUVChannels: trailing unused channels are dropped before writing.
    private static int TrimmedUvChannelCount(Mesh mesh)
    {
        int count = mesh.UvChannels.Count;
        while (count > 0 && mesh.UvChannels[count - 1].Dimension == 0)
            count--;
        return count;
    }

    private static uint PackFlags(params ReadOnlySpan<bool> flags)
    {
        uint packed = 0;
        for (int index = 0; index < flags.Length; index++)
            packed |= (flags[index] ? 1u : 0u) << index;
        return packed;
    }

    private static bool TakeFlag(ref uint flags)
    {
        bool set = (flags & 1) != 0;
        flags >>= 1;
        return set;
    }
}
