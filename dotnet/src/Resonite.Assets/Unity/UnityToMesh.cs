using System.Globalization;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Unity;

public sealed class UnityMeshOptions
{
    /// <summary>One name per bind pose, in bind pose order, since a Unity mesh keeps only hashes of its bone names.</summary>
    public IReadOnlyList<string>? BoneNames { get; init; }

    public ColorProfile VertexColourProfile { get; init; } = ColorProfile.Linear;
}

/// <summary>A Unity mesh as the library Mesh, refusing by name what the library cannot hold.</summary>
public static class UnityToMesh
{
    public const int TrianglesTopology = 0;
    public const int PointsTopology = 5;
    public const int MaximumUvChannels = 8;
    public const double FullWeightsPerUnit = 100;

    public static Mesh Convert(UnityMesh unityMesh, UnityMeshOptions? options = null)
    {
        options ??= new UnityMeshOptions();
        if (options.VertexColourProfile is not (ColorProfile.Linear or ColorProfile.sRGB))
            throw new ArgumentException($"Vertex colours are stored as Linear or sRGB, not {options.VertexColourProfile}.", nameof(options));
        string where = $"Unity mesh '{unityMesh.Name}'";
        Dictionary<string, UnityMeshChannel> channels = unityMesh.Channels.ToDictionary(channel => channel.Name);
        var mesh = new Mesh
        {
            Positions = [.. Triples(Required(channels, "position", where), where)],
            ColorProfile = options.VertexColourProfile,
        };
        if (channels.TryGetValue("normal", out UnityMeshChannel? normal))
            mesh.Normals = [.. Triples(normal, where)];
        if (channels.TryGetValue("tangent", out UnityMeshChannel? tangent))
            mesh.Tangents = [.. Quads(tangent, where, (x, y, z, w) => new Float4(x, y, z, w))];
        if (channels.TryGetValue("color", out UnityMeshChannel? color))
            mesh.Colors = [.. Quads(color, where, (r, g, b, a) => new Color(r, g, b, a))];
        AddUvChannels(mesh, channels, where);
        AddBones(mesh, unityMesh, channels, options, where);
        AddSubmeshes(mesh, unityMesh, where);
        AddBlendShapes(mesh, unityMesh, where);
        mesh.Validate();
        return mesh;
    }

    private static UnityMeshChannel Required(Dictionary<string, UnityMeshChannel> channels, string name, string where) =>
        channels.TryGetValue(name, out UnityMeshChannel? channel) ? channel : throw new InvalidDataException($"{where} has no {name} channel.");

    private static float Single(double value) => (float)value;

    private static IEnumerable<Float3> Triples(UnityMeshChannel channel, string where)
    {
        if (channel.Dimension != 3)
            throw new InvalidDataException($"{where}: the {channel.Name} channel has dimension {channel.Dimension}, expected 3.");
        for (int at = 0; at < channel.Values.Count; at += 3)
            yield return new Float3(Single(channel.Values[at]), Single(channel.Values[at + 1]), Single(channel.Values[at + 2]));
    }

    private static IEnumerable<T> Quads<T>(UnityMeshChannel channel, string where, Func<float, float, float, float, T> make)
    {
        if (channel.Dimension != 4)
            throw new InvalidDataException($"{where}: the {channel.Name} channel has dimension {channel.Dimension}, expected 4.");
        for (int at = 0; at < channel.Values.Count; at += 4)
            yield return make(Single(channel.Values[at]), Single(channel.Values[at + 1]), Single(channel.Values[at + 2]), Single(channel.Values[at + 3]));
    }

    private static void AddUvChannels(Mesh mesh, Dictionary<string, UnityMeshChannel> channels, string where)
    {
        int last = -1;
        for (int slot = 0; slot < MaximumUvChannels; slot++)
            if (channels.ContainsKey($"uv{slot}"))
                last = slot;
        for (int slot = 0; slot <= last; slot++)
        {
            if (!channels.TryGetValue($"uv{slot}", out UnityMeshChannel? uv))
            {
                mesh.UvChannels.Add(UvChannel.Empty);
                continue;
            }
            if (uv.Dimension is < 2 or > 4)
                throw new InvalidDataException($"{where}: the uv{slot} channel has dimension {uv.Dimension}, and only 2 to 4 are stored.");
            mesh.UvChannels.Add(new UvChannel(uv.Dimension, [.. uv.Values.Select(Single)]));
        }
    }

