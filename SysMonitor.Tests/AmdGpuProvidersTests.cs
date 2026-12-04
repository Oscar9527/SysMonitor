using System.Diagnostics;
using SysMonitor.Services;

namespace SysMonitor.Tests;

public sealed class AmdGpuProvidersTests
{
    [Theory]
    [InlineData("1002", true)]
    [InlineData("0x1002", true)]
    [InlineData("10de", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AdlxIsAmdVendorIdRecognizesHexFormats(string? vendorId, bool expected)
    {
        Assert.Equal(expected, AmdAdlxGpuProvider.IsAmdVendorId(vendorId));
    }

    [Fact]
    public void AdlxExtractPnpHardwarePrefixExtractsPciDevicePrefix()
    {
        string? prefix = AmdAdlxGpuProvider.ExtractPnpHardwarePrefix(
            @"pci\ven_1002&dev_744c&subsys_0e3a1002&rev_c8\6&1234567&0&00000008");

        Assert.Equal(@"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8", prefix);
        Assert.Null(AmdAdlxGpuProvider.ExtractPnpHardwarePrefix(@"ROOT\DISPLAY\0000"));
    }

    [Fact]
    public void WddmAggregatesMultiPidEnginesAndTakesMaximumPerLuid()
    {
        var samples = new[]
        {
            new KeyValuePair<string, double>("pid_100_luid_0x00000000_0x00012491_phys_0_eng_0_engtype_3D", 32.5),
            new KeyValuePair<string, double>("pid_200_luid_0x00000000_0x00012491_phys_0_eng_0_engtype_3D", 41.0),
            new KeyValuePair<string, double>("pid_300_luid_0x00000000_0x00012491_phys_0_eng_2_engtype_VideoDecode", 15.0),
            new KeyValuePair<string, double>("pid_400_luid_0x00000000_0x00019999_phys_0_eng_0_engtype_3D", 120.0),
            new KeyValuePair<string, double>("pid_500_luid_0x00000000_0x00019999_phys_0_eng_0_engtype_3D", double.NaN),
        };

        Dictionary<string, double> aggregated = WindowsWddmGpuProvider.AggregateEngineUsageByLuid(samples);

        Assert.Equal(73.5d, aggregated["LUID_0X00000000_0X00012491"]);
        Assert.Equal(100d, aggregated["LUID_0X00000000_0X00019999"]);
    }

    [Fact]
    public void WddmFiltersDuplicateDxgiAdaptersLackingPdhEntries()
    {
        const string hardware = @"PCI\VEN_1002&DEV_1638&SUBSYS_12341002&REV_C5";
        var adapters = new[]
        {
            new WindowsWddmGpuProvider.DxgiAdapterInfo(
                "AMD Radeon(TM) Graphics",
                GpuVendor.Amd,
                hardware,
                "LUID_0X00000000_0X00012491",
                512L * 1024 * 1024),
            new WindowsWddmGpuProvider.DxgiAdapterInfo(
                "AMD Radeon(TM) Graphics",
                GpuVendor.Amd,
                hardware,
                "LUID_0X00000000_0X0001B782",
                512L * 1024 * 1024),
        };
        var usageByLuid = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["LUID_0X00000000_0X00012491"] = 24.5,
        };
        var memoryByLuid = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["LUID_0X00000000_0X00012491"] = 256L * 1024 * 1024,
        };

        List<GpuProviderSample> result = WindowsWddmGpuProvider.BuildSamples(
            adapters,
            usageByLuid,
            memoryByLuid,
            DateTimeOffset.UtcNow,
            Stopwatch.GetTimestamp());

        GpuProviderSample single = Assert.Single(result);
        Assert.Equal("wddm:LUID_0X00000000_0X00012491", single.StableId);
        Assert.Equal(24.5, single.UsagePercent);
        Assert.Equal(256L * 1024 * 1024, single.DedicatedMemoryUsedBytes);
        Assert.Equal(512L * 1024 * 1024, single.DedicatedMemoryTotalBytes);
    }
}
