using System.ComponentModel;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using SysMonitor.Models;
using SysMonitor.Services;
using Border = System.Windows.Controls.Border;
using ColumnDefinition = System.Windows.Controls.ColumnDefinition;
using Grid = System.Windows.Controls.Grid;
using ProgressBar = System.Windows.Controls.ProgressBar;
using RowDefinition = System.Windows.Controls.RowDefinition;
using TextBlock = System.Windows.Controls.TextBlock;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using TextTrimming = System.Windows.TextTrimming;

namespace SysMonitor.UI;

public partial class DetailWindow : Window
{
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly nint HwndTopmost = new(-1);
    private static readonly nint HwndNotTopmost = new(-2);
    private Brush _cpuBrush = Brushes.DodgerBlue;
    private Brush _memoryBrush = Brushes.MediumPurple;
    private Brush _gpuBrush = Brushes.MediumSeaGreen;
    private Brush _warningBrush = Brushes.Orange;
    private Brush _criticalBrush = Brushes.Red;
    private Brush _pinnedBackgroundBrush = Brushes.Transparent;
    private Brush _pinnedForegroundBrush = Brushes.DodgerBlue;
    private Brush _unpinnedForegroundBrush = Brushes.DimGray;

    private MonitorSnapshot _latestSnapshot = MonitorSnapshot.Empty;
    private ImmutableArray<DriveSnapshot> _renderedDrives;
    private readonly Dictionary<string, DriveRowElements> _driveRows =
        new(StringComparer.OrdinalIgnoreCase);
    private ImmutableArray<string> _driveOrder = ImmutableArray<string>.Empty;
    private bool _allowClose;
    private bool _closed;
    private bool _isPinned;
    private bool _pawnIoMissing;

    public DetailWindow() : this(new AppSettings()) { }

    internal DetailWindow(AppSettings settings)
    {
        InitializeComponent();
        if (settings.PanelWidth is double w && double.IsFinite(w) && w >= 360 &&
            settings.PanelHeight is double h && double.IsFinite(h) && h >= 360)
        {
            Width = w;
            Height = h;
            SizeToContent = SizeToContent.Manual;
        }
        else
        {
            Width = 480;
            SizeToContent = SizeToContent.Height;
        }

        RefreshThemeBrushes();
        Closing += DetailWindow_Closing;
        Closed += DetailWindow_Closed;
        LocalizationService.Current.CultureChanged += OnCultureChanged;
        RefreshLocalizedText();
        UpdateSnapshot(MonitorSnapshot.Empty);
        SetPinned(false);
    }



    public bool IsPinned => _isPinned;

    public event EventHandler? PinChanged;
    public event EventHandler? HideRequested;
    internal event EventHandler<System.Windows.Size>? ResizeCompleted;
    public event EventHandler? PawnIoSetupRequested;

    internal static DetailWindowShowPolicy SelectShowPolicy(bool fromBand) =>
        new(
            Activate: !fromBand,
            RaiseWithoutActivation: fromBand,
            RevealAfterLayout: fromBand);

    internal static double ResolvePlacementDpiScale(uint dpi) =>
        dpi == 0 ? 1d : dpi / 96d;

    internal static ImmutableArray<DetailWindowZOrderRequest> SelectBandRaiseRequests(
        bool isTopmost)
    {
        uint flags = SwpNoMove | SwpNoSize | SwpNoActivate;
        return isTopmost
            ? ImmutableArray.Create(new DetailWindowZOrderRequest(HwndTopmost, flags))
            : ImmutableArray.Create(
                new DetailWindowZOrderRequest(HwndTopmost, flags),
                new DetailWindowZOrderRequest(HwndNotTopmost, flags));
    }

