using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Desktop.Windows;

public partial class MainWindow : Window
{
    private readonly SettingsService _settings;
    private bool _closeForReal;
    private bool _dark;

    public MainWindow(IServiceProvider services, SettingsService settings)
    {
        InitializeComponent();
        WebView.Services = services;
        _settings = settings;
        SourceInitialized += (_, _) => ApplyTitleBar();
    }

    /// <summary>Lets the next close actually close, even with "close to tray" on.</summary>
    public void AllowClose() => _closeForReal = true;

    public void Restore()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && _settings.Current.Desktop.MinimizeToTray)
            Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_closeForReal && _settings.Current.Desktop.CloseToTray)
        {
            e.Cancel = true;
            Hide();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Application.Current.Shutdown();
    }

    /// <summary>Matches the native title bar to the app's theme.</summary>
    public void SetDarkTitleBar(bool dark)
    {
        _dark = dark;
        ApplyTitleBar();
    }

    private void ApplyTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        var value = _dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
    }

    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
