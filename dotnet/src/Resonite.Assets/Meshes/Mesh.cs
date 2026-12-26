using Resonite.Assets.Values;

namespace Resonite.Assets.Meshes;

public sealed class Mesh
{
    public Float3[] Positions { get; set; } = [];
    public Float3[]? Normals { get; set; }
    public Float4[]? Tangents { get; set; }
    public Color[]? Colors { get; set; }
    public BoneBinding[]? BoneBindings { get; set; }
    public List<UvChannel> UvChannels { get; } = [];
    public List<Submesh?> Submeshes { get; } = [];
    public List<Bone> Bones { get; } = [];
    public List<BlendShape> BlendShapes { get; } = [];
    // A new engine MeshX starts Linear, the enum's zero, while files before version 7 read as sRGB.
    public ColorProfile ColorProfile { get; set; } = ColorProfile.Linear;

    public int VertexCount => Positions.Length;

    public void Validate()
    {
        RequireVertexLength(Normals, nameof(Normals));
        RequireVertexLength(Tangents, nameof(Tangents));
        RequireVertexLength(Colors, nameof(Colors));
        RequireVertexLength(BoneBindings, nameof(BoneBindings));
        for (int index = 0; index < UvChannels.Count; index++)
        {
            UvChannel channel = UvChannels[index];
            int expected = channel.StoresData ? channel.Dimension * VertexCount : 0;
            if (channel.Values.Length != expected)
                throw new InvalidOperationException($"UV channel {index} holds {channel.Values.Length} values, expected {expected}.");
        }
        foreach (Submesh? submesh in Submeshes)
            submesh?.Validate();
        foreach (BlendShape shape in BlendShapes)
            shape.Validate(VertexCount);
    }

    private void RequireVertexLength<T>(T[]? values, string name)
    {
        if (values is not null && values.Length != VertexCount)
            throw new InvalidOperationException($"{name} holds {values.Length} entries for {VertexCount} vertices.");
    }
}

// Renderite.Shared.ColorProfile, which MeshX stores by name.
public enum ColorProfile
{
    Linear,
    sRGB,
    sRGBAlpha,
}

public enum SubmeshTopology
{
    Points,
    Triangles,
}

public sealed record Submesh(SubmeshTopology Topology, int[] Indices)
{
    public int IndicesPerElement => Topology == SubmeshTopology.Triangles ? 3 : 1;
    public int ElementCount => Indices.Length / IndicesPerElement;

    internal void Validate()
    {
        if (Indices.Length % IndicesPerElement != 0)
            throw new InvalidOperationException($"{Topology} submesh has {Indices.Length} indices, not a multiple of {IndicesPerElement}.");
    }
}

// Only dimensions 2, 3 and 4 store data, and 0 marks an unused channel.
public sealed record UvChannel(int Dimension, float[] Values)
{
    public static UvChannel Empty { get; } = new(0, []);

    public bool StoresData => Dimension is >= 2 and <= 4;
}

public sealed record Bone(string Name, Float4x4 BindPose);

public record struct BoneBinding(
    int BoneIndex0, int BoneIndex1, int BoneIndex2, int BoneIndex3,
    float Weight0, float Weight1, float Weight2, float Weight3)
{
    public readonly BoneBinding Normalized()
    {
        // Multiplies by the reciprocal as Elements.Assets.BoneBinding.Normalize does, since division rounds.
        float total = Weight0 + Weight1 + Weight2 + Weight3;
        if (!(total > 0f))
            return this;
        float scale = 1f / total;
        return this with { Weight0 = Weight0 * scale, Weight1 = Weight1 * scale, Weight2 = Weight2 * scale, Weight3 = Weight3 * scale };
    }
}

public enum BlendShapeStorage : byte
{
    Dense,
    Sparse,
}

public sealed class BlendShape(string name)
{
    public string Name { get; set; } = name;
    public BlendShapeStorage Storage { get; set; } = BlendShapeStorage.Dense;
    public bool HasNormals { get; set; }
    public bool HasTangents { get; set; }
    public List<BlendShapeFrame> Frames { get; } = [];

    internal void Validate(int vertexCount)
    {
        for (int index = 0; index < Frames.Count; index++)
            Frames[index].Validate(this, index, vertexCount);
    }
}

public sealed class BlendShapeFrame(float weight)
{
    public float Weight { get; set; } = weight;
    public Float3[] PositionDeltas { get; set; } = [];
    public Float3[]? NormalDeltas { get; set; }
    public Float3[]? TangentDeltas { get; set; }
    public List<SparseRange>? Ranges { get; set; }

    public Float3[] DensePositions(int vertexCount) => Expand(PositionDeltas, vertexCount);
    public Float3[]? DenseNormals(int vertexCount) => NormalDeltas is null ? null : Expand(NormalDeltas, vertexCount);
    public Float3[]? DenseTangents(int vertexCount) => TangentDeltas is null ? null : Expand(TangentDeltas, vertexCount);

    private Float3[] Expand(Float3[] packed, int vertexCount)
    {
        if (Ranges is null)
            return packed;
        var dense = new Float3[vertexCount];
        foreach (SparseRange range in Ranges)
            packed.AsSpan(range.DataIndex, range.Length).CopyTo(dense.AsSpan(range.StartVertex, range.Length));
        return dense;
    }

    internal void Validate(BlendShape shape, int frameIndex, int vertexCount)
    {
        int expected = Ranges is null ? vertexCount : PositionDeltas.Length;
        if (PositionDeltas.Length != expected)
            throw new InvalidOperationException($"Blendshape '{shape.Name}' frame holds {PositionDeltas.Length} positions, expected {expected}.");
        if (shape.HasNormals != NormalDeltas is not null || (NormalDeltas is not null && NormalDeltas.Length != expected))
            throw new InvalidOperationException($"Blendshape '{shape.Name}' frame normals do not match the shape.");
        if (shape.HasTangents != TangentDeltas is not null || (TangentDeltas is not null && TangentDeltas.Length != expected))
            throw new InvalidOperationException($"Blendshape '{shape.Name}' frame tangents do not match the shape.");
        if ((shape.Storage == BlendShapeStorage.Sparse) != Ranges is not null)
            throw new InvalidOperationException($"Blendshape '{shape.Name}' storage is {shape.Storage} but its frame {(Ranges is null ? "has no" : "has")} ranges.");
        if (Ranges is null)
            return;
        for (int index = 0; index < Ranges.Count; index++)
        {
            SparseRange range = Ranges[index];
            if (range.DataIndex < 0 || range.Length < 0 || (long)range.DataIndex + range.Length > PositionDeltas.Length || range.StartVertex < 0 || (long)range.StartVertex + range.Length > vertexCount)
                throw new InvalidOperationException($"Blendshape '{shape.Name}' has a range outside its data or the mesh: frame {frameIndex}, range {index}, data {range.DataIndex}, vertex {range.StartVertex}, length {range.Length}.");
        }
    }
}

// IntegerRangeList<int>.RangeItem: Length vertices from StartVertex take offsets from DataIndex on.
public readonly record struct SparseRange(int DataIndex, int StartVertex, int Length);
