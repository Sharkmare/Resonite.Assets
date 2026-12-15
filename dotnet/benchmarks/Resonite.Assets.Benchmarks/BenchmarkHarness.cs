using System.Diagnostics;

namespace Resonite.Assets.Benchmarks;

/// <summary>Milliseconds of one case: the median, the fastest and the 90th percentile run.</summary>
public readonly record struct Timing(double Median, double Fastest, double Percentile90, int Runs);

/// <summary>A timing and the bytes each run allocated on the measuring thread.</summary>
public readonly record struct Measurement(Timing Timing, long AllocatedPerRun);

/// <summary>Two interleaved timings and the median of each second run over the first run beside it.</summary>
public readonly record struct Interleaved(Timing First, Timing Second, double MedianPairRatio);

/// <summary>The two ratios the harness check reads, each of which should be about 2.</summary>
public readonly record struct HarnessCheck(double ScalingRatio, double MedianRatio)
{
    public const double LowestRatio = 1.6;
    public const double HighestRatio = 2.4;

    public bool Scales => Accepts(ScalingRatio);
    public bool MedianIsTypical => Accepts(MedianRatio);
    public bool Passed => Scales && MedianIsTypical;

    public static bool Accepts(double ratio) => ratio is >= LowestRatio and <= HighestRatio;
}

/// <summary>Times runs against a clock in milliseconds, which tests replace with one the runs advance.</summary>
public sealed class BenchmarkHarness(Func<double> nowMilliseconds)
{
    public const int WarmupRuns = 3;
    public const int MinimumRuns = 10;

    public static BenchmarkHarness WallClock { get; } =
        new(() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    public Measurement Measure<T>(Func<T> run, double budgetMilliseconds)
    {
        for (int warmup = 0; warmup < WarmupRuns; warmup++)
            GC.KeepAlive(run());
        var samples = new List<double>();
        long allocated = 0;
        double started = nowMilliseconds();
        while (samples.Count < MinimumRuns || nowMilliseconds() - started < budgetMilliseconds)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            samples.Add(TimeOne(run));
            allocated += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        }
        return new Measurement(Summarize(samples), allocated / samples.Count);
    }

    // Dividing within alternated pairs cancels a slow stretch that a per-budget median would absorb.
    public Interleaved MeasureInterleaved<T>(Func<T> first, Func<T> second, double budgetMilliseconds)
    {
        for (int warmup = 0; warmup < WarmupRuns; warmup++)
        {
            GC.KeepAlive(first());
            GC.KeepAlive(second());
        }
        var firstSamples = new List<double>();
        var secondSamples = new List<double>();
        double started = nowMilliseconds();
        while (firstSamples.Count < MinimumRuns || nowMilliseconds() - started < budgetMilliseconds)
        {
            firstSamples.Add(TimeOne(first));
            secondSamples.Add(TimeOne(second));
        }
        var pairRatios = firstSamples.Zip(secondSamples, (firstRun, secondRun) => secondRun / firstRun).ToArray();
        return new Interleaved(Summarize(firstSamples), Summarize(secondSamples), Summarize(pairRatios).Median);
    }

    /// <summary>Times a run and twice it, and a mix of 1 in 4 single runs against single runs.</summary>
    public HarnessCheck Check(Func<int, int> spin, int iterations, double budgetMilliseconds)
    {
        Interleaved scaling = MeasureInterleaved(() => spin(iterations), () => spin(2 * iterations), budgetMilliseconds);
        int call = 0;
        Interleaved mixed = MeasureInterleaved(() => spin(iterations),
            () => spin(call++ % 4 == 0 ? iterations : 2 * iterations), budgetMilliseconds);
        return new HarnessCheck(scaling.MedianPairRatio, mixed.MedianPairRatio);
    }

    public static Timing Summarize(IReadOnlyList<double> samples)
    {
        var sorted = samples.Order().ToArray();
        return new Timing(sorted[sorted.Length / 2], sorted[0], sorted[sorted.Length * 9 / 10], sorted.Length);
    }

    private double TimeOne<T>(Func<T> run)
    {
        double started = nowMilliseconds();
        T result = run();
        double elapsed = nowMilliseconds() - started;
        GC.KeepAlive(result);
        return elapsed;
    }
}
