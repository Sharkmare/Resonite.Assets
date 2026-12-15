using BenchmarkDotNet.Attributes;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Benchmarks;

[MemoryDiagnoser]
public class MeshXBenchmarks
{
    private Mesh _mesh = null!;
    private byte[] _stored = [];

    [Params(AssetEncoding.Plain, AssetEncoding.Lz4, AssetEncoding.Lzma)]
    public AssetEncoding Encoding { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _mesh = BenchmarkInputs.GridMesh();
        _stored = MeshXFormat.ToArray(_mesh, Encoding);
    }

    [Benchmark]
    public byte[] Write() => MeshXFormat.ToArray(_mesh, Encoding);

    [Benchmark]
    public Mesh Read() => MeshXFormat.Read(new MemoryStream(_stored, writable: false));
}

[MemoryDiagnoser]
public class AnimXBenchmarks
{
    private Animation _animation = null!;
    private byte[] _stored = [];

    [Params(AssetEncoding.Plain, AssetEncoding.Lz4, AssetEncoding.Lzma)]
    public AssetEncoding Encoding { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _animation = BenchmarkInputs.CurveAnimation();
        _stored = AnimXFormat.ToArray(_animation, Encoding);
    }

    [Benchmark]
    public byte[] Write() => AnimXFormat.ToArray(_animation, Encoding);

    [Benchmark]
    public Animation Read() => AnimXFormat.Read(new MemoryStream(_stored, writable: false));
}

[MemoryDiagnoser]
public class BsonBenchmarks
{
    private DataTreeDictionary _tree = null!;
    private byte[] _bson = [];

    [GlobalSetup]
    public void Setup()
    {
        _tree = BenchmarkInputs.SlotTree();
        _bson = Bson.Write(_tree);
    }

    [Benchmark]
    public byte[] Write() => Bson.Write(_tree);

    [Benchmark]
    public DataTreeNode Read() => Bson.Read(_bson);
}

[MemoryDiagnoser]
public class DataTreeFileBenchmarks
{
    private DataTreeDictionary _tree = null!;
    private byte[] _stored = [];

    [Params(DataTreeCompression.Lz4, DataTreeCompression.Lzma, DataTreeCompression.Brotli)]
    public DataTreeCompression Compression { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _tree = BenchmarkInputs.SlotTree();
        _stored = DataTreeFile.ToArray(_tree, Compression);
    }

    [Benchmark]
    public byte[] Write() => DataTreeFile.ToArray(_tree, Compression);

    [Benchmark]
    public DataTreeDictionary Read() => DataTreeFile.Read(new MemoryStream(_stored, writable: false));
}
