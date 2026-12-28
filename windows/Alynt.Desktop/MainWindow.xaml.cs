using System.Runtime.InteropServices;
using Alynt.Desktop.Diagnostics;
using Alynt.Desktop.Services;
using Alynt.Desktop.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT.Interop;

namespace Alynt.Desktop;

public sealed partial class MainWindow : Window
{
    private const int SwHide = 0;
    private const int SwShow = 5;

    private readonly nint _windowHandle;
    private readonly AppWindow _appWindow;
    private readonly TrayIconService? _trayIcon;
    private bool _isQuitting;
    private bool _backgroundNoticeShown;

    public MainWindow()
    {
        StartupLog.Write("MainWindow constructor started.");
        ViewModel = new MainViewModel(DispatcherQueue);
        StartupLog.Write("MainViewModel created.");
        InitializeComponent();
        StartupLog.Write("MainWindow XAML initialized.");
        ViewModel.NoticeRaised += OnNoticeRaised;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        StartupLog.Write("Custom title bar configured.");

        _windowHandle = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_windowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        StartupLog.Write($"Native window acquired: 0x{_windowHandle:X}.");
        ConfigureWindow();
        StartupLog.Write("AppWindow configured.");

        try
        {
            _trayIcon = new TrayIconService();
            _trayIcon.OpenRequested += OnTrayOpenRequested;
            _trayIcon.QuitRequested += OnTrayQuitRequested;
            StartupLog.Write("Tray icon initialized.");
        }
        catch (InvalidOperationException error)
        {
            StartupLog.WriteException("Tray icon unavailable", error);
            ShowNotice(new UserNotice(
                NoticeSeverity.Warning,
                "Tray icon unavailable",
                error.Message + " Closing the window will exit Alynt on this system."));
        }
        _appWindow.Closing += OnWindowClosing;
        StartupLog.Write("MainWindow constructor completed.");
    }

    public MainViewModel ViewModel { get; }

