using System.Diagnostics;

namespace SysMonitor.Services;

internal enum GpuVendor
{
    Nvidia,
    Amd,
    Intel,
    Unknown,
}

internal enum GpuTelemetrySource
{
    NvidiaSmi,
    AmdAdlx,
    WindowsWddm,
    LibreHardwareMonitor,
}

internal sealed record GpuProviderSample(
    string StableId,
    int Index,
    string Name,
    GpuVendor Vendor,
    GpuTelemetrySource Source,
    string? HardwareId,
    string? PnpDeviceId,
    string? PciBusId,
    string? Uuid,
    double? UsagePercent,
    double? TemperatureCelsius,
    long? DedicatedMemoryUsedBytes,
    long? DedicatedMemoryTotalBytes,
    DateTimeOffset SampledAt,
    long MonotonicTimestamp)
{
    internal double? CoreClockMhz { get; init; }
    internal double? MemoryClockMhz { get; init; }
    internal double? PowerWatts { get; init; }
}

internal sealed class GpuProviderCycle
{
    internal GpuProviderCycle(
        GpuTelemetrySource source,
        DateTimeOffset sampledAt,
        long monotonicTimestamp,
        IEnumerable<GpuProviderSample> samples)
    {
        Source = source;
        SampledAt = sampledAt;
        MonotonicTimestamp = monotonicTimestamp;
        Samples = samples.ToArray();
    }

    internal GpuTelemetrySource Source { get; }
    internal DateTimeOffset SampledAt { get; }
    internal long MonotonicTimestamp { get; }
    internal IReadOnlyList<GpuProviderSample> Samples { get; }
}

internal interface IGpuTelemetryProvider : IAsyncDisposable
{
    GpuProviderCycle? LatestCycle { get; }
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
}

internal static class GpuMonotonicClock
{
    internal static long GetTimestamp() => Stopwatch.GetTimestamp();

    internal static TimeSpan Elapsed(long start, long end) =>
        TimeSpan.FromSeconds((end - start) / (double)Stopwatch.Frequency);
}

internal static class GpuPnpIdentity
{
    internal static string? GetPciHardwareId(string? pnpId)
    {
        string? id = pnpId?.Trim();
        if (id?.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        int instanceSeparator = id.IndexOf('\\', 4);
        return (instanceSeparator >= 0 ? id[..instanceSeparator] : id).ToUpperInvariant();
    }

    internal static string? GetInstanceId(string? pnpId)
    {
        string? id = pnpId?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        // Windows instance IDs have enumerator\device\instance components.
        // A PCI hardware ID or a lone PCI device number identifies a model only.
        int first = id.IndexOf('\\');
        int second = first > 0 ? id.IndexOf('\\', first + 1) : -1;
        return second > first + 1 && second < id.Length - 1 ? id : null;
    }
}
