namespace OpsDashboard.Core.Providers;

/// <summary>A Kubernetes cluster found in an environment's cloud scopes (AKS, EKS, GKE…).</summary>
public sealed record KubernetesCluster(string Provider, string Id, string Name, string Source)
{
    public string? Location { get; init; }
    public string? Version { get; init; }
    public string? EnvironmentName { get; init; }

    /// <summary>The kubectl context name to use in "see it yourself" commands.</summary>
    public string Context { get; init; } = "";

    /// <summary>How to get a kubectl context for this cluster, e.g. <c>az aks get-credentials …</c>.</summary>
    public string? GetCredentialsCommand { get; init; }

    /// <summary>The cloud monitoring that collects this cluster's state and logs, e.g. "Container Insights". Null when it isn't turned on.</summary>
    public string? MonitoringSource { get; init; }

    /// <summary>False when its API can't be used with your own sign-in at all, so there's no point trying.</summary>
    public bool ApiSupported { get; init; } = true;

    /// <summary>The cluster is turned off.</summary>
    public bool Stopped { get; init; }

    /// <summary>Provider-specific facts the provider needs again when connecting.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// How to reach a cluster's API server with the engineer's own cloud identity: no stored keys, only short-lived
/// bearer tokens.
/// </summary>
/// <param name="CertificateAuthorityData">Base64 PEM, as in a kubeconfig.</param>
public sealed record KubernetesConnection(string Server, string? CertificateAuthorityData, Func<CancellationToken, ValueTask<string>> GetToken);

public interface IKubernetesClusterProvider
{
    string Provider { get; }

    Task<ProviderResult<IReadOnlyList<KubernetesCluster>>> ListClustersAsync(IReadOnlyList<Model.CloudScope> scopes, CancellationToken cancellationToken);

    Task<KubernetesConnection> ConnectAsync(KubernetesCluster cluster, CancellationToken cancellationToken);
}
