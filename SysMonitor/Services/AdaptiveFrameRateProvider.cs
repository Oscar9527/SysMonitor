using System.Diagnostics;
using SysMonitor.Models;

namespace SysMonitor.Services;

internal sealed class AdaptiveFrameRateProvider : IFrameRateProvider
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FallbackDelay = TimeSpan.FromSeconds(1);
    private readonly IRtssFrameSource _rtss;
    private readonly IFrameRateProvider _fallback;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _publishLock = new();
    private FrameRateSnapshot _latest = FrameRateSnapshot.Disabled;
    private CancellationTokenSource? _cancellation;
    private Task? _worker;
    private int _targetProcessId;
    private int _generation;
    private bool _fallbackEnabled;
    private bool _disposed;

    internal AdaptiveFrameRateProvider()
        : this(new RtssSharedMemoryReader(), new PresentMonFrameRateProvider())
    {
    }

    internal AdaptiveFrameRateProvider(IRtssFrameSource rtss, IFrameRateProvider fallback)
    {
        _rtss = rtss ?? throw new ArgumentNullException(nameof(rtss));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        _fallback.SnapshotUpdated += OnFallbackSnapshotUpdated;
    }

    public FrameRateSnapshot Latest => Volatile.Read(ref _latest);

    public event EventHandler<FrameRateSnapshot>? SnapshotUpdated;

    public async Task StartAsync(int processId, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_worker is { IsCompleted: false } && _targetProcessId == processId &&
                _cancellation is { IsCancellationRequested: false })
            {
                return;
            }

            await StopCoreAsync(publishDisabled: false).ConfigureAwait(false);
            int generation;
            lock (_publishLock)
            {
                generation = unchecked(_generation + 1);
                Volatile.Write(ref _generation, generation);
                _targetProcessId = processId;
                _fallbackEnabled = false;
            }
            if (processId <= 0)
            {
                Publish(new FrameRateSnapshot(
                    null,
                    FrameRateStatus.NoTarget,
                    null,
                    DateTimeOffset.UtcNow,
                    "No frame-rate target process."));
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Publish(new FrameRateSnapshot(
                null,
                FrameRateStatus.Starting,
                processId,
                DateTimeOffset.UtcNow,
                "Waiting for RTSS shared memory; PresentMon fallback starts after one second."));
            _worker = PollAsync(generation, processId, _cancellation.Token);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync(publishDisabled: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync(publishDisabled: true).ConfigureAwait(false);
            _fallback.SnapshotUpdated -= OnFallbackSnapshotUpdated;
            await _fallback.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync(bool publishDisabled)
    {
        lock (_publishLock)
        {
            Volatile.Write(ref _generation, unchecked(_generation + 1));

            _fallbackEnabled = false;
        }
        _cancellation?.Cancel();
        Task? worker = _worker;
        if (worker is not null)
        {
            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await _fallback.StopAsync().ConfigureAwait(false);
        _worker = null;
        _cancellation?.Dispose();
        _cancellation = null;
        lock (_publishLock)
        {
            _targetProcessId = 0;
        }
        if (publishDisabled)
        {
            Publish(FrameRateSnapshot.Disabled with { SampledAt = DateTimeOffset.UtcNow });
        }
    }

    private async Task PollAsync(int generation, int processId, CancellationToken cancellationToken)
    {
        long? unavailableSince = Stopwatch.GetTimestamp();
        bool fallbackStarted = false;
        int recoverySamples = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   Volatile.Read(ref _generation) == generation)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                long timestamp = Stopwatch.GetTimestamp();
                SharedMemoryValue result = _rtss.Read(processId);
                if (IsValidFps(result.Value))
                {
                    double fps = result.Value!.Value;
                    bool recoveryConfirmed = !fallbackStarted || ++recoverySamples >= 2;
                    if (recoveryConfirmed)
                    {
                        if (fallbackStarted)
                        {
                            // Stop forwarding fallback samples before making
                            // RTSS active so two sources can never interleave.
                            SetFallbackEnabled(generation, enabled: false);
                        }

                        unavailableSince = null;
                        PublishRtssIfCurrent(generation, new FrameRateSnapshot(
                            fps,
                            FrameRateStatus.Active,
                            processId,
                            now,
                            result.Reason,
                            FrameRateSource.RtssSharedMemory));
                        if (fallbackStarted)
                        {
                            await _fallback.StopAsync().ConfigureAwait(false);
                            fallbackStarted = false;
                        }
                    }
                }
                else
                {
                    recoverySamples = 0;
                    unavailableSince ??= timestamp;
                    bool fallbackDue = Stopwatch.GetElapsedTime(unavailableSince.Value, timestamp) >= FallbackDelay;
                    if (!fallbackStarted)
                    {
                        // The one-second grace delays starting the fallback,
                        // not clearing a sample the RTSS reader already rejected.
                        PublishIfCurrent(generation, new FrameRateSnapshot(
                            null,
                            FrameRateStatus.WaitingForFrames,
                            processId,
                            now,
                            result.Reason));
                        if (fallbackDue)
                        {
                            SetFallbackEnabled(generation, enabled: true);
                            fallbackStarted = true;
                            await _fallback.StartAsync(processId, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            PublishIfCurrent(generation, new FrameRateSnapshot(
                null,
                FrameRateStatus.ProviderExited,
                processId,
                DateTimeOffset.UtcNow,
                $"Adaptive frame provider failed ({exception.GetType().Name})."));
        }
        finally
        {
            SetFallbackEnabled(generation, enabled: false);
            if (cancellationToken.IsCancellationRequested)
            {
                PublishIfCurrent(generation, FrameRateSnapshot.Disabled with { SampledAt = DateTimeOffset.UtcNow });
            }

            if (fallbackStarted)
            {
                await _fallback.StopAsync().ConfigureAwait(false);
            }
        }
    }

    private void OnFallbackSnapshotUpdated(object? sender, FrameRateSnapshot snapshot)
    {
        EventHandler<FrameRateSnapshot>? handlers;
        FrameRateSnapshot fallbackSnapshot;
        lock (_publishLock)
        {
            if (!_fallbackEnabled || snapshot.TargetProcessId != _targetProcessId ||
                (snapshot.Status == FrameRateStatus.Active && !IsValidFps(snapshot.PresentFps)))
            {
                return;
            }

            fallbackSnapshot = snapshot with
            {
                Source = FrameRateSource.PresentMon,
                Detail = string.IsNullOrWhiteSpace(snapshot.Detail)
                    ? "PresentMon fallback"
                    : $"PresentMon fallback: {snapshot.Detail}"
            };
            if (!TryUpdateLatestLocked(fallbackSnapshot, out handlers))
            {
                return;
            }
        }

        InvokeHandlers(handlers, fallbackSnapshot);
    }

    private void PublishIfCurrent(int generation, FrameRateSnapshot snapshot)
    {
        EventHandler<FrameRateSnapshot>? handlers;
        lock (_publishLock)
        {
            if (_generation != generation || !TryUpdateLatestLocked(snapshot, out handlers))
            {
                return;
            }
        }

        InvokeHandlers(handlers, snapshot);
    }

    private void PublishRtssIfCurrent(int generation, FrameRateSnapshot snapshot)
    {
        EventHandler<FrameRateSnapshot>? handlers;
        lock (_publishLock)
        {
            if (_generation != generation)
            {
                return;
            }

            // Source selection and publication share one critical section, so
            // a fallback callback can never publish after this RTSS sample.
            _fallbackEnabled = false;
            if (!TryUpdateLatestLocked(snapshot, out handlers))
            {
                return;
            }
        }

        InvokeHandlers(handlers, snapshot);
    }

    private void SetFallbackEnabled(int generation, bool enabled)
    {
        lock (_publishLock)
        {
            if (_generation == generation)
            {
                _fallbackEnabled = enabled;
            }
        }
    }

    private void Publish(FrameRateSnapshot snapshot)
    {
        EventHandler<FrameRateSnapshot>? handlers;
        lock (_publishLock)
        {
            if (!TryUpdateLatestLocked(snapshot, out handlers))
            {
                return;
            }
        }

        InvokeHandlers(handlers, snapshot);
    }

    private bool TryUpdateLatestLocked(
        FrameRateSnapshot snapshot,
        out EventHandler<FrameRateSnapshot>? handlers)
    {
        FrameRateSnapshot previous = Volatile.Read(ref _latest);
        if (snapshot.Status == previous.Status &&
            snapshot.TargetProcessId == previous.TargetProcessId &&
            snapshot.Source == previous.Source &&
            Nullable.Equals(snapshot.PresentFps, previous.PresentFps) &&
            string.Equals(snapshot.Detail, previous.Detail, StringComparison.Ordinal))
        {
            handlers = null;
            return false;
        }

        Volatile.Write(ref _latest, snapshot);
        handlers = SnapshotUpdated;
        return true;
    }

    private void InvokeHandlers(
        EventHandler<FrameRateSnapshot>? handlers,
        FrameRateSnapshot snapshot)
    {
        try
        {
            handlers?.Invoke(this, snapshot);
        }
        catch (Exception exception)
        {
            BandDiagnostics.LogRateLimited(
                "adaptive-frame-snapshot-subscriber",
                $"adaptive frame subscriber error={exception.GetType().Name}",
                TimeSpan.FromSeconds(30));
        }
    }

    private static bool IsValidFps(double? value) =>
        value is double fps && double.IsFinite(fps) && fps >= 0;
}
