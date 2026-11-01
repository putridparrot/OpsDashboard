using System;
using System.Windows;
using OpsDashboard.Core.Findings;
using OpsDashboard.App;

namespace OpsDashboard.Desktop.Windows;

/// <summary>Tray icon, notifications and title bar for the shell. Calls can come from any thread.</summary>
internal sealed class WindowsDesktopHost : IDesktopHost
{
    private MainWindow? _window;
    private TrayIcon? _tray;
    private DesktopStatus? _status;

    public bool SupportsTray => true;

    public void Attach(MainWindow window, TrayIcon tray)
    {
        _window = window;
        _tray = tray;
        if (_status is not null)
            tray.Show(_status);
    }

    public void ThemeChanged(bool isDark) => OnUiThread(() => _window?.SetDarkTitleBar(isDark));

    public void ShowStatus(DesktopStatus status) => OnUiThread(() =>
    {
        _status = status;
        _tray?.Show(status);
    });

    /// <summary>Only when the window isn't in front: no point interrupting while you're looking at it.</summary>
    public void Notify(string title, string message) => OnUiThread(() =>
    {
        if (_window is null || !_window.IsVisible || !_window.IsActive)
            _tray?.Notify(title, message);
    });

    private static void OnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;
        if (dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
