using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Plugins;

namespace OpsDashboard.Plugins.Timeline;

/// <summary>
/// Planned work that holds findings back, and the daily digest. The digest's sections come from the core and from every
/// plugin. (The Timeline itself is an app page.)
/// </summary>
public sealed class TimelinePlugin : IOpsPlugin
{
    public const string PluginId = "timeline";

    public string Id => PluginId;

    public string Name => "Planned work and digest";

    public string Description =>
        "Planned work that holds findings back (and shows on the Timeline), and a daily digest, optionally posted to Teams " +
        "(the app's only write, off by default).";

    public string Group => PluginGroups.Planning;

    public IReadOnlyList<NavItem> NavItems { get; } =
    [
        new("Planned work", "planned-work", "CalendarClock", 44),
        new("Digest", "digest", "News", 45),
    ];

    public void ConfigureServices(IServiceCollection services)
    {
    }
}
