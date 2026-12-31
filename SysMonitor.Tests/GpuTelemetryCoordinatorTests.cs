using System.Diagnostics;
using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class GpuTelemetryCoordinatorTests
{
    [Fact]
    public void FreshNvidiaSmiCycleSuppressesUnidentifiableLhmNvidiaAdapter()
    {
        long now = 100 * Stopwatch.Frequency;
        var smi = new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, now, Sample("smi", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 10)));
        var lhm = new FakeProvider(Cycle(
            GpuTelemetrySource.LibreHardwareMonitor,
            now,
            Sample("lhm-nv", GpuVendor.Nvidia, GpuTelemetrySource.LibreHardwareMonitor, 99),
            Sample("lhm-amd", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, 20)));
        var coordinator = new GpuTelemetryCoordinator(smi, lhm);

        Assert.Equal("lhm-amd", coordinator.Read(now)!.Name);
    }

    [Fact]
    public void SameModelNameWithoutComparableIdentityNeverMerges()
    {
        long now = 100 * Stopwatch.Frequency;
        GpuProviderSample smiSample = Sample("same", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 10) with
        {
            TemperatureCelsius = null,
        };
        GpuProviderSample lhmSample = Sample("same", GpuVendor.Nvidia, GpuTelemetrySource.LibreHardwareMonitor, 99) with
        {
            TemperatureCelsius = 77,
        };
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, now, smiSample)),
            new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, now, lhmSample)));

        var result = coordinator.Read(now);
        Assert.Equal(10, result!.UsagePercent);
        Assert.Null(result.TemperatureCelsius);
    }

    [Fact]
    public void ExactPciIdentityCanFillOnlyMissingMetrics()
    {
        long now = 100 * Stopwatch.Frequency;
        GpuProviderSample smiSample = Sample("smi", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 10) with
        {
            PciBusId = "00000000:01:00.0",
            TemperatureCelsius = null,
        };
        GpuProviderSample lhmSample = Sample("lhm", GpuVendor.Nvidia, GpuTelemetrySource.LibreHardwareMonitor, 99) with
        {
            PciBusId = "00000000:01:00.0",
            TemperatureCelsius = 72,
        };
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, now, smiSample)),
            new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, now, lhmSample)));

        var result = coordinator.Read(now);
        Assert.Equal(10, result!.UsagePercent);
        Assert.Equal(72, result.TemperatureCelsius);
    }

    [Fact]
    public void StaleSmiAllowsLhmNvidiaAndOutOfOrderCycleIsRejected()
    {
        long original = 100 * Stopwatch.Frequency;
        var smi = new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, original, Sample("smi", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 80)));
        var lhm = new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, original + 3 * Stopwatch.Frequency, Sample("lhm", GpuVendor.Nvidia, GpuTelemetrySource.LibreHardwareMonitor, 25)));
        var coordinator = new GpuTelemetryCoordinator(smi, lhm);

        Assert.Equal("smi", coordinator.Read(original)!.Name);
        smi.Latest = Cycle(GpuTelemetrySource.NvidiaSmi, original - 1, Sample("older", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 99));
        long later = original + 3 * Stopwatch.Frequency;
        Assert.Equal("lhm", coordinator.Read(later)!.Name);
    }

    [Fact]
    public void ChallengerNeedsTwoConsecutiveDisplayTicks()
    {
        long now = 100 * Stopwatch.Frequency;
        var lhm = new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, now, Sample("A", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, 60)));
        var coordinator = new GpuTelemetryCoordinator(new FakeProvider(null), lhm);
        Assert.Equal("A", coordinator.Read(now)!.Name);

        lhm.Latest = Cycle(
            GpuTelemetrySource.LibreHardwareMonitor,
            now + 1,
            Sample("A", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, 60),
            Sample("B", GpuVendor.Intel, GpuTelemetrySource.LibreHardwareMonitor, 70));
        Assert.Equal("A", coordinator.Read(now + 1)!.Name);
        Assert.Equal("B", coordinator.Read(now + 2)!.Name);
    }

    [Fact]
    public void NoUsageRetainsCurrentFreshAdapter()
    {
        long now = 100 * Stopwatch.Frequency;
        var lhm = new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, now, Sample("B", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, 50)));
        var coordinator = new GpuTelemetryCoordinator(new FakeProvider(null), lhm);
        Assert.Equal("B", coordinator.Read(now)!.Name);

        lhm.Latest = Cycle(
            GpuTelemetrySource.LibreHardwareMonitor,
            now + 1,
            Sample("A", GpuVendor.Intel, GpuTelemetrySource.LibreHardwareMonitor, null),
            Sample("B", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, null));
        var retained = coordinator.Read(now + 1);
        Assert.Equal("B", retained!.Name);
        Assert.Null(retained.UsagePercent);
    }

    [Fact]
    public async Task LifecycleIsAwaitedAndIdempotent()
    {
        var smi = new FakeProvider(null);
        var lhm = new FakeProvider(null);
        var coordinator = new GpuTelemetryCoordinator(smi, lhm);

        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StopAsync();
        await coordinator.StopAsync();
        await coordinator.DisposeAsync();
        await coordinator.DisposeAsync();

        Assert.Equal(1, smi.StartCount);
        Assert.Equal(1, lhm.StartCount);
        Assert.Equal(1, smi.StopCount);
        Assert.Equal(1, lhm.StopCount);
        Assert.Equal(1, smi.DisposeCount);
        Assert.Equal(1, lhm.DisposeCount);
    }

    [Fact]
    public void SelectedFrequencyMetricsArePlumbedToSnapshot()
    {
        long now = 100 * Stopwatch.Frequency;
        GpuProviderSample sample = Sample(
            "frequency",
            GpuVendor.Nvidia,
            GpuTelemetrySource.NvidiaSmi,
            50) with
        {
            CoreClockMhz = 2100,
            MemoryClockMhz = 9500,
        };
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, now, sample)),
            new FakeProvider(null));

        var result = coordinator.Read(now);
        Assert.Equal(2100, result!.CoreClockMhz);
        Assert.Equal(9500, result.MemoryClockMhz);
    }

    [Fact]
    public async Task SafeModeConstructorUsesInertCompatibilityProvider()
    {
        await using var coordinator = new GpuTelemetryCoordinator(enableLibreHardwareMonitor: false);
        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StopAsync();
    }

    [Fact]
    public void AmdAdlxOwnsAmdAndMergesWddmVramWhenPnpMatches()
    {
        long now = 100 * Stopwatch.Frequency;
        const string hwPrefix = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8";
        var adlxSample = Sample("adlx-amd", GpuVendor.Amd, GpuTelemetrySource.AmdAdlx, 55) with
        {
            HardwareId = hwPrefix,
            TemperatureCelsius = 68,
            DedicatedMemoryUsedBytes = null,
            DedicatedMemoryTotalBytes = null,
            PowerWatts = 210,
        };
        var wddmSample = Sample("wddm-amd", GpuVendor.Amd, GpuTelemetrySource.WindowsWddm, 40) with
        {
            HardwareId = hwPrefix,
            TemperatureCelsius = null,
            DedicatedMemoryUsedBytes = 4L * 1024 * 1024 * 1024,
            DedicatedMemoryTotalBytes = 16L * 1024 * 1024 * 1024,
        };

        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(null),
            new FakeProvider(Cycle(GpuTelemetrySource.AmdAdlx, now, adlxSample)),
            new FakeProvider(Cycle(GpuTelemetrySource.WindowsWddm, now, wddmSample)),
            new FakeProvider(null));

        var snapshot = coordinator.Read(now);
        Assert.NotNull(snapshot);
        Assert.Equal("adlx-amd", snapshot.Name);
        Assert.Equal(55, snapshot.UsagePercent);
        Assert.Equal(68, snapshot.TemperatureCelsius);
        Assert.Equal(210, snapshot.PowerWatts);
        Assert.Equal(4L * 1024 * 1024 * 1024, snapshot.MemoryUsedBytes);
        Assert.Equal(16L * 1024 * 1024 * 1024, snapshot.MemoryTotalBytes);
    }

    [Fact]
    public void HybridLaptop_NvidiaSmiOwnsNvidiaWhileWddmProvidesAmdApu()
    {
        long now = 100 * Stopwatch.Frequency;
        var smiSample = Sample("RTX 3060", GpuVendor.Nvidia, GpuTelemetrySource.NvidiaSmi, 10);
        var wddmNvidia = Sample("WDDM RTX 3060", GpuVendor.Nvidia, GpuTelemetrySource.WindowsWddm, 95);
        var wddmAmd = Sample("AMD Radeon(TM) Graphics", GpuVendor.Amd, GpuTelemetrySource.WindowsWddm, 45);

        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(Cycle(GpuTelemetrySource.NvidiaSmi, now, smiSample)),
            new FakeProvider(null),
            new FakeProvider(Cycle(GpuTelemetrySource.WindowsWddm, now, wddmNvidia, wddmAmd)),
            new FakeProvider(null));

        var snapshot = coordinator.Read(now);
        Assert.NotNull(snapshot);
        Assert.Equal("AMD Radeon(TM) Graphics", snapshot.Name);
        Assert.Equal(45, snapshot.UsagePercent);
    }

    [Fact]
    public void ActiveWddmAmdAdapterIsNotMaskedByAnotherAmdModelInAdlx()
    {
        long now = 100 * Stopwatch.Frequency;
        var adlx = Sample("AMD iGPU", GpuVendor.Amd, GpuTelemetrySource.AmdAdlx, 5) with
        {
            HardwareId = @"PCI\VEN_1002&DEV_1638&SUBSYS_12341002&REV_C5",
        };
        var wddm = Sample("AMD dGPU", GpuVendor.Amd, GpuTelemetrySource.WindowsWddm, 82) with
        {
            HardwareId = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8",
        };
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(null),
            new FakeProvider(Cycle(GpuTelemetrySource.AmdAdlx, now, adlx)),
            new FakeProvider(Cycle(GpuTelemetrySource.WindowsWddm, now, wddm)),
            new FakeProvider(null));

        Assert.Equal("AMD dGPU", coordinator.Read(now)!.Name);
    }

    [Fact]
    public void MatchingPciModelCannotOverrideConflictingPnpInstances()
    {
        long now = 100 * Stopwatch.Frequency;
        const string model = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8";
        var adlx = Sample("ADLX first card", GpuVendor.Amd, GpuTelemetrySource.AmdAdlx, 75) with
        {
            HardwareId = model,
            PnpDeviceId = model + @"\6&1234567&0&00000008",
            TemperatureCelsius = null,
        };
        var other = Sample("LHM second card", GpuVendor.Amd, GpuTelemetrySource.LibreHardwareMonitor, 66) with
        {
            HardwareId = model,
            PnpDeviceId = model + @"\6&2345678&0&00000009",
            TemperatureCelsius = 89,
        };
        var lhm = new FakeProvider(Cycle(GpuTelemetrySource.LibreHardwareMonitor, now, other));
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(null),
            new FakeProvider(Cycle(GpuTelemetrySource.AmdAdlx, now, adlx)),
            new FakeProvider(null), lhm);

        var snapshot = coordinator.Read(now)!;
        Assert.Equal("ADLX first card", snapshot.Name);
        Assert.Null(snapshot.TemperatureCelsius);

        lhm.Latest = Cycle(GpuTelemetrySource.LibreHardwareMonitor, now + 1, other with { UsagePercent = 93 });
        Assert.Equal("ADLX first card", coordinator.Read(now + 1)!.Name);
        Assert.Equal("LHM second card", coordinator.Read(now + 2)!.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1d)]
    public void AmbiguousSameModelWddmUsageIsShownWithoutBorrowingAdlxTemperature(double? adlxUsage)
    {
        long now = 100 * Stopwatch.Frequency;
        const string model = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8";
        var adlx = Sample("ADLX card", GpuVendor.Amd, GpuTelemetrySource.AmdAdlx, adlxUsage) with
        {
            HardwareId = model,
        };
        var usedCard = Sample("WDDM measured card", GpuVendor.Amd, GpuTelemetrySource.WindowsWddm, 63) with
        {
            HardwareId = model,
            TemperatureCelsius = null,
        };
        var otherCard = usedCard with { StableId = "other", Name = "WDDM other card", UsagePercent = null };
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(null),
            new FakeProvider(Cycle(GpuTelemetrySource.AmdAdlx, now, adlx)),
            new FakeProvider(Cycle(GpuTelemetrySource.WindowsWddm, now, usedCard, otherCard)),
            new FakeProvider(null));

        var snapshot = coordinator.Read(now)!;
        Assert.Equal("WDDM measured card", snapshot.Name);
        Assert.Equal(63, snapshot.UsagePercent);
        Assert.Null(snapshot.TemperatureCelsius);
    }

    [Fact]
    public void PartialAdlxSampleUsesValidWddmMetricsOnlyForMatchingAdapter()
    {
        long now = 100 * Stopwatch.Frequency;
        const string model = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8";
        var adlx = Sample("ADLX card", GpuVendor.Amd, GpuTelemetrySource.AmdAdlx, double.NaN) with
        {
            HardwareId = model,
            DedicatedMemoryUsedBytes = -1,
        };
        var wddm = Sample("WDDM card", GpuVendor.Amd, GpuTelemetrySource.WindowsWddm, 34) with
        {
            HardwareId = model,
            DedicatedMemoryUsedBytes = 2048,
        };
        var adlxProvider = new FakeProvider(Cycle(GpuTelemetrySource.AmdAdlx, now, adlx));
        var coordinator = new GpuTelemetryCoordinator(
            new FakeProvider(null), adlxProvider,
            new FakeProvider(Cycle(GpuTelemetrySource.WindowsWddm, now, wddm)),
            new FakeProvider(null));

        var snapshot = coordinator.Read(now)!;
        Assert.Equal("ADLX card", snapshot.Name);
        Assert.Equal(34, snapshot.UsagePercent);
        Assert.Equal(2048, snapshot.MemoryUsedBytes);

        adlxProvider.Latest = Cycle(GpuTelemetrySource.AmdAdlx, now + 1);
        Assert.Equal("WDDM card", coordinator.Read(now + 1)!.Name);
    }

    private static GpuProviderCycle Cycle(
        GpuTelemetrySource source,
        long timestamp,
        params GpuProviderSample[] samples) =>
        new(source, DateTimeOffset.UtcNow, timestamp, samples);

    private static GpuProviderSample Sample(
        string id,
        GpuVendor vendor,
        GpuTelemetrySource source,
        double? usage) =>
        new(
            id,
            0,
            id,
            vendor,
            source,
            null,
            null,
            null,
            null,
            usage,
            60,
            100,
            1000,
            DateTimeOffset.UtcNow,
            0);

    private sealed class FakeProvider : IGpuTelemetryProvider
    {
        internal FakeProvider(GpuProviderCycle? latest) => Latest = latest;

        internal GpuProviderCycle? Latest { get; set; }
        internal int StartCount { get; private set; }
        internal int StopCount { get; private set; }
        internal int DisposeCount { get; private set; }
        public GpuProviderCycle? LatestCycle => Latest;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
