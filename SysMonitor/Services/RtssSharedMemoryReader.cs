using System.IO;
using System.IO.MemoryMappedFiles;
using SysMonitor.Models;

namespace SysMonitor.Services;

internal interface IRtssFrameSource
{
    SharedMemoryValue Read(int processId);
}

internal static class RtssSharedMemoryParser
{
    internal const uint Signature = 0x52545353;
    internal const int HeaderSize = 20;
    internal const int MinimumEntrySize = 284;
    internal const int RollingFpsOffset = 5024;
    internal const int RollingFpsEntrySize = 5028;
    internal const uint MaximumEntries = 4096;
    internal const uint MaximumEntrySize = 1024 * 1024;
    internal const uint MaximumSampleAgeMilliseconds = 2000;
    internal const double MaximumPlausibleFps = 2000d;

    internal static SharedMemoryValue Parse(ReadOnlySpan<byte> data, int processId, uint tickCount)
    {
        if (processId <= 0)
        {
            return SharedMemoryValue.Missing("invalid target pid");
        }

        if (data.Length < HeaderSize ||
            !SharedMemoryParsing.TryReadUInt32(data, 0, out uint signature) ||
            signature != Signature)
        {
            return SharedMemoryValue.Missing("RTSS signature unavailable");
        }

        SharedMemoryParsing.TryReadUInt32(data, 4, out uint version);
        if ((version >> 16) != 2)
        {
            return SharedMemoryValue.Missing("unsupported RTSS shared-memory version");
        }

        SharedMemoryParsing.TryReadUInt32(data, 8, out uint entrySize);
        SharedMemoryParsing.TryReadUInt32(data, 12, out uint arrayOffset);
        SharedMemoryParsing.TryReadUInt32(data, 16, out uint entryCount);
        if (entrySize < MinimumEntrySize || entrySize > MaximumEntrySize ||
            entryCount > MaximumEntries ||
            arrayOffset < HeaderSize ||
            !SharedMemoryParsing.TryRange(arrayOffset, entryCount, entrySize, (ulong)data.Length, out _))
        {
            return SharedMemoryValue.Missing("invalid RTSS shared-memory layout");
        }

        for (uint index = 0; index < entryCount; index++)
        {
            ulong offset = (ulong)arrayOffset + (ulong)index * entrySize;
            if (!SharedMemoryParsing.TryReadUInt32(data, offset, out uint pid) || pid != (uint)processId)
            {
                continue;
            }

            SharedMemoryParsing.TryReadUInt32(data, offset + 268, out uint time0);
            SharedMemoryParsing.TryReadUInt32(data, offset + 272, out uint time1);
            SharedMemoryParsing.TryReadUInt32(data, offset + 276, out uint frames);
            SharedMemoryParsing.TryReadUInt32(data, offset + 280, out uint frameTimeMicroseconds);

            uint rollingTenths = 0;
            if (entrySize >= RollingFpsEntrySize)
            {
                SharedMemoryParsing.TryReadUInt32(data, offset + RollingFpsOffset, out rollingTenths);
            }

            return ParseCounters(tickCount, time0, time1, frames, frameTimeMicroseconds, rollingTenths);
        }

        return SharedMemoryValue.Missing("RTSS target pid not found");
    }

    internal static SharedMemoryValue ParseCounters(
        uint tickCount, uint time0, uint time1, uint frames, uint frameTimeMicroseconds, uint rollingTenths)
    {
        if (unchecked(tickCount - time1) > MaximumSampleAgeMilliseconds)
        {
            return SharedMemoryValue.Missing("RTSS target sample is stale");
        }

        if (TryValidateFps(rollingTenths / 10d, out double rollingFps))
        {
            return SharedMemoryValue.Present(rollingFps, "RTSS rolling FPS");
        }
        if (frameTimeMicroseconds > 0 &&
            TryValidateFps(1_000_000d / frameTimeMicroseconds, out double frameTimeFps))
        {
            return SharedMemoryValue.Present(frameTimeFps, "RTSS frame-time FPS");
        }

        uint elapsed = unchecked(time1 - time0);
        return elapsed > 0 && frames > 0 &&
            TryValidateFps(1000d * frames / elapsed, out double counterFps)
            ? SharedMemoryValue.Present(counterFps, "RTSS frame-counter FPS")
            : SharedMemoryValue.Missing("RTSS target has no plausible FPS sample");
    }

