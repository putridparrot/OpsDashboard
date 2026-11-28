using System.Text.Json;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Settings;

/// <summary>Everything the user configures. Holds no secrets, so it can be exported as-is.</summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public List<EnvironmentDefinition> Environments { get; set; } = [];

    /// <summary>Environments picked in the page header; empty means all.</summary>
    public List<Guid> SelectedEnvironments { get; set; } = [];

    public List<string> DisabledPlugins { get; set; } = [];

    /// <summary>Auto-refresh per page key, in seconds; missing or 0 means off.</summary>
    public Dictionary<string, int> RefreshIntervals { get; set; } = [];

    public ThemeChoice Theme { get; set; } = ThemeChoice.System;

    public DesktopSettings Desktop { get; set; } = new();

    /// <summary>The query library.</summary>
    public List<Queries.SavedQuery> Queries { get; set; } = [];

    /// <summary>Service names hidden from the services map and its check as known noise (test harnesses, local runs…).</summary>
    public List<string> HiddenServices { get; set; } = [];

    /// <summary>The Overview's cards, in order; null until first changed, meaning <see cref="Plugins.Board.Defaults"/>.</summary>
    public List<Plugins.PinnedCard>? OverviewCards { get; set; }

    /// <summary>Each plugin's own settings, by plugin id. Read and write them through <see cref="SettingsService"/>.</summary>
    public Dictionary<string, JsonElement> Plugins { get; set; } = [];
}

public enum ThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>Window behaviour; only hosts with a tray (Windows) use these.</summary>
public sealed class DesktopSettings
{
    public bool MinimizeToTray { get; set; } = true;

    public bool CloseToTray { get; set; }

    /// <summary>Pop up a notification when a new Error or Critical finding opens.</summary>
    public bool NotifyNewProblems { get; set; } = true;
}
