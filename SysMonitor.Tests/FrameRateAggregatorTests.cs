using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class FrameRateAggregatorTests
{
    [Fact]
    public void ComputesOneSecondPerSwapchainIntervals()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        Assert.True(aggregator.Add(Frame(1, 1.000, 10), now));
        Assert.True(aggregator.Add(Frame(1, 1.010, 10), now + TimeSpan.FromMilliseconds(10)));
        Assert.True(aggregator.Add(Frame(1, 1.020, 20), now + TimeSpan.FromMilliseconds(20)));

        Assert.Equal(75d, aggregator.Read(now + TimeSpan.FromMilliseconds(20))!.Value, 6);
    }

    [Fact]
    public void RejectsNonMonotonicTimePerSwapchain()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        Assert.True(aggregator.Add(Frame(1, 2, 16), now));
        Assert.False(aggregator.Add(Frame(1, 2, 16), now + TimeSpan.FromMilliseconds(1)));
        Assert.True(aggregator.Add(Frame(2, 1, 16), now + TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public void ChallengerNeedsTwoUpdatedWindowsAtLeastTwentyFivePercentFaster()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        AddPair(aggregator, 1, 1, 20, now);
        Assert.Equal(50d, aggregator.Read(now + TimeSpan.FromMilliseconds(20))!.Value, 6);

        AddPair(aggregator, 2, 1, 10, now + TimeSpan.FromMilliseconds(30));
        Assert.Equal(50d, aggregator.Read(now + TimeSpan.FromMilliseconds(50))!.Value, 6);
        Assert.Equal(50d, aggregator.Read(now + TimeSpan.FromMilliseconds(60))!.Value, 6);

        Assert.True(aggregator.Add(Frame(2, 1.02, 10), now + TimeSpan.FromMilliseconds(70)));
        Assert.Equal(100d, aggregator.Read(now + TimeSpan.FromMilliseconds(70))!.Value, 6);
    }

    [Fact]
    public void StaleCurrentSwitchesAndGlobalReceiveStaleClearsFps()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        AddPair(aggregator, 1, 1, 10, now);
        Assert.Equal(100d, aggregator.Read(now + TimeSpan.FromMilliseconds(20))!.Value, 6);

        AddPair(aggregator, 2, 2, 20, now + TimeSpan.FromSeconds(1.6));
        Assert.Equal(50d, aggregator.Read(now + TimeSpan.FromSeconds(1.62))!.Value, 6);
        Assert.Null(aggregator.Read(now + TimeSpan.FromSeconds(3.7)));
    }

    [Fact]
    public void CurrentChainFpsIsRetainedUntilGlobalTwoSecondStaleBoundary()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        AddPair(aggregator, 1, 1, 16, now);

        Assert.NotNull(aggregator.Read(now + TimeSpan.FromSeconds(1.9)));
        Assert.Null(aggregator.Read(now + TimeSpan.FromSeconds(2.1)));
    }

    [Fact]
    public void ZeroIntervalsDoNotKeepThePreviousFpsFresh()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        AddPair(aggregator, 1, 1, 16, now);
        Assert.Equal(62.5d, aggregator.Read(now + TimeSpan.FromMilliseconds(16)));

        // Fresh transport activity alone must not refresh the measurement.
        Assert.True(aggregator.Add(Frame(1, 1.030, 0), now + TimeSpan.FromSeconds(1)));
        Assert.True(aggregator.Add(Frame(1, 1.040, 0), now + TimeSpan.FromSeconds(2.1)));
        Assert.Null(aggregator.Read(now + TimeSpan.FromSeconds(2.1)));
    }

    [Fact]
    public void DenseFrameStreamKeepsOnlyBoundedIntervalsPerChain()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        for (int i = 0; i < 50_000; i++)
        {
            Assert.True(aggregator.Add(Frame(1, i / 100_000d, 0.01), now));
        }

        Assert.Equal(4096, aggregator.BufferedIntervalCount);
        Assert.Equal(100_000d, aggregator.Read(now)!.Value, 5);
    }

    [Fact]
    public void PrunesStaleChainsAndBoundsUniqueSwapchains()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;

        for (ulong address = 1; address <= 1024; address++)
        {
            Assert.True(aggregator.Add(Frame(address, address, 16), now));
        }

        Assert.Equal(256, aggregator.ChainCount);
        Assert.Null(aggregator.Read(now + TimeSpan.FromSeconds(2.1)));
        Assert.Equal(0, aggregator.ChainCount);
    }

    [Fact]
    public void PreservesActiveSelectionWhileEvictingUnselectedChains()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;
        AddPair(aggregator, 1, 1, 16, now);
        Assert.Equal(62.5d, aggregator.Read(now + TimeSpan.FromMilliseconds(16))!.Value, 6);

        for (ulong address = 2; address <= 257; address++)
        {
            Assert.True(aggregator.Add(Frame(address, address, 16), now + TimeSpan.FromMilliseconds(20)));
        }

        Assert.Equal(256, aggregator.ChainCount);
        Assert.Equal(62.5d, aggregator.Read(now + TimeSpan.FromMilliseconds(20))!.Value, 6);
    }

    [Fact]
    public void NeverEvictsJustAddedChainWhenTheCapIsReached()
    {
        var aggregator = new FrameRateAggregator();
        TimeSpan now = TimeSpan.Zero;

        // The first chain is pruned before the burst, leaving no selected chain
        // to bias the eviction order.
        AddPair(aggregator, 1, 1, 16, now);
        TimeSpan burst = now + TimeSpan.FromSeconds(2.1);
        for (ulong address = 2; address <= 258; address++)
        {
            Assert.True(aggregator.Add(Frame(address, address, 16), burst));
        }

        Assert.Equal(256, aggregator.ChainCount);
        Assert.True(aggregator.Add(Frame(258, 258.016, 16), burst + TimeSpan.FromMilliseconds(1)));
        Assert.Equal(62.5d, aggregator.Read(burst + TimeSpan.FromMilliseconds(1))!.Value, 6);
    }

    private static void AddPair(
        FrameRateAggregator aggregator,
        ulong chain,
        double start,
        double milliseconds,
        TimeSpan receivedAt)
    {
        Assert.True(aggregator.Add(Frame(chain, start, milliseconds), receivedAt));
        Assert.True(aggregator.Add(
            Frame(chain, start + milliseconds / 1000d, milliseconds),
            receivedAt + TimeSpan.FromMilliseconds(milliseconds)));
    }

    private static PresentMonFrame Frame(
        ulong swapChain,
        double timeInSeconds,
        double milliseconds) =>
        new(42, swapChain, timeInSeconds, milliseconds, "Game.exe");
}
