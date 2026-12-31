using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Snapshots;

namespace OpsDashboard.Plugins.Environments;

/// <summary>
/// Environment snapshots: what's in each environment, what changed between two points in time, and what it costs.
/// Cloud-neutral: resources and cost come from the cloud plugins.
/// </summary>
public sealed class EnvironmentsPlugin : IOpsPlugin
{
    public const string PluginId = "environments";

    public string Id => PluginId;

    public string Name => "Environment snapshots";

    public string Description =>
        "Keeps a snapshot of each environment's resources and daily cost, shows what was added, removed or reconfigured between any two, " +
        "and flags removals, resizes and cost jumps. Read-only.";

    public string Group => PluginGroups.Planning;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Changes and cost", "environments", "Money", 46)];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<SnapshotService>();
        services.AddSingleton<IMonitorTask, SnapshotCheck>();
        services.AddSingleton<IMonitorTask, CostCheck>();
        services.AddSingleton<IChangeFeed, SnapshotChanges>();
        services.AddSingleton<IDigestContributor, SnapshotDigest>();
    }
}

/// <summary>Kept with the app's settings, so it's exported and imported with them.</summary>
public sealed class EnvironmentsSettings
{
    public bool IncludeCost { get; set; } = true;

    /// <summary>A resource group's day must cost this much more than its average…</summary>
    public decimal SpikePercent { get; set; } = 25;

    /// <summary>…and at least this much more, in the bill's currency.</summary>
    public decimal SpikeAmount { get; set; } = 20;

    /// <summary>Resource types whose changes don't matter.</summary>
    public List<string> IgnoreTypes { get; set; } = ["microsoft.insights/components/proactivedetectionconfigs"];
}
