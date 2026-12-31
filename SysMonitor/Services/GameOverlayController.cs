using System.Diagnostics;
using System.Windows;
using SysMonitor.Models;

namespace SysMonitor.Services;

public enum GameOverlayFrameStatus
{
    Unavailable,
    WaitingForTarget,
    Starting,
    NoFrames,
    Active,
    Faulted
}

public sealed record GameOverlayFrameSnapshot(
    double? FramesPerSecond,
    GameOverlayFrameStatus Status,
    DateTimeOffset SampledAt,
    FrameRateSource Source = FrameRateSource.None,
    string? Detail = null)
{
    public static GameOverlayFrameSnapshot Unavailable { get; } =
        new(null, GameOverlayFrameStatus.Unavailable, DateTimeOffset.MinValue);
}

public interface IGameOverlayFrameProvider
{
    GameOverlayFrameSnapshot Latest { get; }
    event EventHandler<GameOverlayFrameSnapshot>? SnapshotUpdated;
    Task StartAsync(int processId, CancellationToken cancellationToken);
    Task StopAsync();
}

public interface IGameOverlayView
{
    event EventHandler? TargetInvalidated;
    bool OverlayVisible { get; }
    void SetTarget(ForegroundTarget? target);
    void UpdateMetrics(
        MonitorSnapshot monitor,
        GameOverlayFrameSnapshot frame,
        double? currentFrequencyMegahertz = null);
    void ShowWithoutActivation();
    void HideOverlay();
}

public enum GameOverlayActivationSource
{
    Hotkey,
    Tray
}

public sealed class GameOverlayController : IAsyncDisposable
{
    private readonly IGameOverlayFrameProvider _frameProvider;
    private readonly IMonitorService _monitorService;
    private readonly ForegroundTargetTracker _targetTracker;
    private readonly IGameOverlayView _view;
    private readonly UiRefreshScheduler _uiRefreshScheduler;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _stateGate = new();
    private readonly object _viewUpdateGate = new();
    private readonly Action<Action> _uiDispatcher;
    private CancellationTokenSource? _targetCancellation;
    private bool _desiredVisible;
    private bool _disposed;
    private long _generation;
    private long _targetEpoch;
    private GameOverlayFrameSnapshot? _transitionFrame;
    private long _metricsSequence;

    public GameOverlayController(
        IGameOverlayFrameProvider frameProvider,
        IMonitorService monitorService,
        ForegroundTargetTracker targetTracker,
        IGameOverlayView view,
        TimeSpan? samplingInterval = null)
        : this(frameProvider, monitorService, targetTracker, view, null, samplingInterval)
    {
    }

    internal GameOverlayController(
        IGameOverlayFrameProvider frameProvider,
        IMonitorService monitorService,
        ForegroundTargetTracker targetTracker,
        IGameOverlayView view,
        Action<Action>? uiDispatcher,
        TimeSpan? samplingInterval = null)
    {
        _frameProvider = frameProvider ?? throw new ArgumentNullException(nameof(frameProvider));
        _monitorService = monitorService ?? throw new ArgumentNullException(nameof(monitorService));
        _targetTracker = targetTracker ?? throw new ArgumentNullException(nameof(targetTracker));
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _uiDispatcher = uiDispatcher ?? DefaultRunOnUi;
        _frameProvider.SnapshotUpdated += OnFrameUpdated;
        _monitorService.SnapshotUpdated += OnMonitorUpdated;
        _view.TargetInvalidated += OnTargetInvalidated;
        _uiRefreshScheduler = new UiRefreshScheduler(
            dispatch: _uiDispatcher,
            isActive: () => DesiredVisible && _view.OverlayVisible,
            callback: () => { },
            interval: samplingInterval ?? TimeSpan.FromSeconds(1),
            enforceMinimumInterval: true);
    }

    public event EventHandler? StateChanged;

    public bool DesiredVisible
    {
        get { lock (_stateGate) { return _desiredVisible; } }
    }

    public bool IsVisible => _view.OverlayVisible;

    public ForegroundTarget? CurrentTarget => _targetTracker.LastQualified;

    public void SetSamplingInterval(TimeSpan interval) =>
        _uiRefreshScheduler.SetInterval(interval);

    public Task ToggleFromHotkeyAsync()
    {
        ForegroundTarget? triggerBefore = _targetTracker.SnapshotTriggerCandidate();
        return ToggleAsync(GameOverlayActivationSource.Hotkey, triggerBefore);
    }

    public Task ToggleFromTrayAsync() => ToggleAsync(GameOverlayActivationSource.Tray, null);

