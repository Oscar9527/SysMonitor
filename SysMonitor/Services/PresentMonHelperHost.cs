using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace SysMonitor.Services;

/// <summary>
/// Elevated, UI-free bridge for PresentMon. PresentMon needs ETW privileges;
/// keeping the elevation in this short-lived helper lets the main app remain
/// unelevated while preserving a redirected CSV stream and a hidden window.
/// </summary>
internal static class PresentMonHelperHost
{
    private const string HelperArgument = "--presentmon-helper";
    private const string PipePrefix = "SysMonitor.PresentMon.";
    internal const string ErrorPrefix = "#SYSMONITOR-ERROR ";
    internal const string InvalidCsvError = ErrorPrefix + "INVALID_CSV";
    internal const string RestartMarker = "#SYSMONITOR-RESTART";

    internal static bool TryGetRequest(
        IReadOnlyList<string> arguments,
        out string pipeName,
        out int processId,
        out string sessionName)
    {
        pipeName = string.Empty;
        processId = 0;
        sessionName = string.Empty;
        if (arguments.Count != 4 ||
            !string.Equals(arguments[0], HelperArgument, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(arguments[2], NumberStyles.None, CultureInfo.InvariantCulture, out processId) ||
            processId <= 0)
        {
            return false;
        }

        pipeName = arguments[1];
        sessionName = arguments[3];
        string suffix = pipeName.StartsWith(PipePrefix, StringComparison.Ordinal)
            ? pipeName[PipePrefix.Length..]
            : string.Empty;
        return suffix.Length == 32 &&
               Guid.TryParseExact(suffix, "N", out _) &&
               PresentMonSessionState.IsOwnedName(sessionName);
    }

    internal static async Task RunAsync(
        string pipeName,
        int processId,
        string sessionName)
    {
        BandDiagnostics.Log($"presentmon helper connecting pipe={pipeName} targetPid={processId}");
        using var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough);
        // A helper that cannot connect promptly is stale; terminate only the
        // process/job/session owned by this request and let the caller retry.
        using var connectionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pipe.ConnectAsync(connectionTimeout.Token).ConfigureAwait(false);
        BandDiagnostics.Log($"presentmon helper pipe connected targetPid={processId}");

        using var extractionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string executablePath = await PresentMonBinaryManager
            .GetExecutablePathAsync(extractionTimeout.Token)
            .ConfigureAwait(false);
        DateTime? targetStarted = GetTargetStart(processId);
        bool restart = await RunCollectorAsync(pipe, executablePath, processId, sessionName, targetStarted)
            .ConfigureAwait(false);
        if (!restart) return;

        // Recover once inside this already-authorized helper, never by invoking
        // runas again. A successful marker write also confirms a live parent.
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        if (!pipe.IsConnected || targetStarted is null || GetTargetStart(processId) != targetStarted) return;
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(RestartMarker + "\n")).ConfigureAwait(false);
        await RunCollectorAsync(pipe, executablePath, processId, sessionName, null).ConfigureAwait(false);
    }

    private static DateTime? GetTargetStart(int processId)
    {
        try
        {
            using var target = Process.GetProcessById(processId);
            return target.HasExited ? null : target.StartTime.ToUniversalTime();
        }
        catch
        {
            return null;
        }
    }

    internal static bool CanRecoverCollector(
        bool sawFrame, DateTime? originalTarget, DateTime? currentTarget, int code, string diagnostic)
    {
        if (!sawFrame || originalTarget is null || originalTarget != currentTarget) return false;
        PresentMonFrameRateProvider.TryClassifyHelperError(FormatCollectorError(code, diagnostic),
            out var status, out _);
        return status == SysMonitor.Models.FrameRateStatus.ProviderExited;
    }

    private static async Task<bool> RunCollectorAsync(
        NamedPipeClientStream pipe, string executablePath, int processId, string sessionName,
        DateTime? targetStarted)
    {
        // This helper is elevated while the desktop app deliberately is not.
        // Owning the collector job here guarantees that an elevated PresentMon
        // process is released if the pipe closes or the helper exits unexpectedly.
        using var collectorJob = new ChildProcessJob();
        using var watcherCts = new CancellationTokenSource();
        Task? disconnectWatcher = null;
        Task? terminateTask = null;
        object terminateGate = new();

        Task EnsureSessionTerminatedAsync()
        {
            lock (terminateGate)
            {
                return terminateTask ??= TerminateOwnedSessionAsync(executablePath, sessionName);
            }
        }

        Process? collector = null;
        try
        {
            collector = Process.Start(PresentMonProcessSupport.CreateCollectorStartInfo(
                executablePath,
                processId,
                sessionName,
                requestElevation: false));
            if (collector is null)
            {
                return false;
            }
            collectorJob.Assign(collector);
            BandDiagnostics.Log($"presentmon collector started pid={collector.Id} targetPid={processId}");

            disconnectWatcher = WatchParentDisconnectAsync(
                pipe,
                collector,
                processId,
                EnsureSessionTerminatedAsync,
                watcherCts.Token);

            Task<string> stderr = PresentMonProcessSupport.CaptureBoundedAsync(
                collector.StandardError,
                CancellationToken.None);
            using var output = collector.StandardOutput;
            var reader = new PresentMonBoundedLineReader(output);
            try
            {
                using var writer = new StreamWriter(
                    pipe,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 4096,
                    leaveOpen: true)
                {
                    AutoFlush = true,
                };
                bool sawFrame = false;
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        await writer.WriteLineAsync(InvalidCsvError).ConfigureAwait(false);
                        return false;
                    }
                    if (line is null)
                    {
                        break;
                    }

                    if (!sawFrame && PresentMonCsvParser.TryParseFrame(line, processId, out _, includeApplication: false))
                    {
                        sawFrame = true;
                    }
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
                }

                await collector.WaitForExitAsync().ConfigureAwait(false);
                string diagnostic = await stderr.ConfigureAwait(false);
                if (targetStarted is not null && pipe.IsConnected &&
                    CanRecoverCollector(sawFrame, targetStarted, GetTargetStart(processId), collector.ExitCode, diagnostic))
                {
                    await EnsureSessionTerminatedAsync().ConfigureAwait(false);
                    return true;
                }
                if (collector.ExitCode != 0)
                {
                    await writer.WriteLineAsync(FormatCollectorError(collector.ExitCode, diagnostic))
                        .ConfigureAwait(false);
                }
                BandDiagnostics.Log($"presentmon collector exited code={collector.ExitCode} targetPid={processId} stderr={diagnostic}");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
            return false;
        }
        finally
        {
            watcherCts.Cancel();
            if (disconnectWatcher is not null)
            {
                try
                {
                    await disconnectWatcher.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (collector is { HasExited: false })
            {
                await EnsureSessionTerminatedAsync().ConfigureAwait(false);
                try
                {
                    using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await collector.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            try
            {
                if (collector is { HasExited: false })
                {
                    collector.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            collector?.Dispose();
        }
    }

    internal static string FormatCollectorError(int exitCode, string diagnostic)
    {
        string prefix = $"{ErrorPrefix}{exitCode.ToString(CultureInfo.InvariantCulture)} ";
        int limit = PresentMonCsvParser.MaximumLineLength - prefix.Length;
        return prefix + diagnostic[..Math.Min(diagnostic.Length, limit)].ReplaceLineEndings(" ");
    }

    private static async Task WatchParentDisconnectAsync(
        NamedPipeClientStream pipe,
        Process collector,
        int processId,
        Func<Task> ensureSessionTerminatedAsync,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await pipe.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        BandDiagnostics.Log($"presentmon helper detected parent disconnect targetPid={processId}");
        await ensureSessionTerminatedAsync().ConfigureAwait(false);
        try
        {
            if (!collector.HasExited)
            {
                using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                exitTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                await collector.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            if (!collector.HasExited)
            {
                collector.Kill(entireProcessTree: true);
            }
        }
        catch
        {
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

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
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
            try
            {
                if (terminator is { HasExited: false })
                {
                    terminator.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
        finally
        {
            terminator?.Dispose();
        }
    }

}
