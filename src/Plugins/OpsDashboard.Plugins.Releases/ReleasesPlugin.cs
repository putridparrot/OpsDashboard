using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Plugins.Releases;

/// <summary>
/// Releases: which version of each service runs where, whether a new one made things worse, and what went into it.
/// Cloud-neutral: versions and health come from the telemetry providers, deployments and builds from the cloud plugins.
/// </summary>
public sealed class ReleasesPlugin : IOpsPlugin
{
    public string Id => "releases";

    public string Name => "Releases";

    public string Description =>
        "Spots new versions of each service from its telemetry, compares failures, response times, exceptions and outgoing calls before and after, " +
        "shows what runs where, and what went into each release (build, commits, pull requests, work items). Read-only.";

    public string Group => PluginGroups.Applications;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Releases", "releases", "Rocket", 45)];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IMonitorTask, ReleaseWatchCheck>();
        services.AddSingleton<IChangeFeed, ReleaseChangeSource>();
        services.AddSingleton<IChangeFeed, DeploymentHistoryChangeSource>();
        services.AddSingleton<IDigestContributor, ReleasesDigest>();
    }
}
