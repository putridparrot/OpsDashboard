using Microsoft.Extensions.DependencyInjection;
using OpsDashboard.Core.Plugins;
using OpsDashboard.Core.Queries;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Queries;

/// <summary>
/// The query library: write, save and run queries in any language a provider plugin offers (KQL for Azure), and pin
/// them to the Overview to run on a schedule.
/// </summary>
public sealed class QueriesPlugin : IOpsPlugin
{
    public string Id => "queries";

    public string Name => "Queries";

    public string Description => "A library of saved queries (e.g. KQL) you can run, and pin to the Overview to run on a schedule with an alert.";

    public string Group => PluginGroups.Numbers;

    public IReadOnlyList<NavItem> NavItems { get; } = [new("Queries", "queries", "DocumentSearch", 70)];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IOverviewContributor, PinnedQueries>();
        services.AddSingleton<Core.Providers.IResourceLinkProvider, QueryResourceLinks>();
    }
}

/// <summary>Puts each pinned query on the Overview, coloured by its alert.</summary>
public sealed class PinnedQueries : IOverviewContributor
{
    private readonly QueryService _queries;

    public PinnedQueries(QueryService queries, SettingsService settings)
    {
        _queries = queries;
        queries.Ran += _ => Changed?.Invoke();
        settings.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public IReadOnlyList<OverviewItem> Items() =>
        _queries.Saved.Where(q => q.Pinned)
            .Select(q => new OverviewItem($"query:{q.Id}", q.Name, typeof(PinnedQueryCard), new Dictionary<string, object?> { ["QueryId"] = q.Id })
            {
                Order = 200,
                Severity = _queries.Latest(q.Id)?.Alert,
            })
            .ToList();
}
