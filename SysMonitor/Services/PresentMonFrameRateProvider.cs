using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using SysMonitor.Models;

namespace SysMonitor.Services;

internal interface IFrameRateProvider : IAsyncDisposable
{
    FrameRateSnapshot Latest { get; }
    event EventHandler<FrameRateSnapshot>? SnapshotUpdated;
    Task StartAsync(int processId, CancellationToken cancellationToken = default);
    Task StopAsync();
}

internal sealed class PresentMonFrameRateProvider : IFrameRateProvider
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StopCommandTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CollectorExitTimeout = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _publishLock = new();
    private FrameRateSnapshot _latest = FrameRateSnapshot.Disabled;
    private long? _lastTelemetryPublishedAt;
    private Process? _collector;
    private CancellationTokenSource? _readCancellation;
    private Task? _worker;
    private string? _executablePath;
    private string? _sessionName;
    private NamedPipeServerStream? _collectorPipe;
    private int _generation;
    private bool _disposed;

    public FrameRateSnapshot Latest => Volatile.Read(ref _latest);

    public event EventHandler<FrameRateSnapshot>? SnapshotUpdated;

    public async Task StartAsync(int processId, CancellationToken cancellationToken = default)
    {
        BandDiagnostics.Log($"presentmon start targetPid={processId}");
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_collector is { HasExited: false } && Latest.TargetProcessId == processId)
            {
                return;
            }

            await StopCoreAsync(publishDisabled: false).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsLiveProcess(processId))
            {
                Publish(new FrameRateSnapshot(
                    null,
                    FrameRateStatus.NoTarget,
                    processId > 0 ? processId : null,
                    DateTimeOffset.UtcNow));
                return;
            }

            int generation = AdvanceGeneration();
            Publish(new FrameRateSnapshot(
                null,
                FrameRateStatus.Starting,
                processId,
                DateTimeOffset.UtcNow));
            string executablePath;
            try
            {
                executablePath = await PresentMonBinaryManager
                    .GetExecutablePathAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Publish(new FrameRateSnapshot(
                    null,
                    FrameRateStatus.ProviderExited,
                    processId,
                    DateTimeOffset.UtcNow,
                    $"PresentMon runtime unavailable ({exception.GetType().Name})."));
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? staleSession = PresentMonSessionState.ReadOwnedSession();
            if (staleSession is not null)
            {
                await TerminateOwnedSessionAsync(executablePath, staleSession).ConfigureAwait(false);
                PresentMonSessionState.Clear(staleSession);
            }

            string sessionName = $"SysMonitor-{Environment.ProcessId}-{Guid.NewGuid():N}";
            string pipeName = $"SysMonitor.PresentMon.{Guid.NewGuid():N}";
            NamedPipeServerStream? pipe = null;
            Process? collector = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.WriteThrough | PipeOptions.CurrentUserOnly);
                PresentMonSessionState.Register(sessionName);
                cancellationToken.ThrowIfCancellationRequested();

                string corePath = Environment.ProcessPath ??
                    throw new InvalidOperationException("SysMonitor core path is unavailable.");
                collector = Process.Start(PresentMonProcessSupport.CreateElevatedHelperStartInfo(
                    corePath,
                    pipeName,
                    processId,
                    sessionName)) ?? throw new InvalidOperationException("PresentMon helper did not start.");
            }
            catch (Exception exception)
            {
                pipe?.Dispose();
                if (collector is not null)
                {
                    await TerminateOwnedSessionAsync(executablePath, sessionName).ConfigureAwait(false);
                    if (!await WaitForExitAsync(collector, TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                    {
                        TryKill(collector);
                    }
                }

                collector?.Dispose();
                PresentMonSessionState.Clear(sessionName);
                cancellationToken.ThrowIfCancellationRequested();
                Publish(new FrameRateSnapshot(
                    null,
                    FrameRateStatus.ProviderExited,
                    processId,
                    DateTimeOffset.UtcNow,
                    $"PresentMon helper failed to start ({exception.GetType().Name})."));
                return;
            }

            _collectorPipe = pipe;
            _collector = collector;
            _readCancellation = new CancellationTokenSource();
            _executablePath = executablePath;
            _sessionName = sessionName;
            Publish(new FrameRateSnapshot(
                null,
                FrameRateStatus.WaitingForFrames,
                processId,
                DateTimeOffset.UtcNow));
            _worker = CollectAsync(
                generation,
                processId,
                executablePath,
                sessionName,
                collector,
                pipe,
                _readCancellation.Token);
            BandDiagnostics.Log($"presentmon helper launched pid={collector.Id} targetPid={processId} session={sessionName}");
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
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync(bool publishDisabled)
    {
        Process? collector = _collector;
        Task? worker = _worker;
        NamedPipeServerStream? pipe = _collectorPipe;
        CancellationTokenSource? readCancellation = _readCancellation;
        string? executablePath = _executablePath;
        string? sessionName = _sessionName;
        if (collector is null && worker is null && sessionName is null)
        {
            if (publishDisabled)
            {
                Publish(FrameRateSnapshot.Disabled with { SampledAt = DateTimeOffset.UtcNow });
            }

            return;
        }

        AdvanceGeneration();

        Publish(new FrameRateSnapshot(
            null,
            FrameRateStatus.Stopping,
            Latest.TargetProcessId,
            DateTimeOffset.UtcNow));

        readCancellation?.Cancel();
        pipe?.Dispose();

        bool exited = await WaitForExitAsync(collector, CollectorExitTimeout).ConfigureAwait(false);
        if (!exited)
        {
            exited = await WaitForExitAsync(collector, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        if (!exited)
        {
            // This is the exact collector process that this provider started;
            // never broaden cleanup to a process-name scan.
            TryKill(collector);
            await WaitForExitAsync(collector, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        if (worker is not null)
        {
            try
            {
                await worker.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                readCancellation?.Cancel();
            }
        }

        if (executablePath is not null && sessionName is not null)
        {
            await TerminateOwnedSessionAsync(executablePath, sessionName).ConfigureAwait(false);
            PresentMonSessionState.Clear(sessionName);
        }

        readCancellation?.Dispose();
        collector?.Dispose();
        _collector = null;
        _collectorPipe = null;
        _readCancellation = null;
        _worker = null;
        _executablePath = null;
        _sessionName = null;
        if (publishDisabled)
        {
            Publish(FrameRateSnapshot.Disabled with { SampledAt = DateTimeOffset.UtcNow });
        }
    }

    private async Task CollectAsync(
        int generation,
        int processId,
        string executablePath,
        string sessionName,
        Process collector,
        NamedPipeServerStream pipe,
        CancellationToken cancellationToken)
    {
        using var pipeReader = new StreamReader(
            pipe,
            System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        var reader = new PresentMonBoundedLineReader(pipeReader);
        var aggregator = new FrameRateAggregator();
        // Expiration must not depend on NTP adjustments or a manual clock change.
        var elapsed = Stopwatch.StartNew();
        bool headerReceived = false;
        bool hasPublishedFps = false;
        FrameRateStatus? terminalStatus = null;
        string? detail = null;
        try
        {
            using var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectionTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await pipe.WaitForConnectionAsync(connectionTimeout.Token).ConfigureAwait(false);
            BandDiagnostics.Log($"presentmon pipe connected targetPid={processId}");
            Task<string?> lineTask = reader.ReadLineAsync(cancellationToken);
            Task delayTask = Task.Delay(PollInterval, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!lineTask.IsCompleted && !delayTask.IsCompleted)
                {
                    await Task.WhenAny(lineTask, delayTask).ConfigureAwait(false);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                // Service the poll even with buffered CSV continuously ready.
                // Summing/selecting swap chains on every row does not improve
                // the 250 ms publication cadence.
                if (delayTask.IsCompleted)
                {
                    delayTask = Task.Delay(PollInterval, cancellationToken);
                    TimeSpan now = elapsed.Elapsed;
                    double? fps = aggregator.Read(now);
                    if (fps is double availableFps)
                    {
                        PublishFps(availableFps);
                    }
                    else if (aggregator.HasReceivedFrames || now >= TimeSpan.FromSeconds(2))
                    {
                        PublishIfCurrent(generation, new FrameRateSnapshot(
                            null,
                            aggregator.HasReceivedFrames ? FrameRateStatus.Stale : FrameRateStatus.NoPresentEvents,
                            processId,
                            DateTimeOffset.UtcNow));
                    }
                }

                if (!lineTask.IsCompleted)
                {
                    continue;
                }

                string? line = await lineTask.ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (headerReceived && line == PresentMonHelperHost.RestartMarker)
                {
                    // PresentMon timestamps and swap-chain IDs restart at zero.
                    aggregator = new FrameRateAggregator();
                    elapsed.Restart();
                    headerReceived = false;
                    hasPublishedFps = false;
                    PublishIfCurrent(generation, new FrameRateSnapshot(
                        null, FrameRateStatus.WaitingForFrames, processId, DateTimeOffset.UtcNow));
                    lineTask = reader.ReadLineAsync(cancellationToken);
                    continue;
                }

                if (!headerReceived)
                {
                    if (TryClassifyHelperError(line, out FrameRateStatus helperStatus, out string? helperDetail))
                    {
                        terminalStatus = helperStatus;
                        detail = helperDetail;
                        break;
                    }

                    if (!PresentMonCsvParser.IsExpectedHeader(line))
                    {
                        terminalStatus = FrameRateStatus.IncompatibleOutput;
                        detail = "PresentMon emitted an unexpected CSV header.";
                        break;
                    }

                    headerReceived = true;
                    BandDiagnostics.Log($"presentmon csv header accepted targetPid={processId}");
                    lineTask = reader.ReadLineAsync(cancellationToken);
                    continue;
                }

                if (TryClassifyHelperError(line, out FrameRateStatus streamErrorStatus, out string? streamErrorDetail))
                {
                    terminalStatus = streamErrorStatus;
                    detail = streamErrorDetail;
                    break;
                }

                if (!PresentMonCsvParser.TryParseFrame(line, processId, out PresentMonFrame frame, includeApplication: false))
                {
                    terminalStatus = FrameRateStatus.IncompatibleOutput;
                    detail = "PresentMon emitted an invalid CSV row.";
                    break;
                }

                TimeSpan receivedAt = elapsed.Elapsed;
                if (aggregator.Add(frame, receivedAt, out bool canEstimateFps) &&
                    canEstimateFps &&
                    !hasPublishedFps &&
                    aggregator.Read(receivedAt) is double firstFps)
                {
                    PublishFps(firstFps);
                }
                lineTask = reader.ReadLineAsync(cancellationToken);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (InvalidDataException exception)
        {
            terminalStatus = FrameRateStatus.IncompatibleOutput;
            detail = exception.Message;
        }
        catch (Exception exception)
        {
            terminalStatus = FrameRateStatus.ProviderExited;
            detail = $"PresentMon output failed ({exception.GetType().Name}).";
        }

        if (terminalStatus is not null)
        {
            // The collector runs elevated; closing the pipe notifies the
            // helper to terminate the session even if our own command cannot.
            pipe.Dispose();
            await TerminateOwnedSessionAsync(executablePath, sessionName).ConfigureAwait(false);
            if (!await WaitForExitAsync(collector, TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            {
                TryKill(collector);
            }
        }

        await WaitForExitAsync(collector, TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        if (terminalStatus is null)
        {
            (terminalStatus, detail) = ClassifyExit(
                headerReceived,
                aggregator.HasReceivedFrames,
                SafeExitCode(collector),
                string.Empty);
        }

        PublishIfCurrent(generation, new FrameRateSnapshot(
            null,
            terminalStatus.Value,
            processId,
            DateTimeOffset.UtcNow,
            detail));
        BandDiagnostics.Log($"presentmon stopped targetPid={processId} status={terminalStatus} detail={detail}");

        void PublishFps(double fps)
        {
            hasPublishedFps = true;
            PublishIfCurrent(generation, new FrameRateSnapshot(
                fps,
                FrameRateStatus.Active,
                processId,
                DateTimeOffset.UtcNow), throttle: true);
        }
    }

    private int AdvanceGeneration()
    {
        lock (_publishLock)
        {
            _lastTelemetryPublishedAt = null;
            return unchecked(++_generation);
        }
    }

    private void PublishIfCurrent(int generation, FrameRateSnapshot snapshot, bool throttle = false) =>
        Publish(snapshot, throttle, generation);

    private void Publish(FrameRateSnapshot snapshot, bool throttle = false, int? generation = null)
    {
        EventHandler<FrameRateSnapshot>? handler;
        lock (_publishLock)
        {
            if (generation is int expected && expected != _generation)
            {
                return;
            }

            if (throttle && _lastTelemetryPublishedAt is long last &&
                Stopwatch.GetElapsedTime(last) < PollInterval)
            {
                return;
            }

            FrameRateSnapshot previous = Volatile.Read(ref _latest);
            if (snapshot.Status == previous.Status &&
                snapshot.TargetProcessId == previous.TargetProcessId &&
                Nullable.Equals(snapshot.PresentFps, previous.PresentFps) &&
                string.Equals(snapshot.Detail, previous.Detail, StringComparison.Ordinal))
            {
                return;
            }

            Volatile.Write(ref _latest, snapshot);
            BandDiagnostics.LogRateLimited(
                $"presentmon-status-{snapshot.TargetProcessId}-{snapshot.Status}",
                $"presentmon publish targetPid={snapshot.TargetProcessId} status={snapshot.Status} fps={snapshot.PresentFps:0.0} detail={snapshot.Detail}",
                TimeSpan.FromSeconds(10));
            if (throttle)
            {
                _lastTelemetryPublishedAt = Stopwatch.GetTimestamp();
            }

            handler = SnapshotUpdated;
        }

        try
        {
            handler?.Invoke(this, snapshot);
        }
        catch (Exception exception)
        {
            BandDiagnostics.LogRateLimited(
                "presentmon-snapshot-subscriber",
                $"presentmon subscriber error={exception.GetType().Name}",
                TimeSpan.FromSeconds(30));
        }
    }

    private static async Task TerminateOwnedSessionAsync(string executablePath, string sessionName)
    {
        Process? terminator = null;
        try
        {
            terminator = Process.Start(PresentMonProcessSupport.CreateTerminateStartInfo(
                executablePath,
                sessionName));
            if (terminator is null)
            {
                return;
            }

            using var timeout = new CancellationTokenSource(StopCommandTimeout);
            Task<string> stdout = PresentMonProcessSupport.CaptureBoundedAsync(
                terminator.StandardOutput,
                timeout.Token);
            Task<string> stderr = PresentMonProcessSupport.CaptureBoundedAsync(
                terminator.StandardError,
                timeout.Token);
            await terminator.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch
        {
            TryKill(terminator);
        }
        finally
        {
            terminator?.Dispose();
        }
    }

    private static async Task<bool> WaitForExitAsync(Process? process, TimeSpan timeout)
    {
        if (process is null)
        {
            return true;
        }

        try
        {
            if (process.HasExited)
            {
                return true;
            }

            using var cancellation = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (FrameRateStatus Status, string? Detail) ClassifyExit(
        bool headerReceived,
        bool framesReceived,
        int? exitCode,
        string stderr)
    {
        string normalized = stderr.ToUpperInvariant();
        if (normalized.Contains("ACCESS DENIED", StringComparison.Ordinal) ||
            normalized.Contains("0X80070005", StringComparison.Ordinal) ||
            normalized.Contains("PERFORMANCE LOG USERS", StringComparison.Ordinal))
        {
            return (FrameRateStatus.PermissionDenied, "PresentMon was denied access to the trace session.");
        }

        if (normalized.Contains("ALREADY EXISTS", StringComparison.Ordinal) ||
            normalized.Contains("SESSION CONFLICT", StringComparison.Ordinal))
        {
            return (FrameRateStatus.SessionConflict, "The owned PresentMon session name was unavailable.");
        }

        if (!headerReceived)
        {
            if (exitCode == 6)
            {
                return (
                    FrameRateStatus.ProviderExited,
                    "PresentMon could not start its ETW collector (code 6).");
            }

            return (FrameRateStatus.IncompatibleOutput, "PresentMon exited before its CSV header was received.");
        }

        if (!framesReceived && exitCode == 0)
        {
            return (FrameRateStatus.NoPresentEvents, "No presentation events were received for the target.");
        }

        return (
            FrameRateStatus.ProviderExited,
            exitCode is { } code
                ? $"PresentMon exited with code {code}."
                : "PresentMon exited unexpectedly.");
    }

    internal static bool TryClassifyHelperError(
        string line,
        out FrameRateStatus status,
        out string detail)
    {
        const string prefix = PresentMonHelperHost.ErrorPrefix;
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            status = default;
            detail = string.Empty;
            return false;
        }

        if (string.Equals(line, PresentMonHelperHost.InvalidCsvError, StringComparison.Ordinal))
        {
            status = FrameRateStatus.IncompatibleOutput;
            detail = "PresentMon emitted an overlong CSV row.";
            return true;
        }

        string diagnostic = line[prefix.Length..];
        if (diagnostic.Contains("1450", StringComparison.Ordinal))
        {
            status = FrameRateStatus.ProviderExited;
            detail = "Windows ETW resources are unavailable (1450). A stale elevated PresentMon or another recorder may still be running.";
            return true;
        }

        if (diagnostic.Contains("TRACE SESSION", StringComparison.OrdinalIgnoreCase))
        {
            status = FrameRateStatus.SessionConflict;
            detail = "The PresentMon ETW session name is already in use.";
            return true;
        }

        if (diagnostic.Contains("ACCESS DENIED", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("0X80070005", StringComparison.OrdinalIgnoreCase))
        {
            status = FrameRateStatus.PermissionDenied;
            detail = "PresentMon was denied access to the trace session.";
            return true;
        }

        status = FrameRateStatus.ProviderExited;
        detail = $"PresentMon collector failed: {diagnostic}";
        return true;
    }

    private static bool IsLiveProcess(int processId)
    {
        if (processId <= 0)
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }
}
