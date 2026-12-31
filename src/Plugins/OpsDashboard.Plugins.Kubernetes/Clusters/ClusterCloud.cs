namespace OpsDashboard.Plugins.Kubernetes.Clusters;

/// <summary>Which cloud runs a cluster, as far as its context name tells.</summary>
public enum ClusterCloud
{
    /// <summary>A renamed context, an AKS or local cluster: the name doesn't say.</summary>
    Unknown,
    Eks,
    Gke,
}

public static class ClusterClouds
{
    /// <summary>
    /// From the names the clouds' own tools give a context: <c>aws eks update-kubeconfig</c> uses the cluster's ARN, eksctl
    /// <c>user@cluster.region.eksctl.io</c>, and gcloud <c>gke_project_location_cluster</c>.
    /// </summary>
    public static ClusterCloud Of(string? context) => context switch
    {
        null => ClusterCloud.Unknown,
        _ when context.StartsWith("arn:aws", StringComparison.OrdinalIgnoreCase) && context.Contains(":eks:", StringComparison.OrdinalIgnoreCase) => ClusterCloud.Eks,
        _ when context.EndsWith(".eksctl.io", StringComparison.OrdinalIgnoreCase) => ClusterCloud.Eks,
        _ when context.StartsWith("gke_", StringComparison.OrdinalIgnoreCase) => ClusterCloud.Gke,
        _ => ClusterCloud.Unknown,
    };
}
