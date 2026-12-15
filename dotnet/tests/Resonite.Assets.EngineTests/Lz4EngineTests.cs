#if ENGINE
using LZ4;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using EngineAnimX = Elements.Assets.AnimX;
using EngineDataTrees = Elements.Core.DataTreeConverter;
using EngineMeshX = Elements.Assets.MeshX;
using OurAnimX = Resonite.Assets.Animations.AnimXFormat;
using OurMeshX = Resonite.Assets.Meshes.MeshXFormat;

namespace Resonite.Assets.EngineTests;

public class Lz4EngineTests
{
    public static TheoryData<string> Lz4Fixtures() => Fixtures.Files("lz4", "*.lz4");
    public static TheoryData<string> MeshFixtures() => Fixtures.Files("meshx", "*.plain.meshx");
    public static TheoryData<string> AnimationFixtures() => Fixtures.Files("animx", "*.plain.animx");
    public static TheoryData<string> DataTreeFixtures() => Fixtures.Files("datatree", "*.lz4bson");

    [Theory]
    [MemberData(nameof(Lz4Fixtures))]
    public void Our_lz4_chunks_are_what_LZ4Stream_writes(string path)
    {
        byte[] fixture = File.ReadAllBytes(path);
        byte[] raw = Lz4Chunks.Decompress(new MemoryStream(fixture));
        Assert.Equal(EngineChunks(raw), fixture);
        using var ours = new MemoryStream();
        Lz4Chunks.Compress(raw, ours);
        Assert.Equal(fixture, ours.ToArray());
    }

    [Theory]
    [MemberData(nameof(MeshFixtures))]
    public void Our_lz4_mesh_is_byte_identical_to_the_engine(string path)
    {
        byte[] engine = new EngineMeshX(path).SaveToArray(EngineMeshX.Encoding.LZ4);
        Assert.Equal(engine, OurMeshX.ToArray(OurMeshX.Read(path), AssetEncoding.Lz4));
    }

    [Theory]
    [MemberData(nameof(AnimationFixtures))]
    public void Our_lz4_animation_is_byte_identical_to_the_engine(string path)
    {
        using FileStream file = File.OpenRead(path);
        var animation = new EngineAnimX(file);
        Assert.Equal(Fixtures.Encode(animation, EngineAnimX.Encoding.LZ4), OurAnimX.ToArray(OurAnimX.Read(path), AssetEncoding.Lz4));
    }

    [Theory]
    [MemberData(nameof(DataTreeFixtures))]
    public void Our_lz4_data_tree_file_is_byte_identical_to_the_engine(string path)
    {
        using var engine = new MemoryStream();
        EngineDataTrees.ToLZ4BSON(EngineDataTrees.Load(path), engine);
        DataTreeNode resaved = Fixtures.AsEngineResaves(DataTreeFile.Read(path));
        Assert.Equal(engine.ToArray(), DataTreeFile.ToArray((DataTreeDictionary)resaved, DataTreeCompression.Lz4));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(128)]
    public void Another_number_of_chain_attempts_does_not_write_the_engine_bytes(int maxAttempts)
    {
        int differing = 0;
        foreach (string path in Directory.GetFiles(Fixtures.PathOf("lz4"), "*.lz4"))
        {
            byte[] raw = Lz4Chunks.Decompress(new MemoryStream(File.ReadAllBytes(path)));
            byte[] chunk = raw[..Math.Min(raw.Length, Lz4Chunks.ChunkBytes)];
            byte[] engine = LZ4Codec.EncodeHC(chunk, 0, chunk.Length);
            var ours = new byte[LZ4Codec.MaximumOutputLength(chunk.Length)];
            int length = Lz4HighCompression.Encode(chunk, ours, maxAttempts);
            if (!ours.AsSpan(0, Math.Max(length, 0)).SequenceEqual(engine))
                differing++;
        }
        Assert.NotEqual(0, differing);
    }

    private static byte[] EngineChunks(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var stream = new LZ4Stream(output, LZ4StreamMode.Compress, LZ4StreamFlags.HighCompression))
            stream.Write(raw, 0, raw.Length);
        return output.ToArray();
    }
}
#endif
