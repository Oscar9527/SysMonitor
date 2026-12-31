using SysMonitor.Models;
using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class GameOverlayControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedProcessIdRestartsCollectorEvenWhenWindowHandleIsUnchanged(bool sameWindow)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var first = new ForegroundWindowCandidate(
            new nint(30), 300, started, "game", "GameWindow", true, true, false);
        var replacement = first with
        {
            WindowHandle = sameWindow ? first.WindowHandle : new nint(40),
            ProcessStartedAt = started.AddSeconds(30)
        };
        var source = new MutableSource(first);
        var tracker = new ForegroundTargetTracker(source, 999, delay: (_, _) => Task.CompletedTask);
        var provider = new ImmediateFrameProvider();
        var view = new FakeView();
        await using var controller = new GameOverlayController(
            provider, new FakeMonitorService(), tracker, view, action => action());

        await controller.ToggleFromTrayAsync();
        source.CurrentCandidate = replacement;

        await WaitUntilAsync(() => provider.StartCalls == 2);
        Assert.Equal(replacement.ProcessStartedAt, controller.CurrentTarget?.ProcessStartedAt);
    }

    [Fact]
    public async Task HideDuringStart_CancelsWaitStopsProviderAndNeverStaleReshows()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var candidate = new ForegroundWindowCandidate(
            new nint(7), 77, started, "game", "GameWindow", true, true, false);
        var source = new RepeatingSource(candidate);
        var tracker = new ForegroundTargetTracker(
            source,
            currentProcessId: 999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new BlockingFrameProvider();
        var monitor = new FakeMonitorService();
        var view = new FakeView();
        await using var controller = new GameOverlayController(provider, monitor, tracker, view);

        Task show = controller.ToggleFromHotkeyAsync();
        await provider.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task hide = controller.HideAsync();
        await Task.WhenAll(show, hide).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(view.Visible);
        Assert.Equal(0, view.ShowCalls);
        Assert.True(provider.StopCalls >= 1);
        Assert.False(controller.DesiredVisible);
    }

    [Fact]
    public async Task TrayToggleAlwaysStartsAvailableOverlay()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var candidate = new ForegroundWindowCandidate(
            new nint(8), 88, started, "game", "GameWindow", true, true, false);
        var tracker = new ForegroundTargetTracker(
            new RepeatingSource(candidate),
            999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new ImmediateFrameProvider();
        var view = new FakeView();
        await using var controller = new GameOverlayController(
            provider,
            new FakeMonitorService(),
            tracker,
            view,
            action => action());

        await controller.ToggleFromTrayAsync();

        Assert.True(controller.DesiredVisible);
        Assert.True(view.Visible);
        Assert.Equal(1, provider.StartCalls);

        await controller.HideAsync();
    }

    [Fact]
    public async Task InvalidationBeforeQueuedHideCannotKeepTheWindowOnScreen()
    {
        var target = new ForegroundWindowCandidate(new nint(9), 99, DateTimeOffset.UtcNow.AddMinutes(-1),
            "game", "GameWindow", true, true, false);
        var tracker = new ForegroundTargetTracker(new RepeatingSource(target), 999, delay: (_, _) => Task.CompletedTask);
        var view = new FakeView();
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        await using var controller = new GameOverlayController(
            new ImmediateFrameProvider(), new FakeMonitorService(), tracker, view, queue.Enqueue);

        await controller.ToggleFromTrayAsync();
        while (queue.TryDequeue(out var show)) show();
        Assert.True(view.Visible);
        await controller.HideAsync();
        view.RaiseTargetInvalidated();
        while (queue.TryDequeue(out var hide)) hide();
        Assert.False(controller.DesiredVisible);
        Assert.False(view.Visible);
    }

    [Fact]
    public async Task TargetInvalidated_KeepsOverlayVisibleWhenDesiredVisible()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var candidate = new ForegroundWindowCandidate(
            new nint(9), 99, started, "game", "GameWindow", true, true, false);
        var tracker = new ForegroundTargetTracker(
            new RepeatingSource(candidate),
            999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new ImmediateFrameProvider();
        var view = new FakeView();
        await using var controller = new GameOverlayController(
            provider,
            new FakeMonitorService(),
            tracker,
            view,
            action => action());

        await controller.ToggleFromTrayAsync();
        Assert.True(view.Visible);

        // Raise target invalidated
        view.RaiseTargetInvalidated();

        // Overlay should remain visible showing waiting/system stats
        Assert.True(controller.DesiredVisible);
        Assert.True(view.Visible);

        await controller.HideAsync();
    }

    [Fact]
    public async Task SwitchingToNonGameForeground_HidesOverlay_AndSwitchingBackShowsOverlay()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var gameCandidate = new ForegroundWindowCandidate(
            new nint(10), 100, started, "sango7", "GameWindow", true, true, false);
        var nonGameCandidate = new ForegroundWindowCandidate(
            new nint(20), 200, started, "chrome", "Chrome_WidgetWin_1", true, true, false);

        var source = new MutableSource(gameCandidate);
        var tracker = new ForegroundTargetTracker(
            source,
            999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new ImmediateFrameProvider();
        var view = new FakeView();
        await using var controller = new GameOverlayController(
            provider,
            new FakeMonitorService(),
            tracker,
            view,
            action => action());

        await controller.ToggleFromTrayAsync();
        Assert.True(view.Visible);

        // Switch to Chrome (non-game)
        source.CurrentCandidate = nonGameCandidate;
        await Task.Delay(350);
        Assert.False(view.Visible);

        // Switch back to game
        source.CurrentCandidate = gameCandidate;
        await Task.Delay(350);
        Assert.True(view.Visible);

        await controller.HideAsync();
    }

    [Fact]
    public async Task SwitchingTargetsRepositionsBeforeSlowFrameProviderRestartCompletes()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var first = new ForegroundWindowCandidate(
            new nint(30), 300, started, "game-one", "GameWindow", true, true, false);
        var second = new ForegroundWindowCandidate(
            new nint(40), 400, started, "game-two", "GameWindow", true, true, false);
        var source = new MutableSource(first);
        var tracker = new ForegroundTargetTracker(
            source,
            999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new BlockingSecondStartFrameProvider();
        var view = new FakeView();
        var monitor = new FakeMonitorService();
        await using var controller = new GameOverlayController(
            provider,
            monitor,
            tracker,
            view,
            action => action(),
            TimeSpan.FromMilliseconds(100));

        await controller.ToggleFromTrayAsync();
        Assert.Equal(first.WindowHandle, view.Target?.WindowHandle);

        source.CurrentCandidate = second;
        await provider.SecondStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(second.WindowHandle, view.Target?.WindowHandle);
        Assert.Equal(GameOverlayFrameStatus.Starting, view.LastFrame.Status);
        Assert.Null(view.LastFrame.FramesPerSecond);
        Assert.True(view.Visible);

        // A hardware tick can arrive while the new provider is still draining
        // the old process. The hardware updates but its old 60 FPS must not.
        monitor.Emit(42);
        await WaitUntilAsync(() => view.LastSequence == 42);
        Assert.Equal(GameOverlayFrameStatus.Starting, view.LastFrame.Status);
        Assert.Null(view.LastFrame.FramesPerSecond);

        provider.ReleaseSecondStart.TrySetResult();
        await WaitUntilAsync(() => view.LastFrame.FramesPerSecond == 60);
        await controller.HideAsync();
    }

    [Fact]
    public async Task VisibleMetricsFollowConfiguredSamplingInterval()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var candidate = new ForegroundWindowCandidate(
            new nint(50), 500, started, "game", "GameWindow", true, true, false);
        var tracker = new ForegroundTargetTracker(
            new RepeatingSource(candidate),
            999,
            delay: (_, _) => Task.CompletedTask);
        var provider = new EmittingFrameProvider();
        var view = new FakeView();
        await using var controller = new GameOverlayController(
            provider,
            new FakeMonitorService(),
            tracker,
            view,
            action => action(),
            TimeSpan.FromMilliseconds(300));

        await controller.ToggleFromTrayAsync();
        Assert.Equal(60, view.LastFrame.FramesPerSecond);

        provider.Emit(120);
        await Task.Delay(100);
        Assert.Equal(60, view.LastFrame.FramesPerSecond);

        await WaitUntilAsync(() => view.LastFrame.FramesPerSecond == 120);
        await controller.HideAsync();
    }

    private sealed class MutableSource(ForegroundWindowCandidate? initial) : IForegroundWindowSource
    {
        public ForegroundWindowCandidate? CurrentCandidate { get; set; } = initial;
        public ForegroundWindowCandidate? Capture() => CurrentCandidate;
        public bool IsCurrentIdentity(ForegroundTarget target) =>
            CurrentCandidate is not null && CurrentCandidate.ProcessId == target.ProcessId;
    }

    private sealed class RepeatingSource(ForegroundWindowCandidate? candidate)
        : IForegroundWindowSource
    {
        public ForegroundWindowCandidate? Capture() => candidate;
        public bool IsCurrentIdentity(ForegroundTarget target) => candidate is not null;
    }

    private sealed class BlockingFrameProvider : IGameOverlayFrameProvider
    {
        public TaskCompletionSource StartEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public GameOverlayFrameSnapshot Latest => GameOverlayFrameSnapshot.Unavailable;
        public event EventHandler<GameOverlayFrameSnapshot>? SnapshotUpdated
        {
            add { }
            remove { }
        }

        public async Task StartAsync(int processId, CancellationToken cancellationToken)
        {
            StartCalls++;
            StartEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task StopAsync()
        {
            StopCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ImmediateFrameProvider : IGameOverlayFrameProvider
    {
        private int _activeProcessId;
        public int StartCalls { get; private set; }
        public GameOverlayFrameSnapshot Latest { get; private set; } =
            GameOverlayFrameSnapshot.Unavailable;
        public event EventHandler<GameOverlayFrameSnapshot>? SnapshotUpdated
        {
            add { }
            remove { }
        }

        public Task StartAsync(int processId, CancellationToken cancellationToken)
        {
            if (_activeProcessId == processId)
            {
                return Task.CompletedTask;
            }

            _activeProcessId = processId;
            StartCalls++;
            Latest = new GameOverlayFrameSnapshot(
                60,
                GameOverlayFrameStatus.Active,
                DateTimeOffset.UtcNow,
                FrameRateSource.RtssSharedMemory);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            _activeProcessId = 0;
            Latest = GameOverlayFrameSnapshot.Unavailable;
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingSecondStartFrameProvider : IGameOverlayFrameProvider
    {
        public TaskCompletionSource SecondStartEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondStart { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StartCalls { get; private set; }
        public GameOverlayFrameSnapshot Latest { get; private set; } =
            GameOverlayFrameSnapshot.Unavailable;
        public event EventHandler<GameOverlayFrameSnapshot>? SnapshotUpdated;

        public async Task StartAsync(int processId, CancellationToken cancellationToken)
        {
            StartCalls++;
            if (StartCalls == 2)
            {
                SecondStartEntered.TrySetResult();
                await ReleaseSecondStart.Task.WaitAsync(cancellationToken);
            }

            Latest = new GameOverlayFrameSnapshot(
                60,
                GameOverlayFrameStatus.Active,
                DateTimeOffset.UtcNow,
                FrameRateSource.RtssSharedMemory);
            SnapshotUpdated?.Invoke(this, Latest);
        }

        public Task StopAsync()
        {
            Latest = GameOverlayFrameSnapshot.Unavailable;
            return Task.CompletedTask;
        }
    }

    private sealed class EmittingFrameProvider : IGameOverlayFrameProvider
    {
        public GameOverlayFrameSnapshot Latest { get; private set; } =
            GameOverlayFrameSnapshot.Unavailable;
        public event EventHandler<GameOverlayFrameSnapshot>? SnapshotUpdated;

        public Task StartAsync(int processId, CancellationToken cancellationToken)
        {
            Latest = new GameOverlayFrameSnapshot(
                60,
                GameOverlayFrameStatus.Active,
                DateTimeOffset.UtcNow,
                FrameRateSource.RtssSharedMemory);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Latest = GameOverlayFrameSnapshot.Unavailable;
            return Task.CompletedTask;
        }

        public void Emit(double fps)
        {
            Latest = new GameOverlayFrameSnapshot(
                fps,
                GameOverlayFrameStatus.Active,
                DateTimeOffset.UtcNow,
                FrameRateSource.RtssSharedMemory);
            SnapshotUpdated?.Invoke(this, Latest);
        }
    }

    private sealed class FakeMonitorService : IMonitorService
    {
        public event EventHandler<MonitorSnapshot>? SnapshotUpdated;
        public MonitorSnapshot Latest { get; private set; } = MonitorSnapshot.Empty;
        public void Emit(long sequence)
        {
            Latest = MonitorSnapshot.Empty with { Sequence = sequence };
            SnapshotUpdated?.Invoke(this, Latest);
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeView : IGameOverlayView
    {
        public event EventHandler? TargetInvalidated;
        public bool OverlayVisible => Visible;
        public bool Visible { get; private set; }
        public int ShowCalls { get; private set; }
        public ForegroundTarget? Target { get; private set; }
        public long LastSequence { get; private set; }
        public GameOverlayFrameSnapshot LastFrame { get; private set; } =
            GameOverlayFrameSnapshot.Unavailable;
        public void SetTarget(ForegroundTarget? target) => Target = target;
        public void UpdateMetrics(
            MonitorSnapshot monitor,
            GameOverlayFrameSnapshot frame,
            double? currentFrequencyMegahertz = null)
        {
            LastFrame = frame;
            LastSequence = monitor.Sequence;
        }
        public void ShowWithoutActivation() { Visible = true; ShowCalls++; }
        public void HideOverlay() => Visible = false;
        public void RaiseTargetInvalidated() => TargetInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The HUD did not refresh within the expected interval.");
            }

            await Task.Delay(10);
        }
    }
}
