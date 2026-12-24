using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Timeline;

/// <summary>
/// The timeline (changes, findings and planned work in one place), planned work that holds findings back, and the daily
/// digest. The data comes from the core and from every plugin's change sources and digest sections.
/// </summary>
public sealed class TimelinePlugin : IOpsPlugin
{
    public const string PluginId = "timeline";

    public string Id => PluginId;

    public string Name => "Timeline and digest";

    public string Description =>
        "What happened when: deployments, rollouts, configuration and resource changes, provider events and findings on one timeline; " +
        "planned work that holds findings back; and a daily digest, optionally posted to Teams (the app's only write, off by default).";

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Timeline", "timeline", "History", 43),
        new("Planned work", "planned-work", "CalendarClock", 44),
        new("Digest", "digest", "News", 45),
    ];

    public void ConfigureServices(IServiceCollection services)
    {
    }
}
