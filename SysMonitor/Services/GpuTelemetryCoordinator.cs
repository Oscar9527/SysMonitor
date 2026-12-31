using System.Diagnostics;
using SysMonitor.Models;

namespace SysMonitor.Services;

internal sealed class GpuTelemetryCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan NvidiaSmiFreshness = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan AmdAdlxFreshness = TimeSpan.FromSeconds(3.0);
    private static readonly TimeSpan WindowsWddmFreshness = TimeSpan.FromSeconds(3.0);
    private static readonly TimeSpan LibreHardwareMonitorFreshness = TimeSpan.FromSeconds(3.5);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _readGate = new();
    private readonly IGpuTelemetryProvider _nvidiaSmi;
    private readonly IGpuTelemetryProvider _amdAdlx;
    private readonly IGpuTelemetryProvider _windowsWddm;
    private readonly IGpuTelemetryProvider _libreHardwareMonitor;
    private readonly IGpuTelemetryProvider[] _providers;
    private readonly Dictionary<GpuTelemetrySource, GpuProviderCycle> _acceptedCycles = new();
    private string? _currentStableId;
    private string? _challengerStableId;
    private string? _loggedSelectionKey;
    private int _challengerTicks;
    private bool _started;
    private bool _disposed;

    internal GpuTelemetryCoordinator()
        : this(enableLibreHardwareMonitor: true)
    {
    }

    internal GpuTelemetryCoordinator(bool enableLibreHardwareMonitor)
        : this(
            new NvidiaSmiGpuProvider(),
            new AmdAdlxGpuProvider(),
            new WindowsWddmGpuProvider(),
            enableLibreHardwareMonitor
                ? new LibreHardwareMonitorGpuProvider()
                : DisabledGpuTelemetryProvider.Instance)
    {
    }

    internal GpuTelemetryCoordinator(
        IGpuTelemetryProvider nvidiaSmi,
        IGpuTelemetryProvider libreHardwareMonitor)
        : this(
            nvidiaSmi,
            DisabledGpuTelemetryProvider.Instance,
            DisabledGpuTelemetryProvider.Instance,
            libreHardwareMonitor)
    {
    }

    internal GpuTelemetryCoordinator(
        IGpuTelemetryProvider nvidiaSmi,
        IGpuTelemetryProvider amdAdlx,
        IGpuTelemetryProvider windowsWddm,
        IGpuTelemetryProvider libreHardwareMonitor)
    {
        _nvidiaSmi = nvidiaSmi;
        _amdAdlx = amdAdlx;
        _windowsWddm = windowsWddm;
        _libreHardwareMonitor = libreHardwareMonitor;
        _providers = [_nvidiaSmi, _amdAdlx, _windowsWddm, _libreHardwareMonitor];
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            var started = new List<IGpuTelemetryProvider>(_providers.Length);
            try
            {
                foreach (IGpuTelemetryProvider provider in _providers)
                {
                    await provider.StartAsync(cancellationToken).ConfigureAwait(false);
                    started.Add(provider);
                }
            }
            catch
            {
                for (int index = started.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        await started[index].StopAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                throw;
            }

            _started = true;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal async Task StopAsync()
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

    internal GpuSnapshot? Read() => Read(GpuMonotonicClock.GetTimestamp());

    internal GpuSnapshot? Read(long nowTimestamp)
    {
        GpuProviderSample? selected;
        lock (_readGate)
        {
            foreach (IGpuTelemetryProvider provider in _providers)
            {
                AcceptNewest(provider.LatestCycle);
            }

            GpuProviderCycle? nvidiaCycle = FreshCycle(
                GpuTelemetrySource.NvidiaSmi,
                nowTimestamp,
                NvidiaSmiFreshness);
            GpuProviderCycle? adlxCycle = FreshCycle(
                GpuTelemetrySource.AmdAdlx,
                nowTimestamp,
                AmdAdlxFreshness);
            GpuProviderCycle? wddmCycle = FreshCycle(
                GpuTelemetrySource.WindowsWddm,
                nowTimestamp,
                WindowsWddmFreshness);
            GpuProviderCycle? lhmCycle = FreshCycle(
                GpuTelemetrySource.LibreHardwareMonitor,
                nowTimestamp,
                LibreHardwareMonitorFreshness);

            IReadOnlyList<GpuProviderSample> candidates = BuildCandidates(
                nvidiaCycle,
                adlxCycle,
                wddmCycle,
                lhmCycle);
            selected = Select(candidates);
            if (selected is not null)
            {
                LogSelection(selected);
            }
        }

        return selected is null
            ? null
            : new GpuSnapshot(
                selected.Index,
                selected.Name,
                Finite(selected.UsagePercent),
                Finite(selected.TemperatureCelsius),
                NonNegative(selected.DedicatedMemoryUsedBytes),
                NonNegative(selected.DedicatedMemoryTotalBytes),
                selected.SampledAt)
            {
                CoreClockMhz = Finite(selected.CoreClockMhz),
                MemoryClockMhz = Finite(selected.MemoryClockMhz),
                PowerWatts = Finite(selected.PowerWatts),
            };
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
            try
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                foreach (IGpuTelemetryProvider provider in _providers)
                {
                    try
                    {
                        await provider.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        if (!_started)
        {
            return;
        }

        try
        {
            foreach (IGpuTelemetryProvider provider in _providers)
            {
                try
                {
                    await provider.StopAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
        finally
        {
            lock (_readGate)
            {
                _acceptedCycles.Clear();
                ResetSelection();
            }

            _started = false;
        }
    }

    private void AcceptNewest(GpuProviderCycle? cycle)
    {
        if (cycle is null)
        {
            return;
        }

        if (_acceptedCycles.TryGetValue(cycle.Source, out GpuProviderCycle? accepted) &&
            cycle.MonotonicTimestamp <= accepted.MonotonicTimestamp)
        {
            if (cycle.MonotonicTimestamp < accepted.MonotonicTimestamp)
            {
                BandDiagnostics.LogRateLimited(
                    $"gpu-out-of-order-{cycle.Source}",
                    $"gpu source={cycle.Source} rejected=out-of-order",
                    TimeSpan.FromSeconds(30));
            }

            return;
        }

        _acceptedCycles[cycle.Source] = cycle;
    }

    private GpuProviderCycle? FreshCycle(
        GpuTelemetrySource source,
        long nowTimestamp,
        TimeSpan freshness)
    {
        if (!_acceptedCycles.TryGetValue(source, out GpuProviderCycle? cycle))
        {
            return null;
        }

        TimeSpan age = GpuMonotonicClock.Elapsed(cycle.MonotonicTimestamp, nowTimestamp);
        return age >= TimeSpan.Zero && age <= freshness ? cycle : null;
    }

    private static IReadOnlyList<GpuProviderSample> BuildCandidates(
        GpuProviderCycle? nvidiaCycle,
        GpuProviderCycle? adlxCycle,
        GpuProviderCycle? wddmCycle,
        GpuProviderCycle? lhmCycle)
    {
        var candidates = new List<GpuProviderSample>();
        GpuProviderSample[] nvidiaSamples = nvidiaCycle?.Samples
            .Where(sample => sample.Vendor == GpuVendor.Nvidia)
            .ToArray() ?? Array.Empty<GpuProviderSample>();
        GpuProviderSample[] adlxSamples = adlxCycle?.Samples
            .Where(sample => sample.Vendor == GpuVendor.Amd)
            .ToArray() ?? Array.Empty<GpuProviderSample>();
        IReadOnlyList<GpuProviderSample> wddmSamples = wddmCycle?.Samples ??
                                          Array.Empty<GpuProviderSample>();
        IReadOnlyList<GpuProviderSample> lhmSamples = lhmCycle?.Samples ??
                                         Array.Empty<GpuProviderSample>();

        foreach (GpuProviderSample sample in nvidiaSamples)
        {
            GpuProviderSample merged = FillFromMatching(sample, nvidiaSamples, lhmSamples);
            merged = FillFromMatching(merged, nvidiaSamples, wddmSamples);
            candidates.Add(merged);
        }

        foreach (GpuProviderSample sample in adlxSamples)
        {
            GpuProviderSample merged = FillFromMatching(sample, adlxSamples, lhmSamples);
            merged = FillFromMatching(merged, adlxSamples, wddmSamples);
            candidates.Add(merged);
        }

        var retainedLhm = new List<GpuProviderSample>();
        foreach (GpuProviderSample sample in lhmSamples)
        {
            if (HasHigherPriorityOwner(sample, lhmSamples, nvidiaSamples) ||
                HasHigherPriorityOwner(sample, lhmSamples, adlxSamples))
            {
                continue;
            }

            retainedLhm.Add(sample);
            candidates.Add(FillFromMatching(sample, lhmSamples, wddmSamples));
        }

        foreach (GpuProviderSample sample in wddmSamples)
        {
            if (!HasHigherPriorityOwner(sample, wddmSamples, nvidiaSamples) &&
                !HasHigherPriorityOwner(sample, wddmSamples, adlxSamples) &&
                !HasHigherPriorityOwner(sample, wddmSamples, retainedLhm))
            {
                candidates.Add(sample);
            }
        }

        return candidates;
    }

    private static GpuProviderSample FillFromMatching(
        GpuProviderSample primary,
        IReadOnlyList<GpuProviderSample> primaryGroup,
        IReadOnlyList<GpuProviderSample> secondaries)
    {
        GpuProviderSample? match = FindMatchingAdapter(primary, primaryGroup, secondaries);
        return match is null ? primary : FillMissing(primary, match);
    }

    private static GpuProviderSample? FindMatchingAdapter(
        GpuProviderSample sample,
        IReadOnlyList<GpuProviderSample> ownSource,
        IReadOnlyList<GpuProviderSample> otherSource)
    {
        GpuProviderSample? exactMatch = null;
        foreach (GpuProviderSample other in otherSource)
        {
            if (!HasExactComparableIdentity(sample, other))
            {
                continue;
            }

            if (exactMatch is not null)
            {
                return null;
            }

            exactMatch = other;
        }

        if (exactMatch is not null)
        {
            return ownSource.Count(other => HasExactComparableIdentity(other, exactMatch)) == 1
                ? exactMatch
                : null;
        }

        // A PCI hardware ID is a model, not an instance. Use it only when the
        // model is unique on both sides and no stronger identity disagrees.
        if (ownSource.Count(other => HasSameHardwareId(sample, other)) != 1)
        {
            return null;
        }

        GpuProviderSample? hardwareMatch = null;
        foreach (GpuProviderSample other in otherSource)
        {
            if (!HasSameHardwareId(sample, other))
            {
                continue;
            }

            if (hardwareMatch is not null || HasConflictingIdentity(sample, other))
            {
                return null;
            }

            hardwareMatch = other;
        }

        return hardwareMatch;
    }

    private static bool HasHigherPriorityOwner(
        GpuProviderSample sample,
        IReadOnlyList<GpuProviderSample> ownSource,
        IReadOnlyList<GpuProviderSample> higherSource)
    {
        if (FindMatchingAdapter(sample, ownSource, higherSource) is not null)
        {
            return true;
        }

        // Keep the existing priority for samples that cannot be distinguished
        // (e.g. nvidia-smi has a bus address but WDDM only reports a model).
        // Never let it mask a provably different adapter of the same vendor.
        foreach (GpuProviderSample higher in higherSource)
        {
            if (sample.Vendor != higher.Vendor || sample.Vendor == GpuVendor.Unknown ||
                HasConflictingIdentity(sample, higher) || HasDifferentPciHardwareId(sample, higher))
            {
                continue;
            }

            // A single model-level record cannot own multiple distinct LUIDs.
            // Keep measured adapters separate rather than borrowing sensors.
            if (sample.Source == GpuTelemetrySource.WindowsWddm &&
                Finite(sample.UsagePercent) is not null &&
                (Finite(higher.UsagePercent) is null ||
                 ownSource.Count(other => HasSameHardwareId(sample, other)) > 1))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private GpuProviderSample? Select(IReadOnlyList<GpuProviderSample> candidates)
    {
        if (candidates.Count == 0)
        {
            ResetSelection();
            return null;
        }

        GpuProviderSample? current = _currentStableId is null
            ? null
            : candidates.FirstOrDefault(
                sample => string.Equals(sample.StableId, _currentStableId, StringComparison.Ordinal));
        GpuProviderSample? bestWithUsage = candidates
            .Where(sample => Finite(sample.UsagePercent) is not null)
            .OrderByDescending(sample => sample.UsagePercent!.Value)
            .ThenBy(sample => sample.StableId, StringComparer.Ordinal)
            .FirstOrDefault();

        if (current is null)
        {
            GpuProviderSample selected = bestWithUsage ?? candidates
                .OrderBy(sample => sample.StableId, StringComparer.Ordinal)
                .First();
            SetCurrent(selected.StableId);
            return selected;
        }

        if (bestWithUsage is null)
        {
            ClearChallenger();
            return current;
        }

        double? currentUsage = Finite(current.UsagePercent);
        if (currentUsage is null)
        {
            SetCurrent(bestWithUsage.StableId);
            return bestWithUsage;
        }

        if (string.Equals(bestWithUsage.StableId, current.StableId, StringComparison.Ordinal) ||
            bestWithUsage.UsagePercent!.Value < currentUsage.Value + 5d)
        {
            ClearChallenger();
            return current;
        }

        if (string.Equals(_challengerStableId, bestWithUsage.StableId, StringComparison.Ordinal))
        {
            _challengerTicks++;
        }
        else
        {
            _challengerStableId = bestWithUsage.StableId;
            _challengerTicks = 1;
        }

        if (_challengerTicks < 2)
        {
            return current;
        }

        SetCurrent(bestWithUsage.StableId);
        return bestWithUsage;
    }

    private static bool HasExactComparableIdentity(
        GpuProviderSample first,
        GpuProviderSample second)
    {
        return first.Vendor == second.Vendor && !HasConflictingIdentity(first, second) &&
               (EqualPresent(first.Uuid, second.Uuid) ||
                EqualPresent(first.PciBusId, second.PciBusId) ||
                EqualPresent(ComparablePnpId(first), ComparablePnpId(second)));
    }

    private static bool HasConflictingIdentity(GpuProviderSample first, GpuProviderSample second) =>
        DifferentPresent(first.Uuid, second.Uuid) ||
        DifferentPresent(first.PciBusId, second.PciBusId) ||
        DifferentPresent(ComparablePnpId(first), ComparablePnpId(second));

    private static string? ComparablePnpId(GpuProviderSample sample) =>
        GpuPnpIdentity.GetInstanceId(sample.PnpDeviceId);

    private static bool HasSameHardwareId(GpuProviderSample first, GpuProviderSample second) =>
        first.Vendor == second.Vendor && EqualPresent(first.HardwareId, second.HardwareId);

    private static bool HasDifferentPciHardwareId(GpuProviderSample first, GpuProviderSample second) =>
        first.HardwareId?.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) == true &&
        second.HardwareId?.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) == true &&
        DifferentPresent(first.HardwareId, second.HardwareId);

    private static bool EqualPresent(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) &&
        !string.IsNullOrWhiteSpace(second) &&
        string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool DifferentPresent(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        !EqualPresent(first, second);

    private static GpuProviderSample FillMissing(
        GpuProviderSample primary,
        GpuProviderSample secondary) => primary with
    {
        UsagePercent = Finite(primary.UsagePercent) ?? secondary.UsagePercent,
        TemperatureCelsius = Finite(primary.TemperatureCelsius) ?? secondary.TemperatureCelsius,
        DedicatedMemoryUsedBytes = NonNegative(primary.DedicatedMemoryUsedBytes) ?? secondary.DedicatedMemoryUsedBytes,
        DedicatedMemoryTotalBytes = NonNegative(primary.DedicatedMemoryTotalBytes) ?? secondary.DedicatedMemoryTotalBytes,
        CoreClockMhz = Finite(primary.CoreClockMhz) ?? secondary.CoreClockMhz,
        MemoryClockMhz = Finite(primary.MemoryClockMhz) ?? secondary.MemoryClockMhz,
        PowerWatts = Finite(primary.PowerWatts) ?? secondary.PowerWatts,
    };

    private static double? Finite(double? value) =>
        value is { } actual && double.IsFinite(actual) ? actual : null;

    private static long? NonNegative(long? value) => value is >= 0 ? value : null;

    private void LogSelection(GpuProviderSample selected)
    {
        string key = $"{selected.Source}:{selected.StableId}";
        if (string.Equals(_loggedSelectionKey, key, StringComparison.Ordinal))
        {
            return;
        }

        _loggedSelectionKey = key;
        string usage = Finite(selected.UsagePercent) is { } usageValue
            ? usageValue.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
            : "unknown";
        string temperature = Finite(selected.TemperatureCelsius) is { } temperatureValue
            ? temperatureValue.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
            : "unknown";
        BandDiagnostics.Log(
            $"gpu selected source={selected.Source} vendor={selected.Vendor} " +
            $"device=\"{selected.Name}\" usage={usage}% coreTemp={temperature}C");
    }

    private void SetCurrent(string stableId)
    {
        _currentStableId = stableId;
        ClearChallenger();
    }

    private void ClearChallenger()
    {
        _challengerStableId = null;
        _challengerTicks = 0;
    }

    private void ResetSelection()
    {
        _currentStableId = null;
        _loggedSelectionKey = null;
        ClearChallenger();
    }

    private sealed class DisabledGpuTelemetryProvider : IGpuTelemetryProvider
    {
        internal static DisabledGpuTelemetryProvider Instance { get; } = new();

        public GpuProviderCycle? LatestCycle => null;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
