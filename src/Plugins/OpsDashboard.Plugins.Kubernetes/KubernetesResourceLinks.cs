using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>Managed Kubernetes clusters (AKS, EKS, GKE) open on the Kubernetes page.</summary>
public sealed class KubernetesResourceLinks : IResourceLinkProvider
{
    private static readonly string[] ClusterTypes =
        ["microsoft.containerservice/managedclusters", "aws::eks::cluster", "container.googleapis.com/cluster"];

    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        if (ClusterTypes.Contains(resource.Type, StringComparer.OrdinalIgnoreCase))
            yield return new ResourceLink("Open on the Kubernetes page", "kubernetes");
    }
}
