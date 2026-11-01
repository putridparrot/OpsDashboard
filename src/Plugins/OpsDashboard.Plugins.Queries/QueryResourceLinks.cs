using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Queries;

/// <summary>Log Analytics workspaces and Application Insights resources can be queried straight away.</summary>
public sealed class QueryResourceLinks : IResourceLinkProvider
{
    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        if (resource.Type.Equals("microsoft.operationalinsights/workspaces", StringComparison.OrdinalIgnoreCase)
            || resource.Type.Equals("microsoft.insights/components", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ResourceLink("Write a query against it",
                $"queries?target={Uri.EscapeDataString(resource.Id)}&name={Uri.EscapeDataString(resource.Name)}");
        }
    }
}
