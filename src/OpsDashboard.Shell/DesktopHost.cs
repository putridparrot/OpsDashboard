using OpsDashboard.Core.Findings;

namespace OpsDashboard.Shell;

/// <summary>What the native window host (WPF on Windows, Photino elsewhere) can do for the shell.</summary>
public interface IDesktopHost
{
    /// <summary>Whether the window can hide to a tray/notification-area icon.</summary>
    bool SupportsTray { get; }

    /// <summary>Called with the effective theme, e.g. to darken the native title bar.</summary>
    void ThemeChanged(bool isDark);

    /// <summary>Open findings changed; e.g. update the tray icon and tooltip. May be called from any thread.</summary>
    void ShowStatus(DesktopStatus status);

    /// <summary>A desktop notification. May be called from any thread.</summary>
    void Notify(string title, string message);
}
