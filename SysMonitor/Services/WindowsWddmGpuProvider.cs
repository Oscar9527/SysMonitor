using System.Globalization;
using System.Runtime.InteropServices;

namespace SysMonitor.Services;

/// <summary>
/// Pure user-mode WDDM GPU telemetry provider backed by DXGI adapter enumeration
/// and Windows PDH GPU Engine / GPU Adapter Memory counters. Works on AMD, Intel,
/// and NVIDIA GPUs with zero kernel drivers or game injection.
/// </summary>
internal sealed class WindowsWddmGpuProvider : IGpuTelemetryProvider
{
    private const uint DxgiAdapterFlagSoftware = 0x2;
    private const uint VendorIdAmd = 0x1002;
    private const uint VendorIdNvidia = 0x10DE;
    private const uint VendorIdIntel = 0x8086;
    private const uint VendorIdMicrosoft = 0x1414;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const int PdhRefreshEveryCycles = 15;
    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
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

    internal static GpuVendor MapVendor(uint vendorId) => vendorId switch
    {
        VendorIdAmd => GpuVendor.Amd,
        VendorIdNvidia => GpuVendor.Nvidia,
        VendorIdIntel => GpuVendor.Intel,
        _ => GpuVendor.Unknown,
    };

    internal static string FormatLuidKey(int highPart, uint lowPart) =>
        $"luid_0x{highPart:X8}_0x{lowPart:X8}".ToUpperInvariant();

    internal static string FormatHardwarePrefix(uint vendorId, uint deviceId, uint subSysId, uint revision) =>
        $"PCI\\VEN_{vendorId:X4}&DEV_{deviceId:X4}&SUBSYS_{subSysId:X8}&REV_{revision:X2}";

    internal static bool TryParseLuidKey(string instanceName, out string luidKey)
    {
        luidKey = string.Empty;
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            return false;
        }

