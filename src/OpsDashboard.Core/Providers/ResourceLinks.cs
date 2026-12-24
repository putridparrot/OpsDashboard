using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <param name="Url">An app route (e.g. "kubernetes") or, when <paramref name="External"/>, a web address opened in the browser.</param>
public sealed record ResourceLink(string Title, string Url, bool External = false);

/// <summary>
/// Lets plugins offer places to go from a resource: the cloud's own portal, or an app page that shows it (Kubernetes
/// for AKS clusters, the services map for App Services…). Register implementations as singletons.
/// </summary>
public interface IResourceLinkProvider
{
    IEnumerable<ResourceLink> LinksFor(CloudResource resource);
}

/// <summary>Opens web addresses in the user's browser rather than inside the app window.</summary>
public interface IExternalLinks
{
    void Open(string url);

    /// <summary>Shows a file this app saved in Explorer, Finder or the file manager.</summary>
    void ShowFile(string path) { }
}