    private static void AddBones(Mesh mesh, UnityMesh unityMesh, Dictionary<string, UnityMeshChannel> channels, UnityMeshOptions options, string where)
    {
        int bindPoseCount = unityMesh.BindPoses.Count;
        if (bindPoseCount == 0 && options.BoneNames is { Count: > 0 })
            throw new InvalidDataException($"{where} has no bind poses, but {options.BoneNames.Count} bone names were given.");
        if (bindPoseCount > 0)
        {
            if (options.BoneNames is null)
                throw new InvalidDataException($"{where} has {bindPoseCount} bind poses and keeps only hashes of its bone names, so the bone names are needed.");
            if (options.BoneNames.Count != bindPoseCount)
                throw new InvalidDataException($"{where} has {bindPoseCount} bind poses, but {options.BoneNames.Count} bone names were given.");
            for (int bone = 0; bone < bindPoseCount; bone++)
            {
                float[] pose = [.. unityMesh.BindPoses[bone].Select((value, entry) => UnityText.Single(value, $"{where}: m_BindPose[{bone}].e{entry / 4}{entry % 4}"))];
                mesh.Bones.Add(new Bone(options.BoneNames[bone], new Float4x4(
                    pose[0], pose[1], pose[2], pose[3],
                    pose[4], pose[5], pose[6], pose[7],
                    pose[8], pose[9], pose[10], pose[11],
                    pose[12], pose[13], pose[14], pose[15])));
            }
        }
        bool hasWeights = channels.TryGetValue("blend_weight", out UnityMeshChannel? weights);
        bool hasIndices = channels.TryGetValue("blend_indices", out UnityMeshChannel? indices);
        if (hasWeights != hasIndices)
            throw new InvalidDataException($"{where} has only one of the blend_weight and blend_indices channels.");
        if (!hasWeights)
            return;
        if (weights!.Dimension != 4 || indices!.Dimension != 4)
            throw new InvalidDataException($"{where}: the blend_weight and blend_indices channels need dimension 4, not {weights!.Dimension} and {indices!.Dimension}.");
        var bindings = new BoneBinding[mesh.VertexCount];
        for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
        {
            int[] bones = new int[4];
            for (int slot = 0; slot < 4; slot++)
            {
                double raw = indices.Values[vertex * 4 + slot];
                if (raw != Math.Floor(raw) || raw < 0 || raw >= bindPoseCount)
                    throw new InvalidDataException($"{where}: vertex {vertex} names bone {raw}, but the mesh has {bindPoseCount} bind poses.");
                bones[slot] = (int)raw;
            }
            bindings[vertex] = new BoneBinding(
                bones[0], bones[1], bones[2], bones[3],
                Single(weights.Values[vertex * 4]), Single(weights.Values[vertex * 4 + 1]), Single(weights.Values[vertex * 4 + 2]), Single(weights.Values[vertex * 4 + 3]));
        }
        mesh.BoneBindings = bindings;
    }

    private static void AddSubmeshes(Mesh mesh, UnityMesh unityMesh, string where)
    {
        int width = unityMesh.IndexFormat == 0 ? 2 : 4;
        for (int position = 0; position < unityMesh.SubMeshes.Count; position++)
        {
            UnityMeshSubMesh subMesh = unityMesh.SubMeshes[position];
            string subWhere = $"{where}: m_SubMeshes[{position}]";
            SubmeshTopology topology = UnityText.Whole(subMesh.Topology, $"{subWhere}.topology") switch
            {
                TrianglesTopology => SubmeshTopology.Triangles,
                PointsTopology => SubmeshTopology.Points,
                var other => throw new InvalidDataException($"{subWhere} has topology {other}, and only triangles (0) and points (5) are read."),
            };
            long firstByte = UnityText.Whole(subMesh.FirstByte, $"{subWhere}.firstByte");
            if (firstByte % width != 0)
                throw new InvalidDataException($"{subWhere}: firstByte {firstByte} is not a multiple of the index width {width}.");
            int first = (int)(firstByte / width);
            int count = (int)UnityText.Whole(subMesh.IndexCount, $"{subWhere}.indexCount", 0, int.MaxValue);
            long baseVertex = UnityText.Whole(subMesh.BaseVertex, $"{subWhere}.baseVertex", int.MinValue, uint.MaxValue);
            int[] indices = new int[count];
            for (int at = 0; at < count; at++)
            {
                long vertex = unityMesh.Indices[first + at] + baseVertex;
                if (vertex < 0 || vertex >= mesh.VertexCount)
                    throw new InvalidDataException($"{subWhere}: index {at} reaches vertex {vertex}, but the mesh has {mesh.VertexCount}.");
                indices[at] = (int)vertex;
            }
            mesh.Submeshes.Add(new Submesh(topology, indices));
        }
    }

