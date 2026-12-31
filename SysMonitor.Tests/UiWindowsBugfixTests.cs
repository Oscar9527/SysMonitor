using System.Globalization;
using System.Resources;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using SysMonitor.Models;
using SysMonitor.Services;
using SysMonitor.UI;

namespace SysMonitor.Tests;

[Collection(LocalizationCollection.Name)]
public sealed class UiWindowsBugfixTests
{
    [Fact]
    public void DetailResize_OnlyPersistsCompletedValidChanges()
    {
        var original = new System.Windows.Size(480, 500);
        Assert.Null(DetailWindow.GetUserResize(original, original));
        Assert.Null(DetailWindow.GetUserResize(original, new(0, 0)));
        Assert.Null(DetailWindow.GetUserResize(original, new(double.PositiveInfinity, 400)));
        Assert.Equal(new System.Windows.Size(501, 570),
            DetailWindow.GetUserResize(original, new(500.5, 570.2)));
    }

    [Fact]
    public void LocalizationResources_ContainHudSettingsSaveFailedKeys()
    {
        var manager = new ResourceManager(
            "SysMonitor.Resources.Strings",
            typeof(LocalizationService).Assembly);

        ResourceSet english = Assert.IsAssignableFrom<ResourceSet>(
            manager.GetResourceSet(CultureInfo.GetCultureInfo("en-US"), true, true));
        ResourceSet chinese = Assert.IsAssignableFrom<ResourceSet>(
            manager.GetResourceSet(CultureInfo.GetCultureInfo("zh-CN"), true, false));

        Assert.False(string.IsNullOrWhiteSpace(english.GetString("HudSettingsSaveFailedTitle")));
        Assert.False(string.IsNullOrWhiteSpace(english.GetString("HudSettingsSaveFailedMessage")));
        Assert.False(string.IsNullOrWhiteSpace(chinese.GetString("HudSettingsSaveFailedTitle")));
        Assert.False(string.IsNullOrWhiteSpace(chinese.GetString("HudSettingsSaveFailedMessage")));
    }

    [Fact]
    public void DetailWindow_PowerFormatting_UsesActiveCultureInsteadOfThreadCulture()
    {
        LocalizationService localization = LocalizationService.Current;
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            localization.ApplyCulture("en-US");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            string cpu = DetailWindow.BuildCpuDetails(8, 55, 45.6);
            string gpu = DetailWindow.BuildGpuDetails(new GpuSnapshot(
                0,
                "Test GPU",
                50,
                62,
                2L * 1024 * 1024 * 1024,
                4L * 1024 * 1024 * 1024,
                DateTimeOffset.UtcNow)
            {
                PowerWatts = 120.5,
            });

            Assert.Contains("45.6 W", cpu);
            Assert.Contains("120.5 W", gpu);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            localization.ApplyCulture("system");
        }
    }

    [Fact]
    public void GameOverlayWindow_BuildHorizontalMetricValue_UsesActiveCulture()
    {
        LocalizationService localization = LocalizationService.Current;
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            localization.ApplyCulture("en-US");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            string text = GameOverlayWindow.BuildHorizontalMetricValue("42%", "71°C", 65.4);

            Assert.Equal("42%  71°C  65.4 W", text);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            localization.ApplyCulture("system");
        }
    }

    [Theory]
    [InlineData("horizontal")]
    [InlineData("vertical")]
    public void HudLayout_RespectsOrderAndHiddenTemperaturesEvenWhenGpuUsageIsMissing(string mode)
    {
        RunSta(() =>
        {
            var window = new GameOverlayWindow();
            try
            {
                var metrics = new GameOverlayMetricVisibilitySettings
                {
                    CpuTemperature = false, GpuTemperature = false, Network = true,
                    GpuMemoryClock = true, CpuItemOrder = ["freq", "usage"],
                    GpuItemOrder = [" memUSED ", "memClock", "memused", "usage"],
                    NetworkItemOrder = ["upload", "download"]
                }.ToEffective();
                Assert.Equal(new[] { "memUsed", "memClock", "usage", "temp", "power", "clock" }, metrics.GpuItemOrder);
                window.SetLayoutMode(mode);
                window.SetLayout("detailed", metrics);
                var frame = new GameOverlayFrameSnapshot(null, GameOverlayFrameStatus.Unavailable, DateTimeOffset.UtcNow);
                var snapshot = MonitorSnapshot.Empty with
                {
                    CpuUsagePercent = 34, CpuTemperatureCelsius = 81, CpuFrequencyMhz = 4700,
                    Gpu = new GpuSnapshot(0, "Test", 44, 73, 1048576, null, DateTimeOffset.UtcNow)
                        { MemoryClockMhz = 2100 },
                    UploadBytesPerSecond = 1024, DownloadBytesPerSecond = 2048
                };
                window.UpdateMetrics(snapshot, frame);
                string Read(string name) => Assert.IsType<TextBlock>(window.FindName(name)).Text;
                Assert.Equal("4700 MHz  34%", Read("CpuValue"));
                Assert.Equal("1 MB  2100 MHz  44%", Read("GpuValue"));
                Assert.Equal("↑ 1K  ↓ 2K", Read("NetworkValue"));
                window.SetLayout("rivatuner", metrics);
                window.UpdateMetrics(snapshot with { Gpu = snapshot.Gpu with { UsagePercent = null } }, frame);
                Assert.Equal("--", Read("GpuValue"));
                Assert.Equal("34%", Read("CpuValue"));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void HudPreview_CancelAlsoRestoresPercentageAndLayout()
    {
        RunSta(() =>
        {
            var window = new GameOverlayWindow();
            try
            {
                window.SetHorizontalPositionPercent(75);
                GameOverlayPreviewState before = window.CapturePreviewState();
                window.SetHorizontalPositionPercent(0);
                window.SetLayoutMode("horizontal");
                window.RestorePreviewState(before);
                GameOverlayPreviewState after = window.CapturePreviewState();
                Assert.Equal(75d, after.HorizontalPositionPercent);
                Assert.Equal("vertical", after.LayoutMode);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void GameOverlayWindow_UpdateMetrics_IgnoresNonFiniteNetworkRates()
    {
        RunSta(() =>
        {
            var window = new GameOverlayWindow();
            try
            {
                MonitorSnapshot snapshot = MonitorSnapshot.Empty with
                {
                    DownloadBytesPerSecond = double.NaN,
                    UploadBytesPerSecond = double.PositiveInfinity,
                };
                var frame = new GameOverlayFrameSnapshot(
                    null,
                    GameOverlayFrameStatus.Unavailable,
                    DateTimeOffset.UtcNow);

                window.UpdateMetrics(snapshot, frame);

                var networkValue = Assert.IsType<TextBlock>(window.FindName("NetworkValue"));
                Assert.Equal("\u2193 0  \u2191 0", networkValue.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The UI bugfix test timed out.");
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
