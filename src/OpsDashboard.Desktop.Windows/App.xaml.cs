using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Settings;
using OpsDashboard.App;

namespace OpsDashboard.Desktop.Windows;

public partial class App : Application
{
    private AppStartup? _startup;
    private ServiceProvider? _services;
    private MainWindow? _window;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        _startup = AppStartup.Open();
        var host = new WindowsDesktopHost();

        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
#if DEBUG
        services.AddBlazorWebViewDeveloperTools();
#endif
        _startup.ConfigureServices(services, host);
        _services = services.BuildServiceProvider();

        // Paint the window and WebView2 in the right theme from the first frame, before the page loads.
        var settings = _services.GetRequiredService<SettingsService>();
        var dark = StartsDark(settings.Current.Theme);
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", dark ? "FF292929" : "FFFFFFFF");

        _window = new MainWindow(_services, settings);
        _window.Background = new System.Windows.Media.SolidColorBrush(dark
            ? System.Windows.Media.Color.FromRgb(0x29, 0x29, 0x29)
            : System.Windows.Media.Colors.White);
        _window.SetDarkTitleBar(dark);
        _tray = new TrayIcon(_window.Restore, ExitFromTray);
        _window.Icon = TrayIcon.WindowIcon();
        host.Attach(_window, _tray);

        _startup.Start(_services);
        _window.Show();
    }

    /// <summary>The only way out when "close to tray" is on: the tray menu's Exit.</summary>
    private void ExitFromTray()
    {
        _window?.AllowClose();
        Shutdown();
    }

    /// <summary>"System" follows Windows' app mode (Settings → Personalisation → Colours).</summary>
    private static bool StartsDark(ThemeChoice theme) => theme switch
    {
        ThemeChoice.Dark => true,
        ThemeChoice.Light => false,
        _ => Microsoft.Win32.Registry.GetValue(
                 @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0,
    };

    /// <summary>How long shutdown may take before the process exits anyway.</summary>
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(5);

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();

        // Dispose off the UI thread: anything awaited without ConfigureAwait(false) would otherwise post its
        // continuation back to this (blocked) dispatcher and deadlock, leaving a windowless process behind.
        // The time limit means a hung connection can't keep the process alive either.
        var startup = _startup;
        var services = _services;
        var cleanup = Task.Run(async () =>
        {
            if (startup is not null)
                await startup.DisposeAsync();
            if (services is not null)
                await services.DisposeAsync();
        });
        try
        {
            cleanup.Wait(ShutdownLimit);
        }
        catch (AggregateException)
        {
            // Exiting regardless; nothing useful to do with a failed dispose here.
        }

        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.ToString(), "Ops Dashboard hit an unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