        int start = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return false;
        }

        // Format: luid_0x00000000_0x00012491...
        int firstSep = instanceName.IndexOf('_', start + 5);
        if (firstSep < 0)
        {
            return false;
        }

        int end = instanceName.IndexOf('_', firstSep + 1);
        string raw = end > firstSep
            ? instanceName[start..end]
            : instanceName[start..];
        if (raw.Length < 10)
        {
            return false;
        }

        luidKey = raw.ToUpperInvariant();
        return true;
    }

    internal static bool TryParseLuidAndEngineKey(
        string instanceName,
        out string luidKey,
        out string engineKey)
    {
        luidKey = string.Empty;
        engineKey = string.Empty;
        if (!TryParseLuidKey(instanceName, out luidKey))
        {
            return false;
        }

        int engIndex = instanceName.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
        if (engIndex < 0)
        {
            engineKey = luidKey;
            return true;
        }

        int physIndex = instanceName.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
        string suffix = physIndex >= 0 && physIndex < engIndex
            ? instanceName[physIndex..]
            : instanceName[engIndex..];
        engineKey = $"{luidKey}{suffix.ToUpperInvariant()}";
        return true;
    }

    internal static Dictionary<string, double> AggregateEngineUsageByLuid(
        IEnumerable<KeyValuePair<string, double>> samples)
    {
        var engineSums = new Dictionary<string, (string Luid, double Sum)>(StringComparer.Ordinal);
        foreach ((string instanceName, double rawValue) in samples)
        {
            if (!double.IsFinite(rawValue) || rawValue < 0d)
            {
                continue;
            }

            if (!TryParseLuidAndEngineKey(instanceName, out string luidKey, out string engineKey))
            {
                continue;
            }

            if (engineSums.TryGetValue(engineKey, out (string Luid, double Sum) existing))
            {
                engineSums[engineKey] = (existing.Luid, existing.Sum + rawValue);
            }
            else
            {
                engineSums[engineKey] = (luidKey, rawValue);
            }
        }

        var luidMax = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach ((string luid, double sum) in engineSums.Values)
        {
            double clamped = Math.Clamp(sum, 0d, 100d);
            if (!luidMax.TryGetValue(luid, out double current) || clamped > current)
            {
                luidMax[luid] = clamped;
            }
        }

        return luidMax;
    }

    internal static Dictionary<string, long> ParseMemoryUsedByLuid(
        IEnumerable<KeyValuePair<string, double>> samples)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach ((string instanceName, double rawBytes) in samples)
        {
            if (!double.IsFinite(rawBytes) || rawBytes < 0d)
            {
                continue;
            }

            if (!TryParseLuidKey(instanceName, out string luidKey))
            {
                continue;
            }

            long bytes = rawBytes >= long.MaxValue
                ? long.MaxValue
                : (long)Math.Round(rawBytes, MidpointRounding.AwayFromZero);
            if (!result.TryGetValue(luidKey, out long existing) || bytes > existing)
            {
                result[luidKey] = bytes;
            }
        }

        return result;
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
            try
            {
                await SampleLoopAsync(cancellationToken).ConfigureAwait(false);
                retryIndex = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                BandDiagnostics.LogRateLimited(
                    "gpu-wddm-worker",
                    $"gpu source=wddm error={exception.GetType().Name}",
                    TimeSpan.FromSeconds(30));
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

    private async Task SampleLoopAsync(CancellationToken cancellationToken)
    {
        PdhSession? activePdh = PdhSession.TryOpen();
        PdhSession? stagingPdh = null;
        int cycleCount = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                long cycleStart = GpuMonotonicClock.GetTimestamp();
                DateTimeOffset sampledAt = DateTimeOffset.UtcNow;

                List<DxgiAdapterInfo> adapters = EnumerateHardwareAdapters();
                Dictionary<string, double> usageByLuid = new(StringComparer.Ordinal);
                Dictionary<string, long> memoryByLuid = new(StringComparer.Ordinal);

                if (activePdh is not null)
                {
                    if (activePdh.TryCollect(out List<KeyValuePair<string, double>> engSamples, out List<KeyValuePair<string, double>> memSamples))
                    {
                        usageByLuid = AggregateEngineUsageByLuid(engSamples);
                        memoryByLuid = ParseMemoryUsedByLuid(memSamples);
                    }
                    else
                    {
                        activePdh.Dispose();
                        activePdh = PdhSession.TryOpen();
                    }
                }
                else
                {
                    activePdh = PdhSession.TryOpen();
                }

                List<GpuProviderSample> samples = BuildSamples(
                    adapters,
                    usageByLuid,
                    memoryByLuid,
                    sampledAt,
                    cycleStart);

                Volatile.Write(
                    ref _latestCycle,
                    new GpuProviderCycle(
                        GpuTelemetrySource.WindowsWddm,
                        sampledAt,
                        cycleStart,
                        samples));

                // Stage a fresh PDH wildcard query periodically so newly launched
                // processes are included on the next tick without losing a sample.
                cycleCount++;
                if (stagingPdh is not null)
                {
                    activePdh?.Dispose();
                    activePdh = stagingPdh;
                    stagingPdh = null;
                }
                else if (cycleCount % PdhRefreshEveryCycles == 0)
                {
                    stagingPdh = PdhSession.TryOpen();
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
            stagingPdh?.Dispose();
            activePdh?.Dispose();
        }
    }

    internal static List<GpuProviderSample> BuildSamples(
        IReadOnlyList<DxgiAdapterInfo> adapters,
        IReadOnlyDictionary<string, double> usageByLuid,
        IReadOnlyDictionary<string, long> memoryByLuid,
        DateTimeOffset sampledAt,
        long monotonicTimestamp)
    {
        if (adapters.Count == 0)
        {
            return new List<GpuProviderSample>();
        }

        // DXGI can enumerate duplicate phantom adapters sharing the same PCI HardwareId
        // where only the primary LUID appears in PDH WDDM counters.
        var hardwareIdsWithPdh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DxgiAdapterInfo adapter in adapters)
        {
            if (usageByLuid.ContainsKey(adapter.LuidKey) || memoryByLuid.ContainsKey(adapter.LuidKey))
            {
                hardwareIdsWithPdh.Add(adapter.HardwarePrefix);
            }
        }

        var samples = new List<GpuProviderSample>(adapters.Count);
        int outputIndex = 0;
        foreach (DxgiAdapterInfo adapter in adapters)
        {
            bool hasPdh = usageByLuid.ContainsKey(adapter.LuidKey) || memoryByLuid.ContainsKey(adapter.LuidKey);
            if (!hasPdh && hardwareIdsWithPdh.Contains(adapter.HardwarePrefix))
            {
                continue;
            }

            double? usage = usageByLuid.TryGetValue(adapter.LuidKey, out double engUsage)
                ? engUsage
                : memoryByLuid.ContainsKey(adapter.LuidKey)
                    ? 0d
                    : null;
            long? usedBytes = memoryByLuid.TryGetValue(adapter.LuidKey, out long memUsed)
                ? memUsed
                : null;
            long? totalBytes = adapter.DedicatedVideoMemoryBytes > 0
                ? adapter.DedicatedVideoMemoryBytes
                : null;

            samples.Add(new GpuProviderSample(
                $"wddm:{adapter.LuidKey}",
                outputIndex++,
                adapter.Name,
                adapter.Vendor,
                GpuTelemetrySource.WindowsWddm,
                adapter.HardwarePrefix,
                null,
                null,
                null,
                usage,
                null,
                usedBytes,
                totalBytes,
                sampledAt,
                monotonicTimestamp));
        }

        return samples;
    }

    private static List<DxgiAdapterInfo> EnumerateHardwareAdapters()
    {
        var result = new List<DxgiAdapterInfo>();
        int hr = CreateDXGIFactory1(in IidDxgiFactory1, out nint factoryPtr);
        if (hr < 0 || factoryPtr == nint.Zero)
        {
            return result;
        }

        try
        {
            nint factoryVtbl = Marshal.ReadIntPtr(factoryPtr);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Fn>(
                Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size));

            for (uint index = 0; ; index++)
            {
                int enumHr = enumAdapters1(factoryPtr, index, out nint adapterPtr);
                if (enumHr != 0 || adapterPtr == nint.Zero)
                {
                    break;
                }

                try
                {
                    nint adapterVtbl = Marshal.ReadIntPtr(adapterPtr);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Fn>(
                        Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size));
                    if (getDesc1(adapterPtr, out DxgiAdapterDesc1 desc) < 0)
                    {
                        continue;
                    }

                    if ((desc.Flags & DxgiAdapterFlagSoftware) != 0 ||
                        desc.VendorId == 0 ||
                        desc.VendorId == VendorIdMicrosoft)
                    {
                        continue;
                    }

                    string name = string.IsNullOrWhiteSpace(desc.Description)
                        ? "Graphics adapter"
                        : desc.Description.Trim();
                    long dedicatedBytes = (long)Math.Min((ulong)desc.DedicatedVideoMemory, (ulong)long.MaxValue);
                    result.Add(new DxgiAdapterInfo(
                        name,
                        MapVendor(desc.VendorId),
                        FormatHardwarePrefix(desc.VendorId, desc.DeviceId, desc.SubSysId, desc.Revision),
                        FormatLuidKey(desc.AdapterLuidHigh, desc.AdapterLuidLow),
                        dedicatedBytes));
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }

        return result;
    }

    internal readonly record struct DxgiAdapterInfo(
        string Name,
        GpuVendor Vendor,
        string HardwarePrefix,
        string LuidKey,
        long DedicatedVideoMemoryBytes);

    private sealed class PdhSession : IDisposable
    {
        private nint _query;
        private nint _gpuEngineCounter;
        private nint _gpuMemoryCounter;

        private PdhSession(nint query, nint gpuEngineCounter, nint gpuMemoryCounter)
        {
            _query = query;
            _gpuEngineCounter = gpuEngineCounter;
            _gpuMemoryCounter = gpuMemoryCounter;
        }

        internal static PdhSession? TryOpen()
        {
            if (PdhOpenQueryW(null, nint.Zero, out nint query) != 0 || query == nint.Zero)
            {
                return null;
            }

            if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", nint.Zero, out nint engineCounter) != 0 ||
                PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", nint.Zero, out nint memoryCounter) != 0)
            {
                _ = PdhCloseQuery(query);
                return null;
            }

            // Prime the rate-based utilization counter cleanly.
            _ = PdhCollectQueryData(query);
            return new PdhSession(query, engineCounter, memoryCounter);
        }

        internal bool TryCollect(
            out List<KeyValuePair<string, double>> engineSamples,
            out List<KeyValuePair<string, double>> memorySamples)
        {
            engineSamples = new List<KeyValuePair<string, double>>();
            memorySamples = new List<KeyValuePair<string, double>>();
            if (_query == nint.Zero || PdhCollectQueryData(_query) != 0)
            {
                return false;
            }

            engineSamples = ReadCounterArray(_gpuEngineCounter);
            memorySamples = ReadCounterArray(_gpuMemoryCounter);
            return true;
        }

        private static List<KeyValuePair<string, double>> ReadCounterArray(nint counter)
        {
            var items = new List<KeyValuePair<string, double>>();
            uint bufferSize = 0;
            uint itemCount = 0;
            uint status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, nint.Zero);
            if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
            {
                return items;
            }

            nint buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
                if (status != 0)
                {
                    return items;
                }

                int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
                for (int index = 0; index < (int)itemCount; index++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(buffer + index * itemSize);
                    if (item.FmtValue.CStatus is 0 or 1)
                    {
                        string? name = Marshal.PtrToStringUni(item.NamePtr);
                        if (!string.IsNullOrEmpty(name))
                        {
                            items.Add(new KeyValuePair<string, double>(name, item.FmtValue.DoubleValue));
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return items;
        }

        public void Dispose()
        {
            nint query = Interlocked.Exchange(ref _query, nint.Zero);
            _gpuEngineCounter = nint.Zero;
            _gpuMemoryCounter = nint.Zero;
            if (query != nint.Zero)
            {
                _ = PdhCloseQuery(query);
            }
        }
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(nint pThis, uint adapter, out nint ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Fn(nint pThis, out DxgiAdapterDesc1 pDesc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        nint itemBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public uint Padding;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public nint NamePtr;
        public PdhFmtCounterValue FmtValue;
    }
}
