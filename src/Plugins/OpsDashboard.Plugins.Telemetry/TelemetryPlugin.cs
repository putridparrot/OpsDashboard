using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Telemetry;

/// <summary>
/// Application telemetry: exceptions grouped into issues, investigating one operation end to end, support lookups,
/// slowdowns against the week before, service targets and stray telemetry. Cloud-neutral: it reads whatever the
/// cloud plugins' telemetry providers return (Application Insights on Azure).
/// </summary>
public sealed class TelemetryPlugin : IOpsPlugin
{
    public const string PluginId = "telemetry";

    public string Id => PluginId;

    public string Name => "App telemetry";

    public string Description =>
        "Issues (exceptions grouped, new and regressed), Investigate one request end to end, support lookup, slowdowns against the week before, " +
        "service targets with error budgets, and telemetry that shouldn't be there. Read-only.";

    public string Group => PluginGroups.Applications;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Issues", "issues", "Bug", 46),
        new("Investigate", "investigate", "Search", 47),
        new("Slowdowns", "performance", "TopSpeed", 48),
    ];

    public IReadOnlyList<PluginPart> Parts { get; } =
    [
        new("issues", "Issues", "Exceptions grouped by problem") { Registers = [typeof(IssueWatchCheck), typeof(IssuesDigest)], Pages = ["issues"] },
        new("slowdowns", "Slowdowns", "Calls slower than the week before") { Registers = [typeof(SlowdownCheck)], Pages = ["performance"] },
        new("targets", "Service target alerts", "Findings when a service uses up its error budget too fast") { Registers = [typeof(ServiceTargetCheck)] },
        new("stray", "Stray telemetry", "Services reporting from a developer's machine or without a name") { Registers = [typeof(StrayTelemetryCheck)] },
    ];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IMonitorTask, IssueWatchCheck>();
        services.AddSingleton<IMonitorTask, SlowdownCheck>();
        services.AddSingleton<IMonitorTask, ServiceTargetCheck>();
        services.AddSingleton<IMonitorTask, StrayTelemetryCheck>();
        services.AddSingleton<Core.Digest.IDigestContributor, IssuesDigest>();
    }
}

/// <summary>Kept with the app's settings, so it's exported and imported with them.</summary>
public sealed class TelemetrySettings
{
    /// <summary>Occurrences in a day before a new issue is raised, so one-offs don't page anyone.</summary>
    public int NewIssueMinimum { get; set; } = (int)Core.Telemetry.IssueRules.NewIssueMinimum;

    /// <summary>How far back the stray telemetry check looks each run.</summary>
    public double StrayWindowHours { get; set; } = 1;

    /// <summary>Production-like environments, where unnamed or local services are errors rather than warnings.</summary>
    public List<string> StrictEnvironments { get; set; } = ["prod", "production", "live"];

    public long SlowdownMinRecentCalls { get; set; } = 50;

    public long SlowdownMinBaselineCalls { get; set; } = 100;

    public double SlowdownRatio { get; set; } = 1.5;

    public double SlowdownMinIncreaseMs { get; set; } = 100;

    public Core.Telemetry.PerformanceOptions Performance() => new()
    {
        MinRecentCalls = SlowdownMinRecentCalls,
        MinBaselineCalls = SlowdownMinBaselineCalls,
        Ratio = SlowdownRatio,
        MinIncreaseMs = SlowdownMinIncreaseMs,
    };
}
