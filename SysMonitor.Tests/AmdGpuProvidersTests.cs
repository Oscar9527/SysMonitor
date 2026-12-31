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
    public void PnpIdentifierDistinguishesInstanceFromPciModel()
    {
        const string instance = @"pci\ven_1002&dev_744c&subsys_0e3a1002&rev_c8\6&1234567&0&00000008";
        const string model = @"PCI\VEN_1002&DEV_744C&SUBSYS_0E3A1002&REV_C8";

        Assert.Equal(model, GpuPnpIdentity.GetPciHardwareId(instance));
        Assert.Equal(model, GpuPnpIdentity.GetPciHardwareId(model));
        Assert.Equal(instance, GpuPnpIdentity.GetInstanceId(instance));
        Assert.Null(GpuPnpIdentity.GetInstanceId(model));
        Assert.Null(GpuPnpIdentity.GetInstanceId("0x744c"));
        Assert.Null(GpuPnpIdentity.GetPciHardwareId(@"ROOT\DISPLAY\0000"));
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
    public void WddmRetainsDistinctLuidWithSameHardwareModelAndNoPdhEntries()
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

        Assert.Collection(result, active =>
        {
            Assert.Equal("wddm:LUID_0X00000000_0X00012491", active.StableId);
            Assert.Equal(0, active.Index);
            Assert.Equal(24.5, active.UsagePercent);
            Assert.Equal(256L * 1024 * 1024, active.DedicatedMemoryUsedBytes);
            Assert.Equal(512L * 1024 * 1024, active.DedicatedMemoryTotalBytes);
        }, unmeasured =>
        {
            Assert.Equal("wddm:LUID_0X00000000_0X0001B782", unmeasured.StableId);
            Assert.Equal(1, unmeasured.Index);
            Assert.Null(unmeasured.UsagePercent);
            Assert.Null(unmeasured.DedicatedMemoryUsedBytes);
            Assert.Equal(512L * 1024 * 1024, unmeasured.DedicatedMemoryTotalBytes);
        });
    }

    [Fact]
    public void WddmMemoryOnlySampleDoesNotInventZeroUsage()
    {
        const string luid = "LUID_0X12345678_0X00012491";
        const long usedBytes = 3L * 1024 * 1024 * 1024;
        var memory = WindowsWddmGpuProvider.ParseMemoryUsedByLuid(
            [new KeyValuePair<string, double>("luid_0x12345678_0x00012491_phys_0", usedBytes)]);
        GpuProviderSample sample = Assert.Single(WindowsWddmGpuProvider.BuildSamples(
            [new WindowsWddmGpuProvider.DxgiAdapterInfo(
                "AMD Radeon", GpuVendor.Amd, @"PCI\VEN_1002&DEV_744C", luid, 4L * 1024 * 1024 * 1024)],
            new Dictionary<string, double>(), memory, DateTimeOffset.UnixEpoch, 1));

        Assert.Null(sample.UsagePercent);
        Assert.Equal(usedBytes, sample.DedicatedMemoryUsedBytes);
    }
}
