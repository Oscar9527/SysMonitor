using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using LibreHardwareMonitor.PawnIo;
using SysMonitor.Services;

namespace SysMonitor.UI;

public partial class PawnIoSetupWindow : Window
{
    private const string PawnIoWebsiteUrl = "https://pawnio.eu/";
    private readonly Action _retryCallback;
    private readonly Action _dismissCallback;

    public PawnIoSetupWindow(Action retryCallback, Action dismissCallback)
    {
        _retryCallback = retryCallback ?? throw new ArgumentNullException(nameof(retryCallback));
        _dismissCallback = dismissCallback ?? throw new ArgumentNullException(nameof(dismissCallback));
        InitializeComponent();
        ApplyLocalizedText();
        RefreshStatus();
        LocalizationService.Current.CultureChanged += OnCultureChanged;
        Closed += (_, _) => LocalizationService.Current.CultureChanged -= OnCultureChanged;
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        ApplyLocalizedText();
        RefreshStatus();
    }

    private void ApplyLocalizedText()
    {
        LocalizationService localization = LocalizationService.Current;
        string title = localization.GetString("PawnIoGuideTitle");
        Title = title;
        TitleText.Text = title;
        HeadlineText.Text = localization.GetString("PawnIoGuideHeadline");
        DescriptionText.Text = localization.GetString("PawnIoGuideDescription");
        InstallWingetButton.Content = localization.GetString("PawnIoGuideInstallWinget");
        WebsiteButton.Content = localization.GetString("PawnIoGuideOpenWebsite");
        RetryButton.Content = localization.GetString("PawnIoGuideRetry");
        DismissButton.Content = localization.GetString("PawnIoGuideDismiss");
    }

    private void RefreshStatus()
    {
        bool installed = SafeIsPawnIoInstalled();
        StatusText.Text = LocalizationService.Current.GetString(
            installed ? "PawnIoGuideStatusInstalled" : "PawnIoGuideStatusMissing");
    }

    private static bool SafeIsPawnIoInstalled()
    {
        try
        {
            return PawnIo.IsInstalled;
        }
        catch
        {
            return false;
        }
    }

    private async void InstallWingetButton_Click(object sender, RoutedEventArgs e)
    {
        InstallWingetButton.IsEnabled = false;
        StatusText.Text = LocalizationService.Current.GetString("PawnIoGuideWingetRunning");
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "winget.exe",
                Arguments = "install --id namazso.PawnIO -e --accept-source-agreements --accept-package-agreements",
                UseShellExecute = true,
            };
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                StatusText.Text = LocalizationService.Current.GetString("PawnIoGuideWingetFailed");
                return;
            }

            await process.WaitForExitAsync().ConfigureAwait(true);
            RefreshStatus();
            if (SafeIsPawnIoInstalled())
            {
                _retryCallback();
            }
            else if (process.ExitCode != 0)
            {
                StatusText.Text = LocalizationService.Current.GetString("PawnIoGuideWingetFailed");
            }
        }
        catch
        {
            StatusText.Text = LocalizationService.Current.GetString("PawnIoGuideWingetFailed");
        }
        finally
        {
            InstallWingetButton.IsEnabled = true;
        }
    }

    private void WebsiteButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = PawnIoWebsiteUrl,
                UseShellExecute = true,
            });
        }
        catch
        {
        }
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        _retryCallback();
        RefreshStatus();
        if (SafeIsPawnIoInstalled())
        {
            Close();
        }
    }

    private void DismissButton_Click(object sender, RoutedEventArgs e)
    {
        _dismissCallback();
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
            }
        }
    }
}
