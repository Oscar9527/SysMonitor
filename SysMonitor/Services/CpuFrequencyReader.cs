using System.Runtime.InteropServices;

namespace SysMonitor.Services;

internal sealed class CpuFrequencyReader : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtNoCap100 = 0x00008000; // Processor performance can exceed nominal clock.
    private readonly object _gate = new();
    private nint _pdhQuery;
    private nint _perfCounter;
    private bool _pdhInitAttempted;
    private bool _disposed;

    internal double? ReadCurrentMhz()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        int processorCount = Math.Max(1, Environment.ProcessorCount);
        int structureSize = Marshal.SizeOf<ProcessorPowerInformation>();
        int bufferSize;
        try
        {
            bufferSize = checked(processorCount * structureSize);
        }
        catch (OverflowException)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            // Zero-fill so partial writes (e.g., multi-group systems) leave trailing CurrentMhz == 0.
            int offset = 0;
            for (; offset + sizeof(long) <= bufferSize; offset += sizeof(long))
            {
                Marshal.WriteInt64(buffer, offset, 0);
            }

            for (; offset < bufferSize; offset++)
            {
                Marshal.WriteByte(buffer, offset, 0);
            }

            uint status = CallNtPowerInformation(
                PowerInformationLevel.ProcessorInformation,
                IntPtr.Zero,
                0,
                buffer,
                (uint)bufferSize);
            if (status != 0)
            {
                return null;
            }

            var maxMhz = new uint[processorCount];
            var currentMhz = new uint[processorCount];
            for (int index = 0; index < processorCount; index++)
            {
                IntPtr entry = IntPtr.Add(buffer, index * structureSize);
                ProcessorPowerInformation info = Marshal.PtrToStructure<ProcessorPowerInformation>(entry);
                maxMhz[index] = info.MaxMhz;
                currentMhz[index] = info.CurrentMhz;
            }

            double? perfPercent = ReadProcessorPerformancePercent();
            return ComputeEffectiveMhz(maxMhz, currentMhz, perfPercent);
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static double? ComputeEffectiveMhz(
        IEnumerable<uint> maxMhz,
        IEnumerable<uint> currentMhz,
        double? processorPerformancePercent)
    {
        if (processorPerformancePercent is double perf &&
            double.IsFinite(perf) &&
            perf is >= 1d and <= 1000d &&
            AverageValidCurrentMhz(maxMhz) is double nominalBaseMhz)
        {
            return nominalBaseMhz * (perf / 100d);
        }

        return AverageValidCurrentMhz(currentMhz);
    }

    internal static double? AverageValidCurrentMhz(IEnumerable<uint> currentMhz)
    {
        ulong sum = 0;
        int count = 0;
        foreach (uint value in currentMhz)
        {
            if (value == 0 || value > 10_000_000)
            {
                continue;
            }

            sum += value;
            count++;
        }

        return count == 0 ? null : sum / (double)count;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_pdhQuery != nint.Zero)
            {
                _ = PdhCloseQuery(_pdhQuery);
                _pdhQuery = nint.Zero;
                _perfCounter = nint.Zero;
            }
        }
    }

    private double? ReadProcessorPerformancePercent()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (!_pdhInitAttempted)
            {
                _pdhInitAttempted = true;
                if (PdhOpenQueryW(null, nint.Zero, out nint query) == 0 && query != nint.Zero)
                {
                    if (PdhAddEnglishCounterW(
                            query,
                            @"\Processor Information(_Total)\% Processor Performance",
                            nint.Zero,
                            out nint counter) == 0)
                    {
                        _pdhQuery = query;
                        _perfCounter = counter;
                        _ = PdhCollectQueryData(_pdhQuery);
                        return null;
                    }

                    _ = PdhCloseQuery(query);
                }
            }

            if (_pdhQuery == nint.Zero || _perfCounter == nint.Zero)
            {
                return null;
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return null;
            }

            if (PdhGetFormattedCounterValue(_perfCounter, PdhFmtDouble | PdhFmtNoCap100, out _, out PdhFmtCounterValue val) != 0 ||
                val.CStatus is not (0 or 1))
            {
                return null;
            }

            return double.IsFinite(val.DoubleValue) && val.DoubleValue is >= 1d and <= 1000d
                ? val.DoubleValue
                : null;
        }
    }

    private enum PowerInformationLevel
    {
        ProcessorInformation = 11,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        internal uint Number;
        internal uint MaxMhz;
        internal uint CurrentMhz;
        internal uint MhzLimit;
        internal uint MaxIdleState;
        internal uint CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        internal uint CStatus;
        internal uint Padding;
        internal double DoubleValue;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(
        PowerInformationLevel informationLevel,
        IntPtr inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(
        nint hCounter,
        uint dwFormat,
        out uint lpdwType,
        out PdhFmtCounterValue pValue);
}
