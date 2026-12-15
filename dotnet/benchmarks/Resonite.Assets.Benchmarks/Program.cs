using System.Diagnostics;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Benchmarks;

/// <summary>Times each case the way rust/benches/formats.rs does, one Stopwatch reading per run.</summary>
public static class Program
{
    private const int WarmupRuns = 3;
    private const int MinimumRuns = 10;
    private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(2);

    private const string CheckOption = "--check";
    private const int CheckSpinIterations = 200_000;
    private const double CheckLowestRatio = 1.6;
    private const double CheckHighestRatio = 2.4;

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

    private static Timing Measure<T>(string label, int bytes, Func<T> run, TimeSpan? budget = null)
    {
        for (int warmup = 0; warmup < WarmupRuns; warmup++)
            GC.KeepAlive(run());
        var samples = new List<double>();
        long allocated = 0;
        TimeSpan limit = budget ?? TimeBudget;
        long started = Stopwatch.GetTimestamp();
        while (samples.Count < MinimumRuns || Stopwatch.GetElapsedTime(started) < limit)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long runStarted = Stopwatch.GetTimestamp();
            T result = run();
            samples.Add(Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds);
            allocated += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            GC.KeepAlive(result);
        }
        samples.Sort();
        var timing = new Timing(samples[samples.Count / 2], samples[0], samples[samples.Count * 9 / 10], samples.Count);
        Console.WriteLine(
            $"{label,-28} {timing.Median,10:F3} ms median {timing.Fastest,10:F3} ms min {timing.Percentile90,10:F3} ms p90 "
            + $"{timing.Runs,6} runs {bytes,10} bytes {allocated / samples.Count / 1024.0,10:F1} KB allocated");
        return timing;
    }

    // Twice the spinning must read as about twice the time, and with three runs in four slow, the median must be a slow run.
    private static int CheckTheHarness()
    {
        TimeSpan budget = TimeSpan.FromMilliseconds(300);
        Timing single = Measure("check spin x1", 0, () => Spin(CheckSpinIterations), budget);
        Timing twice = Measure("check spin x2", 0, () => Spin(2 * CheckSpinIterations), budget);
        double ratio = twice.Median / single.Median;
        bool scales = ratio is >= CheckLowestRatio and <= CheckHighestRatio;
        Console.WriteLine($"twice the work timed {ratio:F2} times as long: {(scales ? "ok" : "FAILED")}");

        int call = 0;
        Timing mixed = Measure("check spin mostly x2", 0,
            () => Spin(call++ % 4 == 0 ? CheckSpinIterations : 2 * CheckSpinIterations), budget);
        double medianOverFastest = mixed.Median / mixed.Fastest;
        bool median = medianOverFastest is >= CheckLowestRatio and <= CheckHighestRatio;
        Console.WriteLine($"median of mostly slow runs is {medianOverFastest:F2} times the fastest: {(median ? "ok" : "FAILED")}");
        return scales && median ? 0 : 1;
    }

    private static int Spin(int iterations)
    {
        Thread.SpinWait(iterations);
        return iterations;
    }

    private readonly record struct Timing(double Median, double Fastest, double Percentile90, int Runs);
}