    private void ConfigureWindow()
    {
        _appWindow.Title = "Alynt";
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Alynt.ico");
        if (File.Exists(iconPath))
        {
            _appWindow.SetIcon(iconPath);
            // Explorer reads the HWND icons for the hover thumbnail independently of the pinned shortcut.
            SetThumbnailIcons(iconPath);
            Closed += (_, _) => ReleaseThumbnailIcons();
        }

        var display = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        if (display is not null)
        {
            var workArea = display.WorkArea;
            var width = Math.Min(1100, workArea.Width);
            var height = Math.Min(798, workArea.Height);
            _appWindow.Resize(new SizeInt32(width, height));
            _appWindow.Move(new PointInt32(
                workArea.X + Math.Max(0, (workArea.Width - width) / 2),
                workArea.Y + Math.Max(0, (workArea.Height - height) / 2)));
        }

        var titleBar = _appWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonForegroundColor = Microsoft.UI.Colors.White;
        titleBar.ButtonInactiveForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 168, 173, 189);
    }

    private nint _smallIcon, _largeIcon;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hwnd, uint message, nint parameter, nint icon);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private void SetThumbnailIcons(string path)
    {
        const uint imageIcon = 1, fromFile = 0x10, setIcon = 0x0080;
        var dpi = GetDpiForWindow(_windowHandle);
        _smallIcon = LoadImage(0, path, imageIcon, GetSystemMetricsForDpi(49, dpi), GetSystemMetricsForDpi(50, dpi), fromFile);
        _largeIcon = LoadImage(0, path, imageIcon, GetSystemMetricsForDpi(11, dpi), GetSystemMetricsForDpi(12, dpi), fromFile);
        if (_smallIcon != 0) SendMessage(_windowHandle, setIcon, 0, _smallIcon);
        if (_largeIcon != 0) SendMessage(_windowHandle, setIcon, 1, _largeIcon);
    }

    private void ReleaseThumbnailIcons()
    {
        if (_smallIcon != 0) DestroyIcon(_smallIcon);
        if (_largeIcon != 0) DestroyIcon(_largeIcon);
        _smallIcon = _largeIcon = 0;
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleConnectionAsync();
    }

    private async void OnPhoneIpKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await ViewModel.ToggleConnectionAsync();
        }
    }

    private void OnMuteClick(object sender, RoutedEventArgs e) => ViewModel.ToggleMute();

    private async void OnClipboardToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle &&
            (toggle.IsChecked == true) != ViewModel.ClipboardEnabled)
        {
            await ViewModel.SetClipboardEnabledAsync(toggle.IsChecked == true);
        }
    }

    private void OnDashboardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Min(1_000, Math.Max(0, e.NewSize.Width - 16));
        if (width < 140 || width == Dashboard.Width) return;
        Dashboard.Width = width;
        var wide = width >= 740;
        var compact = width < 470;
        TitleStatus.Visibility = width < 395 ? Visibility.Collapsed : Visibility.Visible;
        ConnectColumn.Width = compact ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(ConnectButton, compact ? 0 : 1);
        Grid.SetRow(ConnectButton, compact ? 1 : 0);
        ConnectButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        SecondTileColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(RemoteTile, compact ? 0 : 1);
        Grid.SetRow(RemoteTile, compact ? 1 : 0);
        CameraColumn.Width = wide ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(CameraCard, wide ? 0 : 1);
        Grid.SetColumn(CameraCard, wide ? 1 : 0);
        ThirdTileColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(ClipboardTile, wide ? 0 : compact ? 2 : 1);
        Grid.SetColumn(ClipboardTile, wide ? 2 : 0);
        Grid.SetColumnSpan(ClipboardTile, wide || compact ? 1 : 2);
        var cameraWidth = wide ? (width - 40 - 12) * 2 / 3 : width - 40 - 12;
        CameraViewport.Width = Math.Min(608, cameraWidth - 32);
        CameraViewport.Height = CameraViewport.Width * 9 / 16;
    }

    public void StartInBackground()
    {
        if (_trayIcon != null) ShowWindow(_windowHandle, SwHide);
    }

    private async void OnScreenClick(object sender, RoutedEventArgs e) =>
        await ViewModel.SetScreenAccessAsync(ScreenTile.IsChecked == true);

    private async void OnRemoteClick(object sender, RoutedEventArgs e) =>
        await ViewModel.SetRemoteAccessAsync(RemoteTile.IsChecked == true);

    private void OnNoticeRaised(object? sender, UserNotice notice)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            ShowNotice(notice);
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => ShowNotice(notice));
        }
    }

    private void ShowNotice(UserNotice notice)
    {
        StatusInfoBar.Title = notice.Title;
        StatusInfoBar.Message = notice.Message;
        StatusInfoBar.Severity = notice.Severity switch
        {
            NoticeSeverity.Success => InfoBarSeverity.Success,
            NoticeSeverity.Warning => InfoBarSeverity.Warning,
            NoticeSeverity.Error => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational,
        };
        StatusInfoBar.IsOpen = true;
    }

    private void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isQuitting)
        {
            return;
        }
        if (_trayIcon is null)
        {
            _isQuitting = true;
            _ = ViewModel.DisposeAsync();
            return;
        }

        args.Cancel = true;
        ShowWindow(_windowHandle, SwHide);
        if (!_backgroundNoticeShown)
        {
            _backgroundNoticeShown = true;
            _trayIcon.ShowBackgroundNotice();
        }
    }

    private void OnTrayOpenRequested(object? sender, EventArgs e) => BringToFront();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    public void BringToFront()
    {
        if (_isQuitting) return;
        ShowWindow(_windowHandle, IsIconic(_windowHandle) ? 9 : SwShow);
        Activate();
        SetForegroundWindow(_windowHandle);
    }

    private async void OnTrayQuitRequested(object? sender, EventArgs e)
    {
        _isQuitting = true;
        await ViewModel.DisposeAsync();
        ViewModel.NoticeRaised -= OnNoticeRaised;
        if (_trayIcon is not null)
        {
            _trayIcon.OpenRequested -= OnTrayOpenRequested;
            _trayIcon.QuitRequested -= OnTrayQuitRequested;
            _trayIcon.Dispose();
        }
        Close();
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
}
