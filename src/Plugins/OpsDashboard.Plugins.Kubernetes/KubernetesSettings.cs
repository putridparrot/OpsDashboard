using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes;

public sealed class KubernetesSettings
{
    /// <summary>Namespaces to watch per cluster (key: <see cref="ClusterKeys.Of"/>). Missing means the default scope.</summary>
    public Dictionary<string, List<string>> Namespaces { get; set; } = [];

    /// <summary>Where each cluster is read from (key: <see cref="ClusterKeys.Of"/>). Missing means automatic.</summary>
    public Dictionary<string, ClusterSource> Sources { get; set; } = [];

    /// <summary>Kubernetes keeps events for about an hour; the app keeps its own copy this long.</summary>
    public int EventRetentionDays { get; set; } = 7;
}

public enum ClusterSource
{
    /// <summary>The cluster's API; its cloud's monitoring if that can't be used.</summary>
    Automatic,
    Api,
    Monitoring,
}

public static class ClusterKeys
{
    public static string Of(KubernetesCluster cluster) => $"{cluster.Provider}:{cluster.Id}";
}

/// <summary>Which namespaces are watched: the ones chosen, or by default everything except system namespaces.</summary>
public static class NamespaceScope
{
    private static readonly HashSet<string> SystemNamespaces = new(StringComparer.Ordinal)
    {
        "gatekeeper-system", "calico-system", "tigera-operator", "app-routing-system", "aks-command", "azure-arc",
    };

    public static bool IsSystem(string ns) => ns.StartsWith("kube-", StringComparison.Ordinal) || SystemNamespaces.Contains(ns);

    public static Func<string, bool> For(IReadOnlyCollection<string>? chosen) =>
        chosen is { Count: > 0 } ? chosen.Contains : ns => !IsSystem(ns);

    public static string Describe(IReadOnlyCollection<string>? chosen) =>
        chosen is { Count: > 0 } ? string.Join(", ", chosen.Order()) : "all except system namespaces";
}
