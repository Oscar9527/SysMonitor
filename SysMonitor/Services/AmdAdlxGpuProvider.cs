using System.Globalization;
using System.Runtime.InteropServices;

namespace SysMonitor.Services;

/// <summary>
/// Pure user-mode AMD Radeon GPU telemetry provider using the driver-installed
/// ADLX runtime (amdadlx64.dll). Works without kernel drivers or game injection.
/// </summary>
internal sealed class AmdAdlxGpuProvider : IGpuTelemetryProvider
{
    private const int AdlxOk = 0;
    private const int AdlxAlreadyInitialized = 2;
    private static readonly int[] RetrySeconds = { 1, 2, 4, 8, 15, 30 };

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _cancellation;
    private Task? _worker;
    private GpuProviderCycle? _latestCycle;
    private bool _disposed;

    public GpuProviderCycle? LatestCycle => Volatile.Read(ref _latestCycle);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_worker is { IsCompleted: false })
            {
                return;
            }

            _cancellation?.Dispose();
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _worker = Task.Run(() => RunAsync(_cancellation.Token), CancellationToken.None);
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
            await StopCoreAsync().ConfigureAwait(false);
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
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal static bool IsAmdVendorId(string? vendorId)
    {
        if (string.IsNullOrWhiteSpace(vendorId))
        {
            return false;
        }

        string normalized = vendorId.Trim();
        if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[2..];
        }

        return string.Equals(normalized, "1002", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ExtractPnpHardwarePrefix(string? pnpString)
    {
        if (string.IsNullOrWhiteSpace(pnpString))
        {
            return null;
        }

        string trimmed = pnpString.Trim().ToUpperInvariant();
        if (!trimmed.StartsWith("PCI\\", StringComparison.Ordinal))
        {
            return null;
        }

        int secondBackslash = trimmed.IndexOf('\\', 4);
        return secondBackslash > 4 ? trimmed[..secondBackslash] : trimmed;
    }

    private async Task StopCoreAsync()
    {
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

        if (ReferenceEquals(worker, _worker))
        {
            _worker = null;
            _cancellation?.Dispose();
            _cancellation = null;
            Volatile.Write(ref _latestCycle, null);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        int retryIndex = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!NativeLibrary.TryLoad(
                    "amdadlx64.dll",
                    typeof(AmdAdlxGpuProvider).Assembly,
                    DllImportSearchPath.System32,
                    out nint module))
            {
                BandDiagnostics.LogRateLimited(
                    "gpu-adlx-absent",
                    "gpu source=adlx unavailable=dll-not-found",
                    TimeSpan.FromHours(1));
                return;
            }

            try
            {
                if (!TryBindExports(
                        module,
                        out AdlxQueryFullVersionFn queryFullVersion,
                        out AdlxInitializeFn initialize,
                        out AdlxTerminateFn terminate))
                {
                    BandDiagnostics.LogRateLimited(
                        "gpu-adlx-exports",
                        "gpu source=adlx unavailable=missing-exports",
                        TimeSpan.FromHours(1));
                    return;
                }

                int verResult = queryFullVersion(out ulong fullVersion);
                if (verResult != AdlxOk || fullVersion == 0)
                {
                    BandDiagnostics.LogRateLimited(
                        "gpu-adlx-version",
                        $"gpu source=adlx unavailable=query-version result={verResult}",
                        TimeSpan.FromMinutes(10));
                    return;
                }

                int initResult = initialize(fullVersion, out nint systemPtr);
                bool ownsLifetime = initResult == AdlxOk;
                if ((initResult != AdlxOk && initResult != AdlxAlreadyInitialized) || systemPtr == nint.Zero)
                {
                    BandDiagnostics.LogRateLimited(
                        "gpu-adlx-init",
                        $"gpu source=adlx unavailable=init result={initResult}",
                        TimeSpan.FromMinutes(10));
                    return;
                }

                try
                {
                    retryIndex = 0;
                    await SampleUntilCancelledAsync(systemPtr, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (ownsLifetime)
                    {
                        try
                        {
                            _ = terminate();
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                BandDiagnostics.LogRateLimited(
                    "gpu-adlx-worker",
                    $"gpu source=adlx error={exception.GetType().Name}",
                    TimeSpan.FromSeconds(30));
            }
            finally
            {
                NativeLibrary.Free(module);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            int delay = RetrySeconds[retryIndex];
            retryIndex = Math.Min(retryIndex + 1, RetrySeconds.Length - 1);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SampleUntilCancelledAsync(nint systemPtr, CancellationToken cancellationToken)
    {
        var getPerfServices = GetSlotDelegate<AdlxGetPerfServicesFn>(systemPtr, 9);
        var getGpus = GetSlotDelegate<AdlxGetGpusFn>(systemPtr, 1);

        int perfHr = getPerfServices(systemPtr, out nint perfPtr);
        if (perfHr != AdlxOk || perfPtr == nint.Zero)
        {
            return;
        }

        try
        {
            var getCurrentGpuMetrics = GetSlotDelegate<AdlxGetCurrentGpuMetricsFn>(perfPtr, 18);
            while (!cancellationToken.IsCancellationRequested)
            {
                long cycleStart = GpuMonotonicClock.GetTimestamp();
                DateTimeOffset sampledAt = DateTimeOffset.UtcNow;
                var samples = new List<GpuProviderSample>();

                if (getGpus(systemPtr, out nint gpuListPtr) == AdlxOk && gpuListPtr != nint.Zero)
                {
                    try
                    {
                        var listSizeFn = GetSlotDelegate<AdlxListSizeFn>(gpuListPtr, 3);
                        var listAtFn = GetSlotDelegate<AdlxGpuListAtFn>(gpuListPtr, 11);
                        uint count = listSizeFn(gpuListPtr);
                        for (uint index = 0; index < count; index++)
                        {
                            if (listAtFn(gpuListPtr, index, out nint gpuPtr) != AdlxOk || gpuPtr == nint.Zero)
                            {
                                continue;
                            }

                            try
                            {
                                if (TryReadGpuSample(
                                        gpuPtr,
                                        (int)index,
                                        perfPtr,
                                        getCurrentGpuMetrics,
                                        sampledAt,
                                        cycleStart,
                                        out GpuProviderSample sample))
                                {
                                    samples.Add(sample);
                                }
                            }
                            finally
                            {
                                ReleaseInterface(gpuPtr);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseInterface(gpuListPtr);
                    }
                }

                if (samples.Count > 0)
                {
                    Volatile.Write(
                        ref _latestCycle,
                        new GpuProviderCycle(
                            GpuTelemetrySource.AmdAdlx,
                            sampledAt,
                            cycleStart,
                            samples));
                }

                TimeSpan elapsed = GpuMonotonicClock.Elapsed(cycleStart, GpuMonotonicClock.GetTimestamp());
                TimeSpan remaining = TimeSpan.FromSeconds(1) - elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ReleaseInterface(perfPtr);
        }
    }

    private static bool TryReadGpuSample(
        nint gpuPtr,
        int index,
        nint perfPtr,
        AdlxGetCurrentGpuMetricsFn getCurrentGpuMetrics,
        DateTimeOffset sampledAt,
        long monotonicTimestamp,
        out GpuProviderSample sample)
    {
        sample = default!;
        var vendorFn = GetSlotDelegate<AdlxGpuStringFn>(gpuPtr, 3);
        string? vendorId = vendorFn(gpuPtr, out nint vendorPtr) == AdlxOk && vendorPtr != nint.Zero
            ? Marshal.PtrToStringAnsi(vendorPtr)
            : null;
        if (!IsAmdVendorId(vendorId))
        {
            return false;
        }

        var nameFn = GetSlotDelegate<AdlxGpuStringFn>(gpuPtr, 7);
        var pnpFn = GetSlotDelegate<AdlxGpuStringFn>(gpuPtr, 9);
        var totalVramFn = GetSlotDelegate<AdlxGpuTotalVramFn>(gpuPtr, 11);
        var uniqueIdFn = GetSlotDelegate<AdlxGpuUniqueIdFn>(gpuPtr, 18);

        string name = nameFn(gpuPtr, out nint namePtr) == AdlxOk && namePtr != nint.Zero
            ? (Marshal.PtrToStringAnsi(namePtr)?.Trim() ?? string.Empty)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "AMD Radeon Graphics";
        }

        string? pnpString = pnpFn(gpuPtr, out nint pnpPtr) == AdlxOk && pnpPtr != nint.Zero
            ? Marshal.PtrToStringAnsi(pnpPtr)?.Trim()
            : null;
        string? hardwarePrefix = ExtractPnpHardwarePrefix(pnpString);
        long? totalVramBytes = totalVramFn(gpuPtr, out uint totalVramMb) == AdlxOk && totalVramMb > 0
            ? GpuSensorSelector.MiBToBytes(totalVramMb)
            : null;
        string stableIdentity = !string.IsNullOrWhiteSpace(pnpString)
            ? pnpString.ToUpperInvariant()
            : uniqueIdFn(gpuPtr, out int uniqueId) == AdlxOk
                ? uniqueId.ToString(CultureInfo.InvariantCulture)
                : index.ToString(CultureInfo.InvariantCulture);

        double? usagePercent = null;
        double? temperatureCelsius = null;
        double? powerWatts = null;
        double? coreClockMhz = null;
        double? memoryClockMhz = null;
        long? usedVramBytes = null;

        if (getCurrentGpuMetrics(perfPtr, gpuPtr, out nint metricsPtr) == AdlxOk && metricsPtr != nint.Zero)
        {
            try
            {
                var usageFn = GetSlotDelegate<AdlxMetricsDoubleFn>(metricsPtr, 4);
                var coreClkFn = GetSlotDelegate<AdlxMetricsIntFn>(metricsPtr, 5);
                var memClkFn = GetSlotDelegate<AdlxMetricsIntFn>(metricsPtr, 6);
                var tempFn = GetSlotDelegate<AdlxMetricsDoubleFn>(metricsPtr, 7);
                var powerFn = GetSlotDelegate<AdlxMetricsDoubleFn>(metricsPtr, 9);
                var tbpFn = GetSlotDelegate<AdlxMetricsDoubleFn>(metricsPtr, 10);
                var vramFn = GetSlotDelegate<AdlxMetricsIntFn>(metricsPtr, 12);

                if (usageFn(metricsPtr, out double rawUsage) == AdlxOk && double.IsFinite(rawUsage))
                {
                    usagePercent = Math.Clamp(rawUsage, 0d, 100d);
                }

                if (tempFn(metricsPtr, out double rawTemp) == AdlxOk &&
                    double.IsFinite(rawTemp) && rawTemp is >= 1d and <= 150d)
                {
                    temperatureCelsius = rawTemp;
                }

                if (tbpFn(metricsPtr, out double rawTbp) == AdlxOk &&
                    double.IsFinite(rawTbp) && rawTbp is >= 0d and <= 2000d)
                {
                    powerWatts = rawTbp;
                }
                else if (powerFn(metricsPtr, out double rawPower) == AdlxOk &&
                         double.IsFinite(rawPower) && rawPower is >= 0d and <= 2000d)
                {
                    powerWatts = rawPower;
                }

                if (coreClkFn(metricsPtr, out int rawCoreClock) == AdlxOk && rawCoreClock > 0)
                {
                    coreClockMhz = rawCoreClock;
                }

                if (memClkFn(metricsPtr, out int rawMemClock) == AdlxOk && rawMemClock > 0)
                {
                    memoryClockMhz = rawMemClock;
                }

                if (vramFn(metricsPtr, out int rawVramMb) == AdlxOk && rawVramMb >= 0)
                {
                    usedVramBytes = GpuSensorSelector.MiBToBytes(rawVramMb);
                }
            }
            finally
            {
                ReleaseInterface(metricsPtr);
            }
        }

        sample = new GpuProviderSample(
            $"adlx:{stableIdentity}",
            index,
            name,
            GpuVendor.Amd,
            GpuTelemetrySource.AmdAdlx,
            hardwarePrefix,
            pnpString,
            null,
            null,
            usagePercent,
            temperatureCelsius,
            usedVramBytes,
            totalVramBytes,
            sampledAt,
            monotonicTimestamp)
        {
            CoreClockMhz = coreClockMhz,
            MemoryClockMhz = memoryClockMhz,
            PowerWatts = powerWatts,
        };
        return true;
    }

    private static bool TryBindExports(
        nint module,
        out AdlxQueryFullVersionFn queryFullVersion,
        out AdlxInitializeFn initialize,
        out AdlxTerminateFn terminate)
    {
        queryFullVersion = null!;
        initialize = null!;
        terminate = null!;

        if (!NativeLibrary.TryGetExport(module, "ADLXQueryFullVersion", out nint qfvPtr) ||
            !NativeLibrary.TryGetExport(module, "ADLXInitialize", out nint initPtr) ||
            !NativeLibrary.TryGetExport(module, "ADLXTerminate", out nint termPtr))
        {
            return false;
        }

        queryFullVersion = Marshal.GetDelegateForFunctionPointer<AdlxQueryFullVersionFn>(qfvPtr);
        initialize = Marshal.GetDelegateForFunctionPointer<AdlxInitializeFn>(initPtr);
        terminate = Marshal.GetDelegateForFunctionPointer<AdlxTerminateFn>(termPtr);
        return true;
    }

    private static TDelegate GetSlotDelegate<TDelegate>(nint comPtr, int vtableSlot) where TDelegate : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        nint methodPtr = Marshal.ReadIntPtr(vtable, vtableSlot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static void ReleaseInterface(nint interfacePtr)
    {
        if (interfacePtr == nint.Zero)
        {
            return;
        }

        try
        {
            var release = GetSlotDelegate<AdlxReleaseFn>(interfacePtr, 1);
            _ = release(interfacePtr);
        }
        catch
        {
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxQueryFullVersionFn(out ulong fullVersion);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxInitializeFn(ulong version, out nint ppSystem);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlxTerminateFn();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxReleaseFn(nint pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGetGpusFn(nint pThis, out nint ppGpus);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGetPerfServicesFn(nint pThis, out nint ppPerfServices);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AdlxListSizeFn(nint pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGpuListAtFn(nint pThis, uint location, out nint ppItem);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGpuStringFn(nint pThis, out nint ppStr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGpuTotalVramFn(nint pThis, out uint vramMb);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGpuUniqueIdFn(nint pThis, out int uniqueId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxGetCurrentGpuMetricsFn(nint pThis, nint pGpu, out nint ppMetrics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxMetricsDoubleFn(nint pThis, out double data);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AdlxMetricsIntFn(nint pThis, out int data);
}