    private static bool TryValidateFps(double value, out double fps)
    {
        fps = value;
        return double.IsFinite(value) && value > 0d && value <= MaximumPlausibleFps;
    }
}

internal sealed class RtssSharedMemoryReader : IRtssFrameSource
{
    internal static readonly string[] MappingNames = ["RTSSSharedMemoryV2", "RTSSSharedMemory"];
    private const long MaximumMappingBytes = 64L * 1024 * 1024;

    public SharedMemoryValue Read(int processId)
    {
        foreach (string mappingName in MappingNames)
        {
            try
            {
                using MemoryMappedFile mapping = MemoryMappedFile.OpenExisting(
                    mappingName,
                    MemoryMappedFileRights.Read);
                using MemoryMappedViewAccessor view = mapping.CreateViewAccessor(
                    0,
                    0,
                    MemoryMappedFileAccess.Read);
                long capacity = view.Capacity;
                if (capacity < RtssSharedMemoryParser.HeaderSize || capacity > MaximumMappingBytes)
                {
                    continue;
                }

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    SharedMemoryValue? result = TryReadStableEntry(view, capacity, processId);
                    // Only retry a torn read. Re-reading a stable missing PID
                    // or expired sample three times cannot make it current.
                    if (result is SharedMemoryValue value)
                    {
                        if (value.HasValue) return value;
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or
                UnauthorizedAccessException or IOException or ArgumentException or OverflowException)
            {
            }
        }

        return SharedMemoryValue.Missing("RTSS mapping unavailable or target not hooked");
    }

    internal static SharedMemoryValue? TryReadStableEntry(
        MemoryMappedViewAccessor view, long capacity, int processId)
    {
        if (processId <= 0 || capacity < RtssSharedMemoryParser.HeaderSize || capacity > view.Capacity)
        {
            return SharedMemoryValue.Missing("invalid RTSS target or mapping");
        }

        uint signature = view.ReadUInt32(0);
        uint version = view.ReadUInt32(4);
        uint entrySize = view.ReadUInt32(8);
        uint arrayOffset = view.ReadUInt32(12);
        uint entryCount = view.ReadUInt32(16);
        if (signature != RtssSharedMemoryParser.Signature || (version >> 16) != 2 ||
            arrayOffset < RtssSharedMemoryParser.HeaderSize ||
            entrySize < RtssSharedMemoryParser.MinimumEntrySize ||
            entrySize > RtssSharedMemoryParser.MaximumEntrySize ||
            entryCount > RtssSharedMemoryParser.MaximumEntries ||
            !SharedMemoryParsing.TryRange(arrayOffset, entryCount, entrySize, (ulong)capacity, out _))
        {
            return SharedMemoryValue.Missing("invalid RTSS shared-memory layout");
        }

        for (uint index = 0; index < entryCount; index++)
        {
            long entry = arrayOffset + (long)index * entrySize;
            if (view.ReadUInt32(entry) != (uint)processId) continue;

            // RTSS entries can be very large. Only the frame counters are
            // needed; never copy the process name or entire entry into memory.
            uint time1 = view.ReadUInt32(entry + 272);
            uint time0 = view.ReadUInt32(entry + 268);
            uint frames = view.ReadUInt32(entry + 276);
            uint frameTime = view.ReadUInt32(entry + 280);
            bool hasRolling = entrySize >= RtssSharedMemoryParser.RollingFpsEntrySize;
            uint rolling = hasRolling ? view.ReadUInt32(entry + RtssSharedMemoryParser.RollingFpsOffset) : 0;
            if (view.ReadUInt32(0) != signature || view.ReadUInt32(4) != version ||
                view.ReadUInt32(8) != entrySize || view.ReadUInt32(12) != arrayOffset ||
                view.ReadUInt32(16) != entryCount || view.ReadUInt32(entry) != (uint)processId ||
                view.ReadUInt32(entry + 272) != time1 ||
                (hasRolling && view.ReadUInt32(entry + RtssSharedMemoryParser.RollingFpsOffset) != rolling))
            {
                return null;
            }

            return RtssSharedMemoryParser.ParseCounters(
                CurrentTickCount(), time0, time1, frames, frameTime, rolling);
        }

        return SharedMemoryValue.Missing("RTSS target pid not found");
    }

    private static uint CurrentTickCount() => unchecked((uint)Environment.TickCount64);
}
