using OpsDashboard.Core.Findings;
using OpsDashboard.App;
using Photino.Blazor;

namespace OpsDashboard.Desktop.CrossPlatform;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var startup = AppStartup.Open();
        var host = new PhotinoDesktopHost();

        var builder = PhotinoBlazorAppBuilder.CreateDefault(args);
        startup.ConfigureServices(builder.Services, host);
        builder.RootComponents.Add<Main>("#app");

        var app = builder.Build();
        host.Window = app.MainWindow;
        app.MainWindow
            .SetTitle(PhotinoDesktopHost.Title)
            .SetSize(1440, 920)
            .Center();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            app.MainWindow.ShowMessage("Ops Dashboard hit an unexpected error", e.ExceptionObject.ToString());

        startup.Start(app.Services);
        app.Run();
        startup.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>Photino has no tray or notifications; the open-finding count goes in the window title instead.</summary>
internal sealed class PhotinoDesktopHost : IDesktopHost
{
    public const string Title = "Ops Dashboard";

    public global::Photino.NET.PhotinoWindow? Window { get; set; }

    public bool SupportsTray => false;

    public void ThemeChanged(bool isDark)
    {
    }

    /// <summary>Photino marshals its setters to the UI thread itself.</summary>
    public void ShowStatus(DesktopStatus status) =>
        Window?.SetTitle(status.OpenCount == 0 ? Title : $"{Title} ({status.OpenCount} open)");

    public void Notify(string title, string message)
    {
    }
}
