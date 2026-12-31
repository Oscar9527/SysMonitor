using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class MonitorServiceTests
{
    [Fact]
    public void NetworkCounter_FailedPollOrResetDoesNotCauseMultiIntervalSpike()
    {
        var baseline = new MonitorService.NetworkByteBaseline();
        Assert.Equal((0UL, 0UL), baseline.Observe(100, 50));
        Assert.Equal((60UL, 10UL), baseline.Observe(160, 60));
        baseline = default;
        Assert.False(baseline.Valid);
        Assert.Equal((0UL, 0UL), baseline.Observe(90000, 5000));
        Assert.Equal((20UL, 5UL), baseline.Observe(90020, 5005));
        Assert.Equal((0UL, 4UL), baseline.Observe(4, 5009));
    }

    [Fact]
    public async Task PendingSensor_DoesNotForce150msSampling_AndIntervalChangesRecomputeDeadline()
    {
        using var release = new ManualResetEventSlim();
        using var reader = new CpuTemperatureReader(
            _ => new LibreHardwareMonitor.Hardware.Computer(),
            _ => release.Wait(TimeSpan.FromSeconds(10)), allowElevatedHelper: false);
        var coordinator = new GpuTelemetryCoordinator(new RecordingGpuProvider(), new RecordingGpuProvider());
        await using var service = new MonitorService(
            MonitorOptions.GameSafe with { SamplingInterval = TimeSpan.FromSeconds(5) }, coordinator, reader);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SnapshotUpdated += (_, snapshot) =>
        {
            if (snapshot.Sequence == 1) first.TrySetResult();
            if (snapshot.Sequence == 2) second.TrySetResult();
        };

        try
        {
            await service.StartAsync();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(450);
            Assert.False(second.Task.IsCompleted);
            service.SetSamplingInterval(TimeSpan.FromMilliseconds(500));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await service.StopAsync();
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => !reader.OpenInProgress, TimeSpan.FromSeconds(2)));
        }
    }

    [Fact]
    public async Task StartAsync_WhenGpuStartupFails_CleansUpAndAllowsRetry()
    {
        var nvidia = new RecordingGpuProvider();
        var libreHardwareMonitor = new RecordingGpuProvider(
            new InvalidOperationException("GPU startup failed."));
        var coordinator = new GpuTelemetryCoordinator(nvidia, libreHardwareMonitor);
        await using var service = new MonitorService(
            new MonitorOptions(EnableLibreHardwareMonitor: false, EnableCpuTemperatureReader: false),
            coordinator,
            cpuTemperatureReader: null);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.StartAsync());
        Assert.Equal("GPU startup failed.", exception.Message);
        Assert.Equal(1, nvidia.StartCount);
        Assert.Equal(1, nvidia.StopCount);

        await service.StartAsync();
        Assert.Equal(2, nvidia.StartCount);
        Assert.Equal(2, libreHardwareMonitor.StartCount);

        await service.StopAsync();
        Assert.Equal(2, nvidia.StopCount);
        Assert.Equal(1, libreHardwareMonitor.StopCount);
    }

    private sealed class RecordingGpuProvider : IGpuTelemetryProvider
    {
        private readonly Exception? _firstStartException;

        internal RecordingGpuProvider(Exception? firstStartException = null) =>
            _firstStartException = firstStartException;

        internal int StartCount { get; private set; }
        internal int StopCount { get; private set; }
        public GpuProviderCycle? LatestCycle => null;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            if (StartCount == 1 && _firstStartException is not null)
            {
                throw _firstStartException;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