    public Task ShowForTargetAsync(ForegroundTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        _targetTracker.SetManualTarget(target);
        return RequestVisibilityAsync(true, GameOverlayActivationSource.Tray, null);
    }

    public Task HideAsync() =>
        RequestVisibilityAsync(false, GameOverlayActivationSource.Tray, null);

    private Task ToggleAsync(GameOverlayActivationSource source, ForegroundTarget? triggerBefore)
    {
        bool requested;
        lock (_stateGate)
        {
            requested = !_desiredVisible;
        }

        return RequestVisibilityAsync(requested, source, triggerBefore);
    }

    private Task RequestVisibilityAsync(
        bool visible,
        GameOverlayActivationSource source,
        ForegroundTarget? triggerBefore)
    {
        CancellationToken cancellation;
        long generation;
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _desiredVisible = visible;
            generation = ++_generation;
            _targetEpoch++;
            _transitionFrame = visible
                ? new(null, GameOverlayFrameStatus.Starting, DateTimeOffset.UtcNow)
                : null;
            _targetCancellation?.Cancel();
            _targetCancellation?.Dispose();
            _targetCancellation = new CancellationTokenSource();
            cancellation = _targetCancellation.Token;
            _uiRefreshScheduler.InvalidatePending();
        }

        if (!visible)
        {
            RunOnUi(() =>
            {
                lock (_viewUpdateGate)
                {
                    if (IsCurrent(generation, visible: false))
                    {
                        _view.HideOverlay();
                    }
                }
            });
        }

