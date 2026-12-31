using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class CpuTemperatureReaderTests
{
    [Theory]
    [InlineData(HardwareType.Motherboard, "System")]
    [InlineData(HardwareType.SuperIO, "Temperature #1")]
    [InlineData(HardwareType.SuperIO, "PCH")]
    [InlineData(HardwareType.SuperIO, "VRM")]
    [InlineData(HardwareType.SuperIO, "Ambient Max")]
    [InlineData(HardwareType.SuperIO, "CPU VRM")]
    [InlineData(HardwareType.Motherboard, "GPU Core")]
    [InlineData(HardwareType.Motherboard, "GPU Die")]
    [InlineData(HardwareType.Cpu, "Core #1 Distance to TjMax")]
    public void NonCpuMotherboardTemperaturesRemainUnknown(HardwareType hardwareType, string name)
    {
        Assert.Null(CpuTemperatureReader.GetTemperatureSensorPriority(hardwareType, name));
    }

    [Theory]
    [InlineData("CPU")]
    [InlineData("CPU Package")]
    [InlineData("Core #1")]
    [InlineData("Tctl/Tdie")]
    public void ExplicitCpuMotherboardSensorsRemainAvailableAsFallback(string name)
    {
        int primary = CpuTemperatureReader.GetTemperatureSensorPriority(HardwareType.Cpu, name)!.Value;
        int fallback = CpuTemperatureReader.GetTemperatureSensorPriority(HardwareType.SuperIO, name)!.Value;
        Assert.True(fallback > primary);
    }

    [Theory]
    [InlineData("CPU Package", 0)]
    [InlineData("CPU PPT", 1)]
    [InlineData("CPU Cores", 2)]
    [InlineData("CPU Graphics", null)]
    [InlineData("DRAM", null)]
    [InlineData("GPU Total", null)]
    [InlineData("CPU Package Power Limit", null)]
    [InlineData("CPU Uncore", null)]
    [InlineData("Unknown", null)]
    public void OnlyCpuPowerReadingsAreCandidates(string name, int? priority) =>
        Assert.Equal(priority, CpuTemperatureReader.GetCpuPowerPriority(name));

    [Fact]
    public void Start_WhenHardwareOpenBlocks_ReturnsImmediatelyAndDoesNotBlockRead()
    {
        using var openEntered = new ManualResetEventSlim();
        using var releaseOpen = new ManualResetEventSlim();
        using var reader = new CpuTemperatureReader(
            _ => new Computer(),
            _ =>
            {
                openEntered.Set();
                releaseOpen.Wait();
            });

        var stopwatch = Stopwatch.StartNew();
        reader.Start();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.True(openEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(reader.OpenInProgress);

        stopwatch.Restart();
        for (int index = 0; index < 20; index++)
        {
            Assert.Null(reader.Read());
        }

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.False(reader.MotherboardFallbackAttempted);

        releaseOpen.Set();
        Assert.True(SpinWait.SpinUntil(() => reader.HasOpenComputer, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Dispose_WhileHardwareOpenBlocks_DiscardsLateOpenResult()
    {
        using var openEntered = new ManualResetEventSlim();
        using var releaseOpen = new ManualResetEventSlim();
        var reader = new CpuTemperatureReader(
            _ => new Computer(),
            _ =>
            {
                openEntered.Set();
                releaseOpen.Wait();
            });

        reader.Start();
        Assert.True(openEntered.Wait(TimeSpan.FromSeconds(2)));

        var stopwatch = Stopwatch.StartNew();
        reader.Dispose();
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500));

        releaseOpen.Set();
        Assert.True(SpinWait.SpinUntil(() => !reader.OpenInProgress, TimeSpan.FromSeconds(2)));
        Assert.False(reader.HasOpenComputer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestartOrRetry_DoesNotOverlapHardwareSessionsOrAcceptStaleResult(bool retry)
    {
        using var firstOpenEntered = new ManualResetEventSlim();
        using var releaseFirstOpen = new ManualResetEventSlim();
        int openCount = 0;
        int activeOpens = 0;
        int maximumConcurrentOpens = 0;
        using var reader = new CpuTemperatureReader(
            _ => new Computer(),
            _ =>
            {
                int currentOpen = Interlocked.Increment(ref openCount);
                int concurrent = Interlocked.Increment(ref activeOpens);
                InterlockedExtensions.Max(ref maximumConcurrentOpens, concurrent);
                try
                {
                    if (currentOpen == 1)
                    {
                        firstOpenEntered.Set();
                        releaseFirstOpen.Wait();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeOpens);
                }
            });

        reader.Start();
        Assert.True(firstOpenEntered.Wait(TimeSpan.FromSeconds(2)));
        if (retry)
        {
            reader.RetryNow();
            reader.RetryNow();
        }
        else
        {
            reader.Stop();
            reader.Start();
        }

        Thread.Sleep(100);
        Assert.Equal(1, Volatile.Read(ref openCount));
        Assert.False(reader.HasOpenComputer);

        releaseFirstOpen.Set();
        Assert.True(SpinWait.SpinUntil(() => reader.HasOpenComputer, TimeSpan.FromSeconds(2)));
        Assert.Equal(2, Volatile.Read(ref openCount));
        Assert.Equal(1, Volatile.Read(ref maximumConcurrentOpens));
    }

    [Fact]
    public void OpenFailureWhenPawnIoMissing_ReportsPawnIoMissingAndRetryingRecovers()
    {
        bool pawnIoInstalled = false;
        int openCount = 0;
        using var missing = new ManualResetEventSlim();
        using var reader = new CpuTemperatureReader(
            _ => new Computer(),
            _ =>
            {
                Interlocked.Increment(ref openCount);
                if (!pawnIoInstalled) throw new UnauthorizedAccessException("Driver missing");
            },
            allowElevatedHelper: false,
            isPawnIoInstalled: () => pawnIoInstalled);
        reader.AvailabilityChanged += (_, availability) =>
        {
            if (availability == CpuTemperatureAvailability.PawnIoMissing) missing.Set();
        };

        reader.Start();
        Assert.True(SpinWait.SpinUntil(
            () => reader.Availability == CpuTemperatureAvailability.PawnIoMissing && !reader.OpenInProgress,
            TimeSpan.FromSeconds(2)));
        Assert.False(reader.HelperLaunchInProgress);
        Assert.True(missing.Wait(TimeSpan.FromSeconds(2)));

        int countBeforeRetry = Volatile.Read(ref openCount);
        pawnIoInstalled = true;
        reader.RetryNow();
        Assert.True(SpinWait.SpinUntil(
            () => Volatile.Read(ref openCount) > countBeforeRetry && !reader.OpenInProgress,
            TimeSpan.FromSeconds(2)));
        Assert.True(reader.HasOpenComputer);
        Assert.False(reader.MotherboardFallbackAttempted);
    }

    private static class InterlockedExtensions
    {
        internal static void Max(ref int target, int value)
        {
            int current = Volatile.Read(ref target);
            while (current < value)
            {
                int observed = Interlocked.CompareExchange(ref target, value, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }
}
