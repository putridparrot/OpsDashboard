namespace OpsDashboard.Core.Model;

/// <summary>
/// A piece of cloud an environment covers: an Azure subscription or resource group, an AWS account + region,
/// a GCP project. <see cref="Kind"/> and <see cref="Id"/> are interpreted by the provider plugin.
/// </summary>
public sealed record CloudScope(string Provider, string Kind, string Id, string? DisplayName = null)
{
    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Id : $"{DisplayName} ({Id})";

    public bool SameAs(CloudScope other) =>
        string.Equals(Provider, other.Provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Kind, other.Kind, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Typed filter text: every space-separated part must appear somewhere in the name or id, ignoring case, so
    /// "dev-rg" or "dev web" narrow a long list. Empty text matches everything.
    /// </summary>
    public bool Matches(string? filter) =>
        string.IsNullOrWhiteSpace(filter)
        || filter.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(part =>
            (DisplayName?.Contains(part, StringComparison.OrdinalIgnoreCase) ?? false) || Id.Contains(part, StringComparison.OrdinalIgnoreCase));
}

public static class ScopeKinds
{
    public const string Subscription = "subscription";
    public const string ResourceGroup = "resourceGroup";

    /// <summary>
    /// One application telemetry source (e.g. an Application Insights resource), by its id. When an environment lists
    /// any, the services map reads exactly those instead of looking for them in the environment's other scopes, so a
    /// source kept in another subscription or a shared monitoring group can be included.
    /// </summary>
    public const string Telemetry = "telemetry";

    /// <summary>
    /// One Kubernetes cluster, by id. When an environment lists any, only those clusters are read, instead of every
    /// cluster found in its other scopes (e.g. one cluster of several in a shared subscription).
    /// </summary>
    public const string Cluster = "cluster";

    /// <summary>A context from your own kubeconfig: also a cluster picked by name.</summary>
    public const string KubeContext = "context";

    /// <summary>The scope names one cluster (from a cloud or your kubeconfig) rather than an area to search.</summary>
    public static bool IsPickedCluster(string kind) => kind is Cluster or KubeContext;
}