        RaiseStateChanged();
        return ProcessRequestAsync(visible, source, triggerBefore, generation, cancellation);
    }

    private async Task ProcessRequestAsync(
        bool visible,
        GameOverlayActivationSource source,
        ForegroundTarget? triggerBefore,
        long generation,
        CancellationToken cancellationToken)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsCurrent(generation, visible))
            {
                return;
            }

            if (!visible)
            {
                _targetTracker.ResetState();
                await _frameProvider.StopAsync().ConfigureAwait(false);
                return;
            }

            ForegroundTarget? target = source == GameOverlayActivationSource.Tray
                ? _targetTracker.TryGetRecentTarget()
                : await _targetTracker.StabilizeTriggerCandidateAsync(
                    triggerBefore,
                    cancellationToken).ConfigureAwait(false);
            if (target is null)
            {
                var waiting = new GameOverlayFrameSnapshot(null, GameOverlayFrameStatus.WaitingForTarget, DateTimeOffset.UtcNow);
                if (!TryBeginTargetTransition(generation, out long waitingEpoch, waiting)) return;
                RunOnUi(() =>
                {
                    lock (_viewUpdateGate)
                    {
                        if (IsCurrent(generation, visible: true) &&
                            IsTargetEpochCurrent(waitingEpoch))
                        {
                            _view.SetTarget(null);
                            _view.UpdateMetrics(_monitorService.Latest, waiting);
                            _uiRefreshScheduler.RestartInterval();
                            _view.ShowWithoutActivation();
                        }
                    }
                });
                target = await _targetTracker.WaitForTargetAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            await _frameProvider.StartAsync(target.ProcessId, cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(generation, visible: true) || cancellationToken.IsCancellationRequested)
            {
                await _frameProvider.StopAsync().ConfigureAwait(false);
                return;
            }

            if (!TryBeginTargetTransition(generation, out long targetEpoch)) return;
            RunOnUi(() =>
            {
                lock (_viewUpdateGate)
                {
                    if (!IsCurrent(generation, visible: true) ||
                        !IsTargetEpochCurrent(targetEpoch))
                    {
                        return;
                    }

                    _view.SetTarget(target);
                    _view.UpdateMetrics(_monitorService.Latest, _frameProvider.Latest);
                    _uiRefreshScheduler.RestartInterval();
                    _view.ShowWithoutActivation();
                }
            });
            RaiseStateChanged();
            _ = MonitorForegroundTargetsAsync(generation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer generation owns visibility and provider state.
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task MonitorForegroundTargetsAsync(long generation, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && IsCurrent(generation, visible: true))
        {
            try
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                if (!IsCurrent(generation, visible: true) || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                ForegroundWindowCandidate? candidate = _targetTracker.CaptureCandidate();
                ForegroundTarget? currentTarget = CurrentTarget;

                if (candidate is not null && _targetTracker.IsQualifiedCandidate(candidate))
                {
                    if (currentTarget is null ||
                        candidate.WindowHandle != currentTarget.WindowHandle ||
                        candidate.ProcessId != currentTarget.ProcessId ||
                        candidate.ProcessStartedAt != currentTarget.ProcessStartedAt)
                    {
                        var newTarget = new ForegroundTarget(
                            candidate.WindowHandle,
                            candidate.ProcessId,
                            candidate.ProcessStartedAt,
                            DateTimeOffset.UtcNow,
                            candidate.ExecutablePath);

                        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            if (!IsCurrent(generation, visible: true) || cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }

                            bool processChanged = currentTarget?.ProcessId != newTarget.ProcessId ||
                                                  currentTarget.ProcessStartedAt != newTarget.ProcessStartedAt;
                            GameOverlayFrameSnapshot initialFrame = processChanged
                                ? new GameOverlayFrameSnapshot(
                                    null,
                                    GameOverlayFrameStatus.Starting,
                                    DateTimeOffset.UtcNow)
                                : _frameProvider.Latest;
                            if (!TryBeginTargetTransition(generation, out long targetEpoch,
                                    processChanged ? initialFrame : null, newTarget)) break;
                            RunOnUi(() =>
                            {
                                lock (_viewUpdateGate)
                                {
                                    if (IsCurrent(generation, visible: true) &&
                                        IsTargetEpochCurrent(targetEpoch) &&
                                        _targetTracker.TryGetRecentTarget()?.SameIdentity(newTarget) == true)
                                    {
                                        _view.SetTarget(newTarget);
                                        _view.UpdateMetrics(_monitorService.Latest, initialFrame);
                                        _uiRefreshScheduler.RestartInterval();
                                        _view.ShowWithoutActivation();
                                    }
                                }
                            });
                            RaiseStateChanged();

                            if (processChanged)
                            {
                                // Providers may treat StartAsync with the same PID as a
                                // no-op. A reused PID belongs to a new process lifetime.
                                if (currentTarget?.ProcessId == newTarget.ProcessId)
                                {
                                    await _frameProvider.StopAsync().ConfigureAwait(false);
                                }
                                await _frameProvider.StartAsync(newTarget.ProcessId, cancellationToken).ConfigureAwait(false);
                                lock (_stateGate)
                                {
                                    if (_disposed || targetEpoch != _targetEpoch) continue;
                                    _transitionFrame = null;
                                }
                                RequestUiUpdate();
                            }
                        }
                        finally
                        {
                            _operations.Release();
                        }
                    }
                    else
                    {
                        RunOnUi(() =>
                        {
                            if (IsCurrent(generation, visible: true) && !_view.OverlayVisible)
                            {
                                _view.ShowWithoutActivation();
                            }
                        });
                    }
                }
                else if (currentTarget is not null)
                {
                    bool isSameProcess = candidate is not null &&
                                         candidate.ProcessId == currentTarget.ProcessId &&
                                         candidate.ProcessStartedAt == currentTarget.ProcessStartedAt;
                    if (!isSameProcess)
                    {
                        RunOnUi(() =>
                        {
                            if (IsCurrent(generation, visible: true) && _view.OverlayVisible)
                            {
                                _view.HideOverlay();
                            }
                        });
                    }
                    else
                    {
                        RunOnUi(() =>
                        {
                            if (IsCurrent(generation, visible: true) && !_view.OverlayVisible)
                            {
                                _view.ShowWithoutActivation();
                            }
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private bool IsCurrent(long generation, bool visible)
    {
        lock (_stateGate)
        {
            return !_disposed &&
                generation == _generation &&
                _desiredVisible == visible;
        }
    }

    private bool TryBeginTargetTransition(long generation, out long epoch,
        GameOverlayFrameSnapshot? placeholder = null, ForegroundTarget? target = null)
    {
        lock (_stateGate)
        {
            if (_disposed || !_desiredVisible || generation != _generation)
            {
                epoch = 0;
                return false;
            }

            if (target is not null) _targetTracker.SetManualTarget(target);
            epoch = ++_targetEpoch;
            _transitionFrame = placeholder;
            _uiRefreshScheduler.InvalidatePending();
            return true;
        }
    }

    private bool IsTargetEpochCurrent(long epoch)
    {
        lock (_stateGate)
        {
            return !_disposed && epoch == _targetEpoch;
        }
    }

    private void OnFrameUpdated(object? sender, GameOverlayFrameSnapshot snapshot) =>
        RequestUiUpdate();

    private void OnMonitorUpdated(object? sender, MonitorSnapshot snapshot) =>
        RequestUiUpdate();

    private void RequestUiUpdate()
    {
        lock (_stateGate)
        {
            if (_disposed || !_desiredVisible)
            {
                return;
            }

            long epoch = _targetEpoch;
            long sequence = Interlocked.Increment(ref _metricsSequence);
            _uiRefreshScheduler.Request(() => ApplyScheduledMetrics(epoch, sequence));
        }
    }

    private void ApplyScheduledMetrics(long epoch, long sequence)
    {
        lock (_viewUpdateGate)
        {
            GameOverlayFrameSnapshot? placeholder;
            lock (_stateGate)
            {
                if (_disposed || !_desiredVisible || epoch != _targetEpoch || sequence != _metricsSequence)
                {
                    return;
                }
                placeholder = _transitionFrame;
            }
            if (_view.OverlayVisible)
            {
                // A hardware tick may arrive while the old FPS collector is still stopping.
                _view.UpdateMetrics(_monitorService.Latest, placeholder ?? _frameProvider.Latest);
            }
        }
    }

    private void OnTargetInvalidated(object? sender, EventArgs e)
    {
        var waiting = new GameOverlayFrameSnapshot(null, GameOverlayFrameStatus.WaitingForTarget, DateTimeOffset.UtcNow);
        CancellationToken cancellation;
        long generation;
        long targetEpoch;
        lock (_stateGate)
        {
            if (_disposed || !_desiredVisible) return;
            _targetTracker.MarkTargetExited();
            generation = ++_generation;
            targetEpoch = ++_targetEpoch;
            _transitionFrame = waiting;
            _uiRefreshScheduler.InvalidatePending();
            _targetCancellation?.Cancel();
            _targetCancellation?.Dispose();
            _targetCancellation = new CancellationTokenSource();
            cancellation = _targetCancellation.Token;
        }

        RunOnUi(() =>
        {
            lock (_viewUpdateGate)
            {
                if (!IsTargetEpochCurrent(targetEpoch))
                {
                    return;
                }

                _view.SetTarget(null);
                _view.UpdateMetrics(_monitorService.Latest, waiting);
                _uiRefreshScheduler.RestartInterval();
                if (DesiredVisible)
                {
                    _view.ShowWithoutActivation();
                }
            }
        });
        _ = RetargetAfterExitAsync(generation, cancellation);
    }

    private async Task RetargetAfterExitAsync(long generation, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsCurrent(generation, visible: true) || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await _frameProvider.StopAsync().ConfigureAwait(false);
            if (!IsCurrent(generation, visible: true) || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            ForegroundTarget target = await _targetTracker
                .WaitForTargetAsync(cancellationToken).ConfigureAwait(false);
            await _frameProvider.StartAsync(target.ProcessId, cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(generation, visible: true))
            {
                await _frameProvider.StopAsync().ConfigureAwait(false);
                return;
            }

            if (!TryBeginTargetTransition(generation, out long targetEpoch)) return;
            RunOnUi(() =>
            {
                lock (_viewUpdateGate)
                {
                    if (IsCurrent(generation, visible: true) &&
                        IsTargetEpochCurrent(targetEpoch))
                    {
                        _view.SetTarget(target);
                        _view.UpdateMetrics(_monitorService.Latest, _frameProvider.Latest);
                        _uiRefreshScheduler.RestartInterval();
                        _view.ShowWithoutActivation();
                    }
                }
            });
            RaiseStateChanged();
            _ = MonitorForegroundTargetsAsync(generation, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            BandDiagnostics.LogRateLimited(
                "overlay-retarget",
                $"overlay retarget failed error={exception.GetType().Name}",
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            _operations.Release();
        }
    }

    private void RunOnUi(Action action) => _uiDispatcher(action);

    private static void DefaultRunOnUi(Action action)
    {
        System.Windows.Threading.Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.InvokeAsync(action);
        }
    }

    private void RaiseStateChanged() =>
        RunOnUi(() => StateChanged?.Invoke(this, EventArgs.Empty));

    public async ValueTask DisposeAsync()
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _desiredVisible = false;
            _generation++;
            _targetEpoch++;
            _targetCancellation?.Cancel();
        }

        _uiRefreshScheduler.Dispose();
        _frameProvider.SnapshotUpdated -= OnFrameUpdated;
        _monitorService.SnapshotUpdated -= OnMonitorUpdated;
        _view.TargetInvalidated -= OnTargetInvalidated;
        RunOnUi(() =>
        {
            lock (_viewUpdateGate)
            {
                _view.HideOverlay();
            }
        });
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            await _frameProvider.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
            _targetCancellation?.Dispose();
            _targetCancellation = null;
        }
    }
}
