using System.Globalization;

namespace SysMonitor.Services;

internal readonly record struct PresentMonFrame(
    int ProcessId,
    ulong SwapChainAddress,
    double TimeInSeconds,
    double MillisecondsBetweenPresents,
    string Application);

internal static class PresentMonCsvParser
{
    internal const int MaximumLineLength = 4096;
    internal const string ExpectedHeader =
        "Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped," +
        "TimeInSeconds,msInPresentAPI,msBetweenPresents";

    internal static bool IsExpectedHeader(string line) =>
        string.Equals(line, ExpectedHeader, StringComparison.Ordinal);

    internal static bool TryParseFrame(
        string line,
        int targetProcessId,
        out PresentMonFrame frame,
        bool includeApplication = true)
    {
        frame = default;
        if (targetProcessId <= 0 || line.Length == 0 || line.Length > MaximumLineLength)
        {
            return false;
        }

        // Work backwards from the swap chain: the application name may contain commas.
        // The live collector needs no application string or array of per-column strings.
        ReadOnlySpan<char> row = line;
        int address = row.LastIndexOf(",0x", StringComparison.Ordinal);
        if (address <= 0) return false;
        int anchor = row[..address].LastIndexOf(',');
        if (anchor <= 0) return false;
        ReadOnlySpan<char> data = row[(anchor + 1)..];
        Span<Range> columns = stackalloc Range[10];
        if (data.Split(columns, ',') != 9 ||
            data[0] == '0' ||
            !int.TryParse(data[columns[0]], NumberStyles.None, CultureInfo.InvariantCulture, out int processId) ||
            processId != targetProcessId ||
            !TryParseHexAddress(data[columns[1]], out ulong swapChainAddress) ||
            !IsExpectedRuntime(data[columns[2]]) ||
            !int.TryParse(data[columns[3]], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
            !int.TryParse(data[columns[4]], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
            !IsExpectedDropped(data[columns[5]]) ||
            !TryNonNegativeFinite(data[columns[6]], out double timeInSeconds) ||
            !TryNonNegativeFinite(data[columns[7]], out _) ||
            !TryNonNegativeFinite(data[columns[8]], out double millisecondsBetweenPresents))
        {
            return false;
        }

        frame = new PresentMonFrame(
            processId,
            swapChainAddress,
            timeInSeconds,
            millisecondsBetweenPresents,
            includeApplication ? line[..anchor] : string.Empty);
        return true;
    }

    private static bool TryParseHexAddress(ReadOnlySpan<char> value, out ulong address)
    {
        address = 0;
        return value.Length > 2 &&
               value.StartsWith("0x", StringComparison.Ordinal) &&
               ulong.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    private static bool IsExpectedRuntime(ReadOnlySpan<char> value) =>
        value is "DXGI" or "D3D9" or "Other";

    private static bool IsExpectedDropped(ReadOnlySpan<char> value) =>
        value is "0" or "1" or "NA";

    private static bool TryNonNegativeFinite(ReadOnlySpan<char> value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
        double.IsFinite(result) &&
        result >= 0d;
}