    private static Float3 Vector(UnityMeshVector value, string path) => new(
        UnityText.Single(value.X, $"{path}.x"),
        UnityText.Single(value.Y, $"{path}.y"),
        UnityText.Single(value.Z, $"{path}.z"));

    private static void AddBlendShapes(Mesh mesh, UnityMesh unityMesh, string where)
    {
        for (int number = 0; number < unityMesh.ShapeChannels.Count; number++)
        {
            UnityMeshShapeChannel channel = unityMesh.ShapeChannels[number];
            string channelPath = $"{where}: m_Shapes.channels[{number}]";
            int frameIndex = UnityText.Int32(channel.FrameIndex, $"{channelPath}.frameIndex");
            int frameCount = UnityText.Int32(channel.FrameCount, $"{channelPath}.frameCount");
            string shapeWhere = $"{where}: blend shape '{channel.Name}'";
            int held = Math.Min(unityMesh.Shapes.Count, unityMesh.FullWeights.Count);
            if (frameIndex < 0 || frameCount < 0 || (long)frameIndex + frameCount > held)
                throw new InvalidDataException($"{shapeWhere} names frames past the {unityMesh.Shapes.Count} the mesh holds: frameIndex {frameIndex}, frameCount {frameCount}.");
            var shape = new BlendShape(channel.Name) { Storage = BlendShapeStorage.Sparse };
            for (int frame = 0; frame < frameCount; frame++)
            {
                UnityMeshShape source = unityMesh.Shapes[frameIndex + frame];
                bool hasNormals = source.HasNormals == "1";
                bool hasTangents = source.HasTangents == "1";
                if (frame == 0)
                {
                    shape.HasNormals = hasNormals;
                    shape.HasTangents = hasTangents;
                }
                else if (hasNormals != shape.HasNormals || hasTangents != shape.HasTangents)
                    throw new InvalidDataException($"{shapeWhere}: its frames differ in having normals or tangents.");
                double fullWeight = UnityText.Number(unityMesh.FullWeights[frameIndex + frame], $"{where}: m_Shapes.fullWeights[{frameIndex + frame}]");
                shape.Frames.Add(BuildFrame(unityMesh, source, frameIndex + frame, Single(fullWeight / FullWeightsPerUnit), hasNormals, hasTangents, mesh.VertexCount, shapeWhere, where));
            }
            mesh.BlendShapes.Add(shape);
        }
    }

    private static BlendShapeFrame BuildFrame(UnityMesh unityMesh, UnityMeshShape source, int number, float weight, bool hasNormals, bool hasTangents, int vertexCount, string where, string mesh)
    {
        int first = UnityText.Int32(source.FirstVertex, $"{mesh}: m_Shapes.shapes[{number}].firstVertex");
        int count = UnityText.Int32(source.VertexCount, $"{mesh}: m_Shapes.shapes[{number}].vertexCount");
        if (first < 0 || count < 0 || (long)first + count > unityMesh.ShapeVertices.Count)
            throw new InvalidDataException($"{where} reaches past the {unityMesh.ShapeVertices.Count} blend shape vertices the mesh holds: firstVertex {first}, vertexCount {count}.");
        var frame = new BlendShapeFrame(weight) { Ranges = [] };
        var positions = new Float3[count];
        var normals = hasNormals ? new Float3[count] : null;
        var tangents = hasTangents ? new Float3[count] : null;
        long previous = -2;
        for (int at = 0; at < count; at++)
        {
            UnityMeshShapeVertex vertex = unityMesh.ShapeVertices[first + at];
            string path = $"{mesh}: m_Shapes.vertices[{first + at}]";
            long index = UnityText.Whole(vertex.Index, $"{path}.index");
            if ((at > 0 && index <= previous) || index < 0 || index >= vertexCount)
                throw new InvalidDataException($"{where}: delta {at} moves vertex {index}, which is out of order or outside the mesh.");
            if (index != previous + 1)
                frame.Ranges.Add(new SparseRange(at, (int)index, 0));
            frame.Ranges[^1] = frame.Ranges[^1] with { Length = frame.Ranges[^1].Length + 1 };
            previous = index;
            positions[at] = Vector(vertex.Vertex, $"{path}.vertex");
            if (normals is not null)
                normals[at] = Vector(vertex.Normal, $"{path}.normal");
            if (tangents is not null)
                tangents[at] = Vector(vertex.Tangent, $"{path}.tangent");
        }
        frame.PositionDeltas = positions;
        frame.NormalDeltas = normals;
        frame.TangentDeltas = tangents;
        return frame;
    }
}
