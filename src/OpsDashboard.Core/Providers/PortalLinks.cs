using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <summary>
/// The cloud's own console page for a resource: Azure portal, AWS console or Google Cloud console. Built from the
/// resource's id alone, so any plugin's resources get a link. Pure, so it's unit tested.
/// </summary>
public static class PortalLinks
{
    public const string GoogleConsole = "https://console.cloud.google.com";

    public static ResourceLink? For(string provider, string resourceId) => provider.ToLowerInvariant() switch
    {
        ProviderNames.Azure => Azure(resourceId),
        ProviderNames.Aws => Aws(resourceId),
        ProviderNames.Gcp => Gcp(resourceId),
        _ => null,
    };

    // ---- Azure: an ARM id (or a bare subscription id) -----------------------------------------------------------------

    private static ResourceLink? Azure(string id)
    {
        if (Guid.TryParse(id, out _))
            id = $"/subscriptions/{id}";
        return id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase)
            ? new ResourceLink("Open in the Azure portal", $"https://portal.azure.com/#resource{id}/overview", External: true)
            : null;
    }

    // ---- AWS: an ARN, opened through the console's ARN deep link ------------------------------------------------------

    private static ResourceLink? Aws(string arn)
    {
        var parts = arn.Split(':');
        if (parts.Length < 6 || parts[0] != "arn")
            return null;

        var console = parts[1] switch
        {
            "aws-cn" => "https://console.amazonaws.cn",
            "aws-us-gov" => "https://console.amazonaws-us-gov.com",
            _ => "https://console.aws.amazon.com",
        };
        return new ResourceLink("Open in the AWS console", $"{console}/go/view?arn={Uri.EscapeDataString(arn)}", External: true);
    }

    // ---- GCP: a full resource name, //service.googleapis.com/projects/p/… --------------------------------------------

    private static ResourceLink? Gcp(string name)
    {
        var trimmed = name.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        var service = slash > 0 && trimmed[..slash].Contains('.') ? trimmed[..slash].Split('.')[0] : "";
        var path = slash > 0 && service.Length > 0 ? trimmed[(slash + 1)..] : trimmed;

        // Pair up "collection/id" segments: projects/p/zones/z/instances/vm → {projects: p, zones: z, instances: vm}.
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < segments.Length; i += 2)
            parts[segments[i]] = segments[i + 1];

        var project = parts.GetValueOrDefault("projects") is { } p && p != "_" ? p : null;
        var location = parts.GetValueOrDefault("locations") ?? parts.GetValueOrDefault("zones") ?? parts.GetValueOrDefault("regions");
        string Q() => project is null ? "" : $"?project={Uri.EscapeDataString(project)}";
        ResourceLink Link(string page) => new("Open in the Google Cloud console", $"{GoogleConsole}/{page}{Q()}", External: true);

        var specific = (service, last: segments.Length >= 2 ? segments[^2] : "") switch
        {
            ("compute", "instances") when parts.TryGetValue("zones", out var zone) => Link($"compute/instancesDetail/zones/{zone}/instances/{parts["instances"]}"),
            ("container", "clusters") when location is not null => Link($"kubernetes/clusters/details/{location}/{parts["clusters"]}/details"),
            ("run", "services") when location is not null => Link($"run/detail/{location}/{parts["services"]}"),
            ("cloudfunctions", "functions") when location is not null => Link($"functions/details/{location}/{parts["functions"]}"),
            ("storage", "buckets") => new ResourceLink("Open in the Google Cloud console", $"{GoogleConsole}/storage/browser/{parts["buckets"]}", External: true),
            ("cloudsql" or "sqladmin", "instances") => Link($"sql/instances/{parts["instances"]}/overview"),
            ("pubsub", "topics") => Link($"cloudpubsub/topic/detail/{parts["topics"]}"),
            ("pubsub", "subscriptions") => Link($"cloudpubsub/subscription/detail/{parts["subscriptions"]}"),
            _ => null,
        };

        return specific ?? (project is null ? null
            : new ResourceLink("Open the project in the Google Cloud console", $"{GoogleConsole}/home/dashboard{Q()}", External: true));
    }
}

/// <summary>Built in: every resource from any cloud gets its portal / console link.</summary>
public sealed class PortalResourceLinks : IResourceLinkProvider
{
    public IEnumerable<ResourceLink> LinksFor(CloudResource resource)
    {
        if (PortalLinks.For(resource.Provider, resource.Id) is { } link)
            yield return link;
    }
}
