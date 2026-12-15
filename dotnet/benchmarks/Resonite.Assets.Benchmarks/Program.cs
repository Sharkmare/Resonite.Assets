using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Benchmarks;

/// <summary>Times each case the way rust/benches/formats.rs does, one Stopwatch reading per run.</summary>
public static class Program
{
    private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(2);

    private const string CheckOption = "--check";
    private const int CheckSpinIterations = 200_000;
    private static readonly TimeSpan CheckBudget = TimeSpan.FromMilliseconds(300);

    private static readonly AssetEncoding[] AssetEncodings = [AssetEncoding.Plain, AssetEncoding.Lz4, AssetEncoding.Lzma];
    private static readonly DataTreeCompression[] TreeCompressions =
        [DataTreeCompression.Lz4, DataTreeCompression.Lzma, DataTreeCompression.Brotli];

    public static int Main(string[] args)
    {
        if (args.Contains(CheckOption))
            return CheckTheHarness();
        string filter = args.FirstOrDefault(argument => !argument.StartsWith("--", StringComparison.Ordinal)) ?? "";
        bool Selected(string label) => label.Contains(filter, StringComparison.Ordinal);
        bool EitherSelected(string kind, string name) => Selected($"{kind} write {name}") || Selected($"{kind} read {name}");
        void Case<T>(string label, int bytes, Func<T> run)
        {
            if (Selected(label))
                Measure(label, bytes, run);
        }

        Mesh mesh = BenchmarkInputs.GridMesh();
        foreach (AssetEncoding encoding in AssetEncodings)
        {
            string name = encoding.ToString().ToLowerInvariant();
            byte[] stored = MeshXFormat.ToArray(mesh, encoding);
            if (!EitherSelected("meshx", name))
                continue;
            Case($"meshx write {name}", stored.Length, () => MeshXFormat.ToArray(mesh, encoding));
            Case($"meshx read {name}", stored.Length, () => MeshXFormat.Read(new MemoryStream(stored, writable: false)));
        }

        Animation animation = BenchmarkInputs.CurveAnimation();
        foreach (AssetEncoding encoding in AssetEncodings)
        {
            string name = encoding.ToString().ToLowerInvariant();
            byte[] stored = AnimXFormat.ToArray(animation, encoding);
            if (!EitherSelected("animx", name))
                continue;
            Case($"animx write {name}", stored.Length, () => AnimXFormat.ToArray(animation, encoding));
            Case($"animx read {name}", stored.Length, () => AnimXFormat.Read(new MemoryStream(stored, writable: false)));
        }

        DataTreeDictionary tree = BenchmarkInputs.SlotTree();
        byte[] bson = Bson.Write(tree);
        if (Selected("bson write") || Selected("bson read"))
        {
            Case("bson write", bson.Length, () => Bson.Write(tree));
            Case("bson read", bson.Length, () => Bson.Read(bson));
        }
        foreach (DataTreeCompression compression in TreeCompressions)
        {
            string name = compression.ToString().ToLowerInvariant();
            byte[] stored = DataTreeFile.ToArray(tree, compression);
            if (!EitherSelected("datatree", name))
                continue;
            Case($"datatree write {name}", stored.Length, () => DataTreeFile.ToArray(tree, compression));
            Case($"datatree read {name}", stored.Length, () => DataTreeFile.Read(new MemoryStream(stored, writable: false)));
        }
        return 0;
    }

    private static void Measure<T>(string label, int bytes, Func<T> run)
    {
        var (timing, allocatedPerRun) = BenchmarkHarness.WallClock.Measure(run, TimeBudget.TotalMilliseconds);
        Console.WriteLine(
            $"{label,-28} {timing.Median,10:F3} ms median {timing.Fastest,10:F3} ms min {timing.Percentile90,10:F3} ms p90 "
            + $"{timing.Runs,6} runs {bytes,10} bytes {allocatedPerRun / 1024.0,10:F1} KB allocated");
    }

    private static int CheckTheHarness()
    {
        HarnessCheck check = BenchmarkHarness.WallClock.Check(Spin, CheckSpinIterations, CheckBudget.TotalMilliseconds);
        Console.WriteLine($"twice the work timed {check.ScalingRatio:F2} times as long: {(check.Scales ? "ok" : "FAILED")}");
        Console.WriteLine(
            $"median of 3 double runs in 4 is {check.MedianRatio:F2} times a single run: {(check.MedianIsTypical ? "ok" : "FAILED")}");
        return check.Passed ? 0 : 1;
    }

    private static int Spin(int iterations)
    {
        Thread.SpinWait(iterations);
        return iterations;
    }
}
