using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Compression;
using Resonite.Assets.Meshes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

public class MeshXTests
{
    [Fact]
    public void Full_mesh_reads_back_every_attribute()
    {
        Mesh written = FixtureCatalog.Meshes["full_static"]();
        Mesh read = RoundTrip(written, AssetEncoding.Lz4);

        Assert.Equal(written.Positions, read.Positions);
        Assert.Equal(written.Normals, read.Normals);
        Assert.Equal(written.Tangents, read.Tangents);
        Assert.Equal(written.Colors, read.Colors);
        Assert.Equal(ColorProfile.sRGBAlpha, read.ColorProfile);
        Assert.Equal([2, 3, 0, 4], read.UvChannels.Select(channel => channel.Dimension));
        Assert.Equal(written.UvChannels[3].Values, read.UvChannels[3].Values);
        Assert.Null(read.Submeshes[1]);
        Assert.Equal(SubmeshTopology.Points, read.Submeshes[2]!.Topology);
        Assert.Equal([4, 0], read.Submeshes[2]!.Indices);
        Assert.Empty(read.Submeshes[3]!.Indices);
    }

    [Fact]
    public void Skin_bones_and_both_blendshape_storages_read_back()
    {
        Mesh written = FixtureCatalog.Meshes["skinned_blendshapes"]();
        Mesh read = RoundTrip(written, AssetEncoding.Lzma);

        Assert.Equal(written.BoneBindings, read.BoneBindings);
        Assert.Equal(written.Bones, read.Bones);
        BlendShape sparse = read.BlendShapes[1];
        Assert.Equal(BlendShapeStorage.Sparse, sparse.Storage);
        Assert.Equal(written.BlendShapes[1].Frames[0].Ranges, sparse.Frames[0].Ranges);
        Float3[] dense = sparse.Frames[0].DensePositions(read.VertexCount);
        Assert.Equal(new Float3(0, -0.2f, 0), dense[2]);
        Assert.Equal(new Float3(0.3f, 0, 0), dense[5]);
        Assert.Equal(default, dense[0]);
        Assert.Equal(written.BlendShapes[0].Frames[1].TangentDeltas, read.BlendShapes[0].Frames[1].TangentDeltas);
        Assert.Empty(read.BlendShapes[2].Frames);
    }

    [Fact]
    public void Empty_mesh_stops_after_the_vertex_count()
    {
        Mesh read = RoundTrip(new Mesh(), AssetEncoding.Plain);
        Assert.Equal(0, read.VertexCount);
        Assert.Empty(read.Submeshes);
        Assert.Equal(ColorProfile.Linear, read.ColorProfile);
    }

    [Fact]
    public void A_file_lz4_framed_as_a_whole_is_read()
    {
        byte[] plain = MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Plain);
        using var framed = new MemoryStream();
        Lz4Chunks.Compress(plain, framed);
        framed.Position = 0;
        Assert.Equal(plain, MeshXFormat.ToArray(MeshXFormat.Read(framed), AssetEncoding.Plain));
    }

    [Fact]
    public void Version_2_legacy_triangles_split_by_material_and_weights_are_normalized()
    {
        using var file = new MemoryStream();
        using (var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("MeshX");
            writer.Write(2);
            writer.Write(0b1_1000u);               // bit 3 bone bindings, bit 4 UV channel 0
            writer.WriteVarUInt(3);                // vertices
            writer.WriteVarUInt(2);                // legacy triangles
            writer.WriteVarUInt(1);                // bones
            writer.WriteVarUInt(2);                // legacy materials
            writer.WriteVarUInt((ulong)AssetEncoding.Plain);
            foreach (float value in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 })
                writer.Write(value);
            for (int vertex = 0; vertex < 3; vertex++)
            {
                writer.WriteVarUInt(0); writer.WriteVarUInt(0); writer.WriteVarUInt(0); writer.WriteVarUInt(0);
                writer.Write(2f); writer.Write(2f); writer.Write(0f); writer.Write(0f);
            }
            foreach (float value in new float[] { 0, 0, 1, 0, 0, 1 })
                writer.Write(value);
            foreach (int index in new[] { 0, 1, 2, 2, 1, 0 })
                writer.Write(index);
            writer.Write(1);                       // triangle 0 uses material 1
            writer.Write(0);
            writer.Write("Root");
            ValueCodec<Float4x4>.Default.Write(writer, Float4x4.Identity);
        }
        file.Position = 0;

        Mesh mesh = MeshXFormat.Read(file);

        Assert.Equal([2, 1, 0], mesh.Submeshes[0]!.Indices);
        Assert.Equal([0, 1, 2], mesh.Submeshes[1]!.Indices);
        Assert.Equal(0.5f, mesh.BoneBindings![0].Weight0);
        Assert.Equal(2, mesh.UvChannels[0].Dimension);
        Assert.Equal(ColorProfile.sRGB, mesh.ColorProfile);
        Assert.Equal("Root", mesh.Bones[0].Name);
    }

    [Fact]
    public void Newer_version_is_refused()
    {
        byte[] bytes = MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Plain);
        bytes[6] = 9;
        Assert.Throws<InvalidDataException>(() => MeshXFormat.Read(new MemoryStream(bytes)));
    }

    [Fact]
    public void Mismatched_attribute_length_is_refused_before_writing()
    {
        Mesh mesh = FixtureCatalog.Meshes["triangle"]();
        mesh.Normals = [new Float3(0, 1, 0)];
        Assert.Throws<InvalidOperationException>(() => MeshXFormat.ToArray(mesh));
    }

    private static Mesh RoundTrip(Mesh mesh, AssetEncoding encoding)
        => MeshXFormat.Read(new MemoryStream(MeshXFormat.ToArray(mesh, encoding)));
}
