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

    /// <summary>Parts of plugins that are off, as <see cref="Plugins.PluginPart.KeyOf"/> names them, e.g. "azure/messaging".</summary>
    public List<string> DisabledParts { get; set; } = [];

    /// <summary>How the plugins' pages are arranged in the menu.</summary>
    public Plugins.MenuSettings Menu { get; set; } = new();

    /// <summary>Auto-refresh per page key, in seconds; missing or 0 means off.</summary>
    public Dictionary<string, int> RefreshIntervals { get; set; } = [];

    public ThemeChoice Theme { get; set; } = ThemeChoice.System;

    public DesktopSettings Desktop { get; set; } = new();

    /// <summary>The query library.</summary>
    public List<Queries.SavedQuery> Queries { get; set; } = [];

    /// <summary>The service catalogue: owners, links, health checks and targets.</summary>
    public List<Catalog.ServiceInfo> Services { get; set; } = [];

    /// <summary>How findings clear themselves.</summary>
    public FindingSettings Findings { get; set; } = new();

    /// <summary>The daily digest. The Teams webhook address is not here: it's kept on this machine only.</summary>
    public DigestSettings Digest { get; set; } = new();

    /// <summary>Service names hidden from the services map, issues, releases and their checks as known noise (test harnesses, local runs…).</summary>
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

public sealed class FindingSettings
{
    /// <summary>Mark a finding Cleared once its check stops reporting it.</summary>
    public bool AutoClear { get; set; } = true;

    /// <summary>…after it hasn't been reported for this many minutes, so one quiet run doesn't clear it.</summary>
    public int ClearAfterMinutes { get; set; } = 30;
}

public sealed class DigestSettings
{
    /// <summary>Post the digest to Teams each morning (needs a webhook address on this machine).</summary>
    public bool PostToTeams { get; set; }

    /// <summary>Local hour of the day to post it, 0–23.</summary>
    public int Hour { get; set; } = 8;

    /// <summary>Environment names to cover; empty means all.</summary>
    public List<string> Environments { get; set; } = [];

    /// <summary>Skip Saturdays and Sundays (Monday's digest then covers the weekend).</summary>
    public bool SkipWeekends { get; set; } = true;
}
