using OpsDashboard.Core.Model;
using OpsDashboard.Core.Queries;

namespace OpsDashboard.Plugins.Queries;

/// <summary>Starter queries, offered for whichever query languages are available.</summary>
internal static class Examples
{
    private static readonly SavedQuery[] All =
    [
        new()
        {
            Name = "Resources by type", Provider = "azure", Kind = "resource-graph",
            Description = "How many of each resource type you have.",
            Text = "Resources\n| summarize count() by type\n| order by count_ desc",
        },
        new()
        {
            Name = "VMs not running", Provider = "azure", Kind = "resource-graph",
            Description = "Virtual machines that are stopped or deallocated.",
            Text = "Resources\n| where type =~ 'microsoft.compute/virtualmachines'\n| extend state = tostring(properties.extended.instanceView.powerState.code)\n| where state !~ 'PowerState/running'\n| project name, resourceGroup, location, state",
            AlertWhenRowsAbove = 0, AlertSeverity = Severity.Warning,
        },
        new()
        {
            Name = "Changes in the last day", Provider = "azure", Kind = "resource-graph",
            Description = "Resource changes Azure recorded in the last 24 hours.",
            Text = "resourcechanges\n| extend changeTime = todatetime(properties.changeAttributes.timestamp)\n| where changeTime > ago(1d)\n| project changeTime, changeType = tostring(properties.changeType), resource = tostring(properties.targetResourceId)\n| order by changeTime desc",
        },
        new()
        {
            Name = "Exceptions by type", Provider = "azure", Kind = "log-analytics",
            Description = "Application Insights exceptions in the time range (pick an Application Insights resource as the target).",
            Text = "exceptions\n| summarize count() by type\n| order by count_ desc",
        },
    ];

    public static IEnumerable<SavedQuery> For(IReadOnlyList<QueryKind> kinds) =>
        All.Where(e => kinds.Any(k => k.Provider == e.Provider && k.Kind == e.Kind))
            .Select(e => new SavedQuery
            {
                Name = e.Name, Description = e.Description, Provider = e.Provider, Kind = e.Kind, Text = e.Text,
                AlertWhenRowsAbove = e.AlertWhenRowsAbove, AlertSeverity = e.AlertSeverity,
            });
}
