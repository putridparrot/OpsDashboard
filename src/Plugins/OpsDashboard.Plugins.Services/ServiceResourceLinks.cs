using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Services;

/// <summary>Web apps and functions are shown on the services map under their name; telemetry sources open the map.</summary>
public sealed class ServiceResourceLinks : IResourceLinkProvider
{
    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        if (resource.Type.Equals("microsoft.web/sites", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Show on the services map", $"services?select={Uri.EscapeDataString(resource.Name)}");
        else if (resource.Type.Equals("microsoft.insights/components", StringComparison.OrdinalIgnoreCase))
            yield return new ResourceLink("Open the services map", "services");
    }
}
