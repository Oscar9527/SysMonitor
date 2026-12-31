using SysMonitor.Models;
using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class AdaptiveFrameRateProviderTests
{
    [Fact]
    public async Task ExistingRtssSampleDoesNotStartPresentMonFallback()
    {
        var rtss = new FakeRtssSource
        {
            Result = SharedMemoryValue.Present(59.9, "RTSS rolling FPS")
        };
        var fallback = new FakeFrameRateProvider();
        await using var provider = new AdaptiveFrameRateProvider(rtss, fallback);

        await provider.StartAsync(456);
        await WaitUntilAsync(
            () => provider.Latest.Source == FrameRateSource.RtssSharedMemory,
            TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(1250));

        Assert.Equal(59.9, provider.Latest.PresentFps);
        Assert.Equal(0, fallback.StartCount);
    }

    [Fact]
    public async Task ZeroFpsIsAValidRtssSample()
    {
        var rtss = new FakeRtssSource
        {
            Result = SharedMemoryValue.Present(0, "RTSS reports no presents")
        };
        await using var provider = new AdaptiveFrameRateProvider(rtss, new FakeFrameRateProvider());

        await provider.StartAsync(456);
        await WaitUntilAsync(
            () => provider.Latest.Source == FrameRateSource.RtssSharedMemory,
            TimeSpan.FromSeconds(2));

        Assert.Equal(FrameRateStatus.Active, provider.Latest.Status);
        Assert.Equal(0d, provider.Latest.PresentFps);
    }

    [Fact]
    public async Task FallsBackRecoversAndStartIsIdempotent()
    {
        var rtss = new FakeRtssSource();
        var fallback = new FakeFrameRateProvider();
        await using var provider = new AdaptiveFrameRateProvider(rtss, fallback);

        await provider.StartAsync(123);
        await provider.StartAsync(123);
        await WaitUntilAsync(() => provider.Latest.Source == FrameRateSource.PresentMon, TimeSpan.FromSeconds(3));
        Assert.Equal(1, fallback.StartCount);
        Assert.Equal(FrameRateSource.PresentMon, provider.Latest.Source);
        Assert.Equal(77, provider.Latest.PresentFps);

        rtss.Result = SharedMemoryValue.Present(144.4, "RTSS rolling FPS");
        await WaitUntilAsync(
            () => provider.Latest.Source == FrameRateSource.RtssSharedMemory,
            TimeSpan.FromSeconds(2));
        Assert.Equal(144.4, provider.Latest.PresentFps);
        Assert.True(fallback.StopCount >= 1);
        fallback.Emit(88);
        await Task.Delay(50);
        Assert.Equal(FrameRateSource.RtssSharedMemory, provider.Latest.Source);
        Assert.Equal(144.4, provider.Latest.PresentFps);

        await provider.StopAsync();
        await provider.StopAsync();
        Assert.Equal(FrameRateStatus.Disabled, provider.Latest.Status);
        Assert.Equal(1, fallback.StartCount);
    }

    [Fact]
    public async Task ClearsPreviousRtssFpsBeforeFallbackStartCompletes()
    {
        var rtss = new FakeRtssSource { Result = SharedMemoryValue.Present(60, "RTSS FPS") };
        var fallback = new FakeFrameRateProvider { PauseStart = true };
        await using var provider = new AdaptiveFrameRateProvider(rtss, fallback);

        await provider.StartAsync(123);
        Assert.Equal(60d, provider.Latest.PresentFps);

        rtss.Result = SharedMemoryValue.Missing("RTSS sample expired");
        await WaitUntilAsync(() => provider.Latest.PresentFps is null, TimeSpan.FromSeconds(2));
        Assert.Equal(0, fallback.StartCount);
        await fallback.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(provider.Latest.PresentFps);
        Assert.Equal(FrameRateStatus.WaitingForFrames, provider.Latest.Status);
        Assert.Equal(123, provider.Latest.TargetProcessId);
    }

    [Fact]
    public async Task CancellingActiveTargetClearsLatestFpsWithoutNeedingStop()
    {
        using var cancellation = new CancellationTokenSource();
        var rtss = new FakeRtssSource { Result = SharedMemoryValue.Present(60, "RTSS FPS") };
        await using var provider = new AdaptiveFrameRateProvider(rtss, new FakeFrameRateProvider());
        var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SnapshotUpdated += (_, snapshot) =>
        {
            if (snapshot.Status == FrameRateStatus.Disabled)
            {
                disabled.TrySetResult();
            }
        };

        await provider.StartAsync(123, cancellation.Token);
        Assert.Equal(60d, provider.Latest.PresentFps);
        cancellation.Cancel();
        await disabled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(provider.Latest.PresentFps);
    }

    [Fact]
    public void GameSafeOptionsKeepGpuCompatibilityOffButEnableIndependentCpuTemperature()
    {
        MonitorOptions options = MonitorOptions.GameSafe;

        Assert.True(options.EnableCpuTemperatureReader);
        Assert.False(options.EnableLibreHardwareMonitor);
    }

    [Fact]
    public void CompatibilityOptionsEnableBothHardwareSensorReaders()
    {
        MonitorOptions options = MonitorOptions.FromGameSafeMode(gameSafeMode: false);

        Assert.True(options.EnableCpuTemperatureReader);
        Assert.True(options.EnableLibreHardwareMonitor);
    }

    [Fact]
    public async Task FactoryCreatesAdaptiveProvider()
    {
        await using IFrameRateProvider provider = GameOverlayFrameRateProviderFactory.Create();

        Assert.IsType<AdaptiveFrameRateProvider>(provider);
    }

    [Fact]
    public async Task StopBeforeFallbackDelayPreventsLatePresentMonStart()
    {
        var fallback = new FakeFrameRateProvider();
        await using var provider = new AdaptiveFrameRateProvider(new FakeRtssSource(), fallback);

        await provider.StartAsync(789);
        await provider.StopAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1250));

        Assert.Equal(0, fallback.StartCount);
        Assert.Equal(FrameRateStatus.Disabled, provider.Latest.Status);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (!predicate())
        {
            await Task.Delay(25, cancellation.Token);
        }
    }

    private sealed class FakeRtssSource : IRtssFrameSource
    {
        private readonly object _gate = new();
        private SharedMemoryValue _result = SharedMemoryValue.Missing("not found");

        internal SharedMemoryValue Result
        {
            get
            {
                lock (_gate) { return _result; }
            }
            set
            {
                lock (_gate) { _result = value; }
            }
        }

        public SharedMemoryValue Read(int processId) => Result;
    }

    private sealed class FakeFrameRateProvider : IFrameRateProvider
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool PauseStart { get; init; }
        public TaskCompletionSource StartEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FrameRateSnapshot Latest { get; private set; } = FrameRateSnapshot.Disabled;
        public event EventHandler<FrameRateSnapshot>? SnapshotUpdated;

        public async Task StartAsync(int processId, CancellationToken cancellationToken = default)
        {
            StartCount++;
            StartEntered.TrySetResult();
            if (PauseStart)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            Latest = new FrameRateSnapshot(
                77,
                FrameRateStatus.Active,
                processId,
                DateTimeOffset.UtcNow,
                null,
                FrameRateSource.PresentMon);
            SnapshotUpdated?.Invoke(this, Latest);
        }

        public Task StopAsync()
        {
            StopCount++;
            Latest = FrameRateSnapshot.Disabled;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal void Emit(double fps)
        {
            Latest = new FrameRateSnapshot(
                fps,
                FrameRateStatus.Active,
                Latest.TargetProcessId,
                DateTimeOffset.UtcNow,
                null,
                FrameRateSource.PresentMon);
            SnapshotUpdated?.Invoke(this, Latest);
        }
    }
}
