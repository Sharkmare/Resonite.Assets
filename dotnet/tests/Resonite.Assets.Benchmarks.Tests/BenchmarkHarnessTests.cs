using Resonite.Assets.Benchmarks;

namespace Resonite.Assets.Benchmarks.Tests;

/// <summary>The harness logic against a clock that only the timed runs advance, so every ratio is exact.</summary>
public sealed class BenchmarkHarnessTests
{
    private const double Budget = 300;
    private const int Iterations = 10;

    private sealed class FakeClock
    {
        public double Now { get; private set; }

        public double Read() => Now;

        // Each unit of work takes as long as the clock's slowdown at that moment says.
        public int Work(int units, Func<double, double> millisecondsPerUnitAt)
        {
            Now += units * millisecondsPerUnitAt(Now);
            return units;
        }
    }

    private static double Steady(double now) => 1;

    // The machine runs at half speed after 300 ms, as in a budget that lands on another core or clock.
    private static double SlowsAfterOneBudget(double now) => now < Budget ? 1 : 2;

    [Fact]
    public void TwiceTheWorkReadsAsTwiceTheTime()
    {
        var clock = new FakeClock();
        HarnessCheck check = new BenchmarkHarness(clock.Read).Check(units => clock.Work(units, Steady), Iterations, Budget);
        Assert.Equal(2.0, check.ScalingRatio);
        Assert.True(check.Passed);
    }

    [Fact]
    public void TheMedianOfThreeDoubleRunsInFourIsADoubleRun()
    {
        var clock = new FakeClock();
        HarnessCheck check = new BenchmarkHarness(clock.Read).Check(units => clock.Work(units, Steady), Iterations, Budget);
        Assert.Equal(2.0, check.MedianRatio);
    }

    [Fact]
    public void ALuckyFastRunMovesNeitherRatio()
    {
        var clock = new FakeClock();
        int call = 0;
        HarnessCheck check = new BenchmarkHarness(clock.Read).Check(
            units => call++ % 5 == 4 ? clock.Work(1, Steady) : clock.Work(units, Steady), Iterations, Budget);
        Assert.Equal(2.0, check.ScalingRatio);
        Assert.Equal(2.0, check.MedianRatio);
    }

    [Fact]
    public void TheMixIsASingleRunOneCallInFour()
    {
        var clock = new FakeClock();
        var units = new List<int>();
        new BenchmarkHarness(clock.Read).Check(count => { units.Add(count); return clock.Work(count, Steady); }, Iterations, Budget);
        const int scalingPairs = BenchmarkHarness.WarmupRuns + (int)(Budget / (3 * Iterations));
        var mixed = units.Skip(2 * scalingPairs).Where((_, index) => index % 2 == 1).ToList();
        Assert.NotEmpty(mixed);
        Assert.All(mixed.Select((count, index) => (count, index)),
            call => Assert.Equal(call.index % 4 == 0 ? Iterations : 2 * Iterations, call.count));
    }

    [Fact]
    public void WorkThatReadsAsThreeTimesFailsTheCheck()
    {
        var clock = new FakeClock();
        HarnessCheck check = new BenchmarkHarness(clock.Read).Check(
            units => clock.Work(units == Iterations ? units : 3 * Iterations, Steady), Iterations, Budget);
        Assert.Equal(3.0, check.ScalingRatio);
        Assert.False(check.Scales);
        Assert.False(check.Passed);
    }

    [Fact]
    public void InterleavedRunsKeepTheRatioWhenTheMachineSlowsDown()
    {
        var clock = new FakeClock();
        var harness = new BenchmarkHarness(clock.Read);
        Interleaved interleaved = harness.MeasureInterleaved(
            () => clock.Work(Iterations, SlowsAfterOneBudget), () => clock.Work(2 * Iterations, SlowsAfterOneBudget), Budget);
        Assert.Equal(2.0, interleaved.MedianPairRatio);
    }

    // A few pairs run slow on the first side only, which tips the first median slow.
    [Fact]
    public void ASlowStretchOverOneSideOfAFewPairsLeavesThePairRatio()
    {
        const int cycle = 20;
        var clock = new FakeClock();
        int call = 0;
        double SlowStretch(bool firstOfPair)
        {
            int pair = call++ / 2 % cycle;
            return pair < 9 || (pair < 11 && firstOfPair) ? 3 : 1;
        }
        Interleaved interleaved = new BenchmarkHarness(clock.Read).MeasureInterleaved(
            () => clock.Work(Iterations, _ => SlowStretch(true)), () => clock.Work(2 * Iterations, _ => SlowStretch(false)), 20 * Budget);
        Assert.False(HarnessCheck.Accepts(interleaved.Second.Median / interleaved.First.Median));
        Assert.Equal(2.0, interleaved.MedianPairRatio);
    }

    [Fact]
    public void BackToBackBudgetsReadTheSlowdownAsWork()
    {
        var clock = new FakeClock();
        var harness = new BenchmarkHarness(clock.Read);
        Timing single = harness.Measure(() => clock.Work(Iterations, SlowsAfterOneBudget), Budget).Timing;
        Timing twice = harness.Measure(() => clock.Work(2 * Iterations, SlowsAfterOneBudget), Budget).Timing;
        Assert.Equal(4.0, twice.Median / single.Median);
        Assert.False(HarnessCheck.Accepts(twice.Median / single.Median));
    }

    [Fact]
    public void RunsLongerThanTheBudgetStillTakeTheMinimumAfterTheWarmups()
    {
        var clock = new FakeClock();
        int calls = 0;
        Measurement measurement = new BenchmarkHarness(clock.Read).Measure(
            () => { calls++; return clock.Work(1, _ => 2 * Budget); }, Budget);
        Assert.Equal(BenchmarkHarness.MinimumRuns, measurement.Timing.Runs);
        Assert.Equal(BenchmarkHarness.WarmupRuns + BenchmarkHarness.MinimumRuns, calls);
    }

    [Fact]
    public void ShortRunsFillTheBudget()
    {
        var clock = new FakeClock();
        Measurement measurement = new BenchmarkHarness(clock.Read).Measure(() => clock.Work(1, Steady), Budget);
        Assert.Equal((int)Budget, measurement.Timing.Runs);
    }

    [Fact]
    public void InterleavedRunsAlternateFirstAndSecond()
    {
        var clock = new FakeClock();
        var order = new List<char>();
        new BenchmarkHarness(clock.Read).MeasureInterleaved(
            () => { order.Add('a'); return clock.Work(1, Steady); }, () => { order.Add('b'); return clock.Work(1, Steady); }, 20);
        Assert.Equal(string.Concat(Enumerable.Repeat("ab", order.Count / 2)), new string(order.ToArray()));
        Assert.Equal(2 * (BenchmarkHarness.WarmupRuns + 10), order.Count);
    }

    [Fact]
    public void SummarizeReadsTheMedianFastestAndNinetiethPercentile()
    {
        double[] samples = [9, 1, 8, 2, 7, 3, 6, 4, 5, 10, 20, 11, 19, 12, 18, 13, 17, 14, 16, 15];
        Assert.Equal(new Timing(11, 1, 19, 20), BenchmarkHarness.Summarize(samples));
    }

    [Theory]
    [InlineData(1.6, true)]
    [InlineData(2.4, true)]
    [InlineData(1.59, false)]
    [InlineData(2.41, false)]
    public void TheRatioRuleAcceptsOnePointSixToTwoPointFourInclusive(double ratio, bool accepted)
    {
        Assert.Equal(accepted, HarnessCheck.Accepts(ratio));
    }
}
