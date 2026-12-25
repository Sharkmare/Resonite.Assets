#if ENGINE
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using EngineAnimJ = Elements.Assets.AnimJImporter;
using EngineAnimX = Elements.Assets.AnimX;
using EngineDataTrees = Elements.Core.DataTreeConverter;
using EngineMeshX = Elements.Assets.MeshX;
using OurAnimX = Resonite.Assets.Animations.AnimXFormat;
using OurMeshX = Resonite.Assets.Meshes.MeshXFormat;

namespace Resonite.Assets.EngineTests;

public class EngineOracleTests
{
    public static TheoryData<string> MeshFixtures() => Fixtures.Files("meshx", "*.meshx");
    public static TheoryData<string> AnimationFixtures() => Fixtures.Files("animx", "*.animx");
    public static TheoryData<string> AnimJFixtures() => Fixtures.Files("animj", "*.animj");
    public static TheoryData<string> DataTreeFixtures() => Fixtures.Files("datatree", "*.brson", "*.lz4bson", "*.7zbson", "*.frdt");

    [Theory]
    [MemberData(nameof(MeshFixtures))]
    public void Engine_reads_our_mesh_and_writes_our_plain_bytes(string path)
    {
        byte[] engine = new EngineMeshX(path).SaveToArray(EngineMeshX.Encoding.Plain);
        Assert.Equal(File.ReadAllBytes(Fixtures.PlainSibling(path)), engine);
    }

    [Theory]
    [MemberData(nameof(MeshFixtures))]
    public void We_read_every_mesh_encoding_the_engine_writes(string path)
    {
        var mesh = new EngineMeshX(path);
        foreach (EngineMeshX.Encoding encoding in Enum.GetValues<EngineMeshX.Encoding>())
        {
            byte[] engineBytes = mesh.SaveToArray(encoding);
            byte[] ours = OurMeshX.ToArray(OurMeshX.Read(new MemoryStream(engineBytes)), AssetEncoding.Plain);
            Assert.Equal(File.ReadAllBytes(Fixtures.PlainSibling(path)), ours);
        }
    }

    [Theory]
    [MemberData(nameof(MeshFixtures))]
    public void Our_lzma_mesh_is_byte_identical_to_the_engine(string path)
    {
        byte[] engine = new EngineMeshX(path).SaveToArray(EngineMeshX.Encoding.LZMA);
        Assert.Equal(engine, OurMeshX.ToArray(OurMeshX.Read(path), AssetEncoding.Lzma));
    }

    [Theory]
    [MemberData(nameof(AnimationFixtures))]
    public void Engine_reads_our_animation_and_writes_our_plain_bytes(string path)
    {
        using FileStream file = File.OpenRead(path);
        var animation = new EngineAnimX(file);
        Assert.Equal(File.ReadAllBytes(Fixtures.PlainSibling(path)), Fixtures.Encode(animation, EngineAnimX.Encoding.Plain));
    }

    [Theory]
    [MemberData(nameof(AnimationFixtures))]
    public void We_read_every_animation_encoding_the_engine_writes(string path)
    {
        using FileStream file = File.OpenRead(path);
        var animation = new EngineAnimX(file);
        foreach (EngineAnimX.Encoding encoding in Enum.GetValues<EngineAnimX.Encoding>())
        {
            byte[] engineBytes = Fixtures.Encode(animation, encoding);
            byte[] ours = OurAnimX.ToArray(OurAnimX.Read(new MemoryStream(engineBytes)), AssetEncoding.Plain);
            Assert.Equal(File.ReadAllBytes(Fixtures.PlainSibling(path)), ours);
        }
    }

    [Theory]
    [MemberData(nameof(AnimJFixtures))]
    public void Engine_imports_our_animj_into_the_same_animation_we_do(string path)
    {
        EngineAnimX imported = EngineAnimJ.ImportFromFile(path);
        byte[] expected = File.ReadAllBytes(Path.ChangeExtension(path, ".imported.plain.animx"));
        Assert.Equal(expected, Fixtures.Encode(imported, EngineAnimX.Encoding.Plain));
    }

    [Theory]
    [MemberData(nameof(DataTreeFixtures))]
    public void Engine_loads_our_data_tree_and_resaves_it_as_we_predict(string path)
    {
        Elements.Core.DataTreeDictionary tree = EngineDataTrees.Load(path);
        using var engineBson = new MemoryStream();
        EngineDataTrees.ToRawBSON(tree, engineBson);
        DataTreeDictionary ours = DataTreeFile.Read(path);
        Assert.Equal(Bson.Write(Fixtures.AsEngineResaves(ours)), engineBson.ToArray());
    }

    [Theory]
    [MemberData(nameof(DataTreeFixtures))]
    public void We_read_every_data_tree_compression_the_engine_writes(string path)
    {
        Elements.Core.DataTreeDictionary tree = EngineDataTrees.Load(path);
        byte[] expected = Bson.Write(Fixtures.AsEngineResaves(DataTreeFile.Read(path)));
        foreach (Action<Elements.Core.DataTreeDictionary, Stream> save in new Action<Elements.Core.DataTreeDictionary, Stream>[]
                 { (root, stream) => EngineDataTrees.ToBRSON(root, stream), EngineDataTrees.ToLZ4BSON, EngineDataTrees.To7zBSON })
        {
            using var engineFile = new MemoryStream();
            save(tree, engineFile);
            engineFile.Position = 0;
            Assert.Equal(expected, Bson.Write(DataTreeFile.Read(engineFile)));
        }
    }
}
#else
namespace Resonite.Assets.EngineTests;

public class EngineOracleTests
{
    [Fact(Skip = "No Resonite install found; set RESONITE_DIR to its folder and rebuild.")]
    public void Engine_oracle() { }
}
#endif