    internal void RaiseToTopWithoutActivation()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == nint.Zero)
        {
            BandDiagnostics.Log("detail non-activating raise failed: HWND unavailable");
            return;
        }

        foreach (DetailWindowZOrderRequest request in SelectBandRaiseRequests(Topmost))
        {
            if (!SetWindowPos(
                    handle,
                    request.InsertAfter,
                    0,
                    0,
                    0,
                    0,
                    request.Flags))
            {
                int error = Marshal.GetLastPInvokeError();
                BandDiagnostics.Log(
                    $"detail non-activating raise failed hwnd=0x{handle.ToInt64():X} " +

                    $"insertAfter=0x{request.InsertAfter.ToInt64():X} error={error}");
                return;
            }
        }
    }

    public void ApplyTheme(ResolvedTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => ApplyTheme(theme));
            return;
        }

        RefreshThemeBrushes();
        SetPinned(_isPinned);
        _renderedDrives = default;
        UpdateSnapshot(_latestSnapshot);
        CpuHistoryChart.InvalidateVisual();
        GpuHistoryChart.InvalidateVisual();
    }

    public void UpdateHistory(ImmutableArray<MetricHistoryPoint> history)
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => UpdateHistory(history));
            return;
        }

        CpuHistoryChart.UpdateSeries(history);
        GpuHistoryChart.UpdateSeries(history);
    }

    public void UpdateSnapshot(MonitorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => UpdateSnapshot(snapshot));
            return;
        }

        _latestSnapshot = snapshot;
        UpdateMetric(snapshot.CpuUsagePercent, _cpuBrush, CpuValueText, null);
        CpuDetailsText.Text = BuildCpuDetails(
            snapshot.LogicalProcessorCount,
            snapshot.CpuTemperatureCelsius,
            snapshot.CpuPowerWatts);
        UpdatePawnIoHintVisibility();

        UpdateMetric(snapshot.MemoryUsagePercent, _memoryBrush, MemoryValueText, MemoryProgress);
        MemoryDetailsText.Text = string.Format(
            LocalizationService.Current.ActiveCulture,
            "{0} / {1} GB",
            FormatGigabytes(snapshot.MemoryUsedBytes),
            FormatGigabytes(snapshot.MemoryTotalBytes));

        if (snapshot.Gpu is { } gpu)
        {
            GpuCard.Visibility = Visibility.Visible;
            UpdateOptionalMetric(gpu.UsagePercent, _gpuBrush, GpuValueText, null);
            GpuNameText.Text = string.IsNullOrWhiteSpace(gpu.Name)
                ? LocalizationService.Current.GetString("GpuFallbackName")
                : gpu.Name.Trim();
            GpuDetailsText.Text = BuildGpuDetails(gpu);
        }
        else
        {
            GpuCard.Visibility = Visibility.Collapsed;
        }

        DownloadValueText.Text = FormatRate(snapshot.DownloadBytesPerSecond);
        UploadValueText.Text = FormatRate(snapshot.UploadBytesPerSecond);

        UpdateDrives(snapshot.FixedDrives);
    }

    public void SetPinned(bool isPinned)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => SetPinned(isPinned));
            return;
        }

        bool changed = _isPinned != isPinned;
        _isPinned = isPinned;
        Topmost = isPinned;
        ApplyPinBrushes(
            PinButton,
            PinIcon as TextBlock,
            isPinned,
            _pinnedBackgroundBrush,
            _pinnedForegroundBrush,
            _unpinnedForegroundBrush);
        UpdatePinTooltip();

        if (changed)
        {
            PinChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal static void ApplyPinBrushes(
        System.Windows.Controls.Button pinButton,
        TextBlock? pinText,
        bool isPinned,
        Brush pinnedBackground,
        Brush pinnedForeground,
        Brush unpinnedForeground)
    {
        pinButton.Background = isPinned
            ? pinnedBackground
            : Brushes.Transparent;
        if (pinText is not null)
        {
            pinText.Foreground = isPinned
                ? pinnedForeground
                : unpinnedForeground;
        }
    }

    public void ForceClose()
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(ForceClose);
            return;
        }

        _allowClose = true;
        Close();
    }

    internal void RefreshLocalizedText()
    {
        LocalizationService localization = LocalizationService.Current;
        ProcessorLabelText.Text = localization.GetString("DetailProcessor");
        CpuPawnIoHintButton.Content = localization.GetString("DetailCpuPawnIoHint");
        MemoryLabelText.Text = localization.GetString("DetailMemory");
        GraphicsLabelText.Text = localization.GetString("DetailGraphics");
        DownloadLabelText.Text = localization.GetString("DetailDownload");
        UploadLabelText.Text = localization.GetString("DetailUpload");
        StorageLabelText.Text = localization.GetString("DetailStorage");
        NoDrivesText.Text = localization.GetString("NoFixedDrives");
        System.Windows.Automation.AutomationProperties.SetName(
            CpuHistoryChart,
            localization.Format(
                "MetricHistoryAutomation",
                localization.GetString("DetailProcessor")));
        System.Windows.Automation.AutomationProperties.SetName(
            MemoryProgress,
            localization.GetString("DetailMemory"));
        System.Windows.Automation.AutomationProperties.SetName(
            GpuHistoryChart,
            localization.Format(
                "MetricHistoryAutomation",
                localization.GetString("DetailGraphics")));
        string historyTooltip = localization.GetString("MetricHistoryTooltip");
        CpuHistoryChart.ToolTip = historyTooltip;
        GpuHistoryChart.ToolTip = historyTooltip;
        System.Windows.Automation.AutomationProperties.SetName(
            StorageCard,
            localization.GetString("DetailStorage"));
        UpdatePinTooltip();
        _renderedDrives = default;
        UpdateDrives(_latestSnapshot.FixedDrives);
    }

    private void UpdateDrives(ImmutableArray<DriveSnapshot> drives)
    {
        if (drives.IsDefault)
        {
            drives = ImmutableArray<DriveSnapshot>.Empty;
        }

        // The drive sampler reuses the same immutable snapshot between disk polls.
        if (_renderedDrives == drives)
        {
            return;
        }

        ImmutableArray<string> nextOrder = drives.Select(drive => drive.Name).ToImmutableArray();
        bool collectionChanged = !_driveOrder.SequenceEqual(
            nextOrder,
            StringComparer.OrdinalIgnoreCase);
        if (collectionChanged)
        {
            var present = nextOrder.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string removed in _driveRows.Keys.Where(name => !present.Contains(name)).ToArray())
            {
                _driveRows.Remove(removed);
            }

            DriveRowsPanel.Children.Clear();
            foreach (string name in nextOrder)
            {
                if (!_driveRows.TryGetValue(name, out DriveRowElements? row))
                {
                    row = CreateDriveRow();
                    _driveRows.Add(name, row);
                }

                DriveRowsPanel.Children.Add(row.Container);
            }

            _driveOrder = nextOrder;
        }

        NoDrivesText.Visibility = drives.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DriveRowsPanel.Visibility = drives.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DriveRowsPanel.Columns = drives.Length <= 1 ? 1 : 2;
        foreach (DriveSnapshot drive in drives)
        {
            if (!_driveRows.TryGetValue(drive.Name, out DriveRowElements? row))
            {
                continue;
            }

            string marker = drive.IsSystemDrive
                ? LocalizationService.Current.GetString("DriveSystemMarker")
                : string.Empty;
            string title = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                ? drive.Name + marker
                : LocalizationService.Current.Format(
                    "DriveNameWithLabel",
                    drive.Name,
                    drive.VolumeLabel.Trim(),
                    marker);
            double usage = ClampPercent(drive.UsagePercent);
            Brush driveBrush = SelectBrush(usage, _cpuBrush);
            row.Name.Text = title;
            row.Name.ToolTip = title;
            string details = LocalizationService.Current.Format(
                "DriveUsageDetails",
                FormatGigabytes(drive.UsedBytes),
                FormatGigabytes(drive.TotalBytes));
            row.Details.Text = details;
            row.Value.Text = FormatPercent(usage);
            row.Value.Foreground = driveBrush;
            row.Progress.Value = usage;
            row.Progress.Foreground = driveBrush;
            row.Container.ToolTip = $"{title}\n{details}";
            System.Windows.Automation.AutomationProperties.SetName(row.Container, $"{title}, {details}");
            System.Windows.Automation.AutomationProperties.SetName(row.Progress, title);
        }

        _renderedDrives = drives;
    }

    private DriveRowElements CreateDriveRow()
    {
        var container = new Border
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            Height = 58,
            Margin = new Thickness(4),
            Padding = new Thickness(12, 7, 12, 7),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Focusable = true,
        };
        container.SetResourceReference(BackgroundProperty, "AppControlBrush");
        container.SetResourceReference(BorderBrushProperty, "AppSeparatorBrush");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) });

        var name = new TextBlock
        {
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "AppTextBrush");
        var value = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
        Grid.SetColumn(value, 1);

        var details = new TextBlock
        {
            Margin = new Thickness(0, 2, 0, 2),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        details.SetResourceReference(ForegroundProperty, "AppSecondaryTextBrush");
        Grid.SetRow(details, 1);
        Grid.SetColumnSpan(details, 2);

        var progress = new ProgressBar
        {
            Height = 4,
            Minimum = 0,
            Maximum = 100,
        };
        progress.SetResourceReference(StyleProperty, "MetricProgressStyle");
        Grid.SetRow(progress, 2);
        Grid.SetColumnSpan(progress, 2);

        grid.Children.Add(name);
        grid.Children.Add(value);
        grid.Children.Add(details);
        grid.Children.Add(progress);
        container.Child = grid;
        return new DriveRowElements(container, name, details, value, progress);
    }

    private void DetailWindow_Loaded(object sender, RoutedEventArgs e) => ConstrainToWorkArea();

    private void DetailWindow_Activated(object? sender, EventArgs e) => ConstrainToWorkArea();

    private void DetailWindow_LocationChanged(object? sender, EventArgs e) =>
        ConstrainToWorkArea();

    private void DetailWindow_DpiChanged(object sender, System.Windows.DpiChangedEventArgs e) =>
        ConstrainToWorkArea();

    private void ConstrainToWorkArea()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        System.Drawing.Rectangle workingArea =
            System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        HwndSource? source = HwndSource.FromHwnd(handle);
        double deviceToDipY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1d;
        double availableHeight = Math.Max(1d, workingArea.Height * deviceToDipY - 16d);
        MaxHeight = availableHeight;
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_SIZE = 0xF000;
    private const int WMSZ_LEFT = 1;
    private const int WMSZ_RIGHT = 2;
    private const int WMSZ_TOP = 3;
    private const int WMSZ_TOPLEFT = 4;
    private const int WMSZ_TOPRIGHT = 5;
    private const int WMSZ_BOTTOM = 6;
    private const int WMSZ_BOTTOMLEFT = 7;
    private const int WMSZ_BOTTOMRIGHT = 8;
    private const double ResizeMarginDip = 12.0;

    private int GetResizeDirection(System.Windows.Point p)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return 0;

        bool left = p.X <= (12 + ResizeMarginDip);
        bool right = p.X >= (w - 12 - ResizeMarginDip);
        bool top = p.Y <= (12 + ResizeMarginDip);
        bool bottom = p.Y >= (h - 12 - ResizeMarginDip);

        if (top && left) return WMSZ_TOPLEFT;
        if (top && right) return WMSZ_TOPRIGHT;
        if (bottom && left) return WMSZ_BOTTOMLEFT;
        if (bottom && right) return WMSZ_BOTTOMRIGHT;
        if (left) return WMSZ_LEFT;
        if (right) return WMSZ_RIGHT;
        if (top) return WMSZ_TOP;
        if (bottom) return WMSZ_BOTTOM;
        return 0;
    }

    private void Window_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) return;
        System.Windows.Point p = e.GetPosition(this);
        int dir = GetResizeDirection(p);
        Cursor = dir switch
        {
            WMSZ_LEFT or WMSZ_RIGHT => System.Windows.Input.Cursors.SizeWE,
            WMSZ_TOP or WMSZ_BOTTOM => System.Windows.Input.Cursors.SizeNS,
            WMSZ_TOPLEFT or WMSZ_BOTTOMRIGHT => System.Windows.Input.Cursors.SizeNWSE,
            WMSZ_TOPRIGHT or WMSZ_BOTTOMLEFT => System.Windows.Input.Cursors.SizeNESW,
            _ => System.Windows.Input.Cursors.Arrow
        };
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        System.Windows.Point p = e.GetPosition(this);
        int dir = GetResizeDirection(p);
        if (dir != 0)
        {
            nint handle = new WindowInteropHelper(this).Handle;
            if (handle != nint.Zero)
            {
                e.Handled = true;
                ReleaseCapture();
                var initialSize = RenderSize;
                // SC_SIZE runs the native sizing loop synchronously. Persist the final
                // size once, never an automatic layout pass or every drag pixel.
                SendMessage(handle, WM_SYSCOMMAND, (nint)(SC_SIZE + dir), 0);
                if (!_closed && WindowState == WindowState.Normal &&
                    GetUserResize(initialSize, RenderSize) is { } size)
                {
                    ResizeCompleted?.Invoke(this, size);
                }
            }
        }
    }

    internal static System.Windows.Size? GetUserResize(System.Windows.Size before, System.Windows.Size after)
    {
        if (before == after || !double.IsFinite(after.Width) || !double.IsFinite(after.Height) ||
            after.Width < 360 || after.Height < 360)
        {
            return null;
        }

        return new System.Windows.Size(
            Math.Round(after.Width, MidpointRounding.AwayFromZero),
            Math.Round(after.Height, MidpointRounding.AwayFromZero));
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!_isPinned && IsVisible && !_allowClose && WindowState == WindowState.Normal)
        {
            HideRequested?.Invoke(this, EventArgs.Empty);
            Hide();
        }
    }

    internal static string BuildCpuDetails(int logicalProcessorCount, double? temperature, double? powerWatts = null)
    {
        LocalizationService localization = LocalizationService.Current;
        string processorText = logicalProcessorCount > 0
            ? localization.Format("CpuLogicalProcessors", logicalProcessorCount)
            : localization.GetString("CpuLogicalProcessorsUnavailable");
        var parts = new List<string> { processorText };
        if (IsFinite(temperature))
        {
            parts.Add(FormatTemperature(temperature!.Value));
        }
        if (IsFinite(powerWatts))
        {
            parts.Add(string.Format(localization.ActiveCulture, "{0:0.#} W", powerWatts!.Value));
        }
        return string.Join(" · ", parts);
    }

    internal static string BuildGpuDetails(GpuSnapshot gpu)
    {
        LocalizationService localization = LocalizationService.Current;
        var details = new List<string>();
        if (IsFinite(gpu.TemperatureCelsius))
        {
            details.Add(FormatTemperature(gpu.TemperatureCelsius!.Value));
        }

        if (IsFinite(gpu.PowerWatts))
        {
            details.Add(string.Format(localization.ActiveCulture, "{0:0.#} W", gpu.PowerWatts!.Value));
        }

        if (gpu.MemoryTotalBytes is { } total && total > 0)
        {
            string used = gpu.MemoryUsedBytes is { } memoryUsed && memoryUsed >= 0
                ? FormatGigabytes(memoryUsed)
                : "--";
            details.Add(localization.Format(
                "GpuVramUsage",
                used,
                FormatGigabytes(total)));
        }
        else if (gpu.MemoryUsedBytes is { } allocated && allocated >= 0)
        {
            details.Add(localization.Format(
                "GpuDedicatedAllocated",
                FormatGigabytes(allocated)));
        }

        return string.Join(" · ", details);
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnCultureChanged(sender, e));
            return;
        }

        RefreshLocalizedText();
        UpdateSnapshot(_latestSnapshot);
    }

    private void UpdatePinTooltip()
    {
        string tooltip = LocalizationService.Current.GetString(
            _isPinned ? "PinDisableTooltip" : "PinEnableTooltip");
        PinButton.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(PinButton, tooltip);
    }

    private void UpdateMetric(
        double rawValue,
        Brush normalBrush,
        System.Windows.Controls.TextBlock valueText,
        System.Windows.Controls.ProgressBar? progress)
    {
        double value = ClampPercent(rawValue);
        Brush brush = SelectBrush(value, normalBrush);
        valueText.Text = FormatPercent(value);
        valueText.Foreground = brush;
        if (progress is not null)
        {
            progress.Value = value;
            progress.Foreground = brush;
        }
    }

    private void UpdateOptionalMetric(
        double? rawValue,
        Brush normalBrush,
        System.Windows.Controls.TextBlock valueText,
        System.Windows.Controls.ProgressBar? progress)
    {
        if (IsFinite(rawValue))
        {
            UpdateMetric(rawValue!.Value, normalBrush, valueText, progress);
            return;
        }

        valueText.Text = "--%";
        valueText.Foreground = normalBrush;
        if (progress is not null)
        {
            progress.Value = 0d;
            progress.Foreground = normalBrush;
        }
    }

    private static string FormatGigabytes(long bytes)
    {
        double gigabytes = Math.Max(0L, bytes) / (1024d * 1024d * 1024d);
        return gigabytes.ToString("0.0", LocalizationService.Current.ActiveCulture);
    }

    private static string FormatRate(double bytesPerSecond)
    {
        double value = IsFinite(bytesPerSecond) && bytesPerSecond > 0 ? bytesPerSecond : 0d;
        CultureInfo culture = LocalizationService.Current.ActiveCulture;
        if (value < 1024d)
        {
            return string.Format(culture, "{0:0} B/s", value);
        }

        if (value < 1024d * 1024d)
        {
            return string.Format(culture, "{0:0.0} KB/s", value / 1024d);
        }

        if (value < 1024d * 1024d * 1024d)
        {
            return string.Format(culture, "{0:0.0} MB/s", value / (1024d * 1024d));
        }

        return string.Format(culture, "{0:0.0} GB/s", value / (1024d * 1024d * 1024d));
    }

    private static string FormatTemperature(double temperature) =>
        string.Format(LocalizationService.Current.ActiveCulture, "{0:0}°C", temperature);

    private static string FormatPercent(double value) =>
        string.Format(LocalizationService.Current.ActiveCulture, "{0:0}%", value);

    private static double ClampPercent(double value) =>
        IsFinite(value) ? Math.Clamp(value, 0d, 100d) : 0d;

    private static bool IsFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool IsFinite(double? value) => value.HasValue && IsFinite(value.Value);

    private Brush SelectBrush(double value, Brush normalBrush)
    {
        if (value >= 90d)
        {
            return _criticalBrush;
        }

        return value >= 75d ? _warningBrush : normalBrush;
    }

    private void RefreshThemeBrushes()
    {
        _cpuBrush = FindBrush("CpuMetricBrush", _cpuBrush);
        _memoryBrush = FindBrush("MemoryMetricBrush", _memoryBrush);
        _gpuBrush = FindBrush("GpuMetricBrush", _gpuBrush);
        _warningBrush = FindBrush("WarningMetricBrush", _warningBrush);
        _criticalBrush = FindBrush("CriticalMetricBrush", _criticalBrush);
        _pinnedBackgroundBrush = FindBrush("DetailPinBackgroundBrush", _pinnedBackgroundBrush);
        _pinnedForegroundBrush = FindBrush("DetailPinForegroundBrush", _pinnedForegroundBrush);
        _unpinnedForegroundBrush = FindBrush("DetailUnpinnedForegroundBrush", _unpinnedForegroundBrush);
    }

    private Brush FindBrush(string key, Brush fallback) =>
        TryFindResource(key) as Brush ?? fallback;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && !_allowClose && !_closed)
        {
            // A ShowInTaskbar=False, AllowsTransparency=True window minimizes into a
            // floating 160x28 stub and can corrupt layered rendering when restored.
            WindowState = WindowState.Normal;
            if (IsVisible)
            {
                HidePanel();
            }
        }
    }

    internal void SetPawnIoMissing(bool missing)
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => SetPawnIoMissing(missing));
            return;
        }

        _pawnIoMissing = missing;
        UpdatePawnIoHintVisibility();
    }

    private void UpdatePawnIoHintVisibility()
    {
        bool showHint = _pawnIoMissing && !IsFinite(_latestSnapshot.CpuTemperatureCelsius);
        CpuPawnIoHintButton.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CpuPawnIoHintButton_Click(object sender, RoutedEventArgs e) =>
        PawnIoSetupRequested?.Invoke(this, EventArgs.Empty);

    private void PinButton_Click(object sender, RoutedEventArgs e) => SetPinned(!_isPinned);

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => HidePanel();

    internal void HidePanel()
    {
        if (_closed)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        HideRequested?.Invoke(this, EventArgs.Empty);
        Hide();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button can be released between the event and DragMove.
        }
    }

    private void DetailWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        HideRequested?.Invoke(this, EventArgs.Empty);
        Hide();
    }

    private void DetailWindow_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        LocalizationService.Current.CultureChanged -= OnCultureChanged;
    }

    private sealed record DriveRowElements(
        Border Container,
        TextBlock Name,
        TextBlock Details,
        TextBlock Value,
        ProgressBar Progress);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint windowHandle,
        nint insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);
}

internal readonly record struct DetailWindowShowPolicy(
    bool Activate,
    bool RaiseWithoutActivation,
    bool RevealAfterLayout);

internal readonly record struct DetailWindowZOrderRequest(
    nint InsertAfter,
    uint Flags);
