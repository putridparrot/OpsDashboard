using System.Collections.Concurrent;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.ContainerService;
using Azure.ResourceManager.ContainerService.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// AKS clusters in an environment's subscriptions / resource groups, reached with your Entra sign-in.
/// Clusters that only have local accounts are skipped: their credentials are keys, which this app won't fetch.
/// </summary>
public sealed class AzureKubernetesProvider(
    ArmClient arm, TokenCredential credential, ResourceGraphClient graph, AzureScopeDiscovery discovery) : IKubernetesClusterProvider
{
    /// <summary>The well-known Entra application for the AKS API server.</summary>
    internal const string AksServerScope = "6dae42f8-4368-4678-94ff-3960e28e3630/.default";

    private readonly ConcurrentDictionary<string, (KubernetesConnection Connection, DateTimeOffset At)> _connections = new(StringComparer.OrdinalIgnoreCase);

    public string Provider => ProviderNames.Azure;

    public async Task<ProviderResult<IReadOnlyList<KubernetesCluster>>> ListClustersAsync(
        IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        // Clusters chosen by name are looked up directly, in their own subscriptions.
        if (AzureScopes.Clusters(scopes) is { Count: > 0 } chosen)
        {
            var subscriptions = chosen.Select(c => AzureScopes.SubscriptionOfResource(c.Id)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var (found, _, _) = await graph.QueryAsync(ResourceGraph.BuildClusterQuery(chosen), subscriptions, 500, cancellationToken);
            var clusters = found.SelectMany(ResourceGraph.ParseClusters).ToList();
            var missing = chosen.Where(c => !clusters.Any(k => string.Equals(k.Id, c.Id, StringComparison.OrdinalIgnoreCase)))
                .Select(c => new BlindSpot("AKS", c.DisplayName ?? c.Id, "This cluster wasn't found: it may have been deleted or renamed, or your sign-in can't see its subscription."))
                .ToList();
            return new ProviderResult<IReadOnlyList<KubernetesCluster>>(clusters, missing);
        }

        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, "AKS clusters", cancellationToken);
        if (reachable.Count == 0)
            return new ProviderResult<IReadOnlyList<KubernetesCluster>>([], blindSpots);

        var (pages, _, _) = await graph.QueryAsync(
            ResourceGraph.BuildClusterQuery(reachable), ResourceGraph.SubscriptionIds(reachable), 500, cancellationToken);
        return new ProviderResult<IReadOnlyList<KubernetesCluster>>(pages.SelectMany(ResourceGraph.ParseClusters).ToList(), blindSpots);
    }

    public async Task<KubernetesConnection> ConnectAsync(KubernetesCluster cluster, CancellationToken cancellationToken)
    {
        if (_connections.TryGetValue(cluster.Id, out var cached) && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromHours(1))
            return cached.Connection;

        if (cluster.Properties.GetValueOrDefault("powerState") is "Stopped")
            throw new ExplainedException(AzureRules.AksStopped(cluster.Name));
        if (cluster.Properties.GetValueOrDefault("entraManaged") != "true")
            throw new ExplainedException(AzureRules.AksLocalAccountsOnly(cluster.Name));

        // With Entra integration the "user" kubeconfig holds only the server address and CA certificate (no secret).
        var resource = arm.GetContainerServiceManagedClusterResource(new ResourceIdentifier(cluster.Id));
        var credentials = (await resource.GetClusterUserCredentialsAsync(null, KubeConfigFormat.Exec, cancellationToken)).Value;
        var kubeconfig = credentials.Kubeconfigs.FirstOrDefault()?.Value
            ?? throw new InvalidOperationException($"AKS returned no kubeconfig for {cluster.Name}.");

        var (server, ca) = KubeconfigText.ServerAndCertificate(System.Text.Encoding.UTF8.GetString(kubeconfig));
        var connection = new KubernetesConnection(server, ca, async ct =>
            (await credential.GetTokenAsync(new TokenRequestContext([AksServerScope]), ct)).Token);

        _connections[cluster.Id] = (connection, DateTimeOffset.UtcNow);
        return connection;
    }
}

/// <summary>Reads the first cluster's server and CA from a kubeconfig, without a YAML library.</summary>
internal static class KubeconfigText
{
    public static (string Server, string? CertificateAuthorityData) ServerAndCertificate(string kubeconfig)
    {
        string? server = null;
        string? ca = null;
        foreach (var raw in kubeconfig.Split('\n'))
        {
            var line = raw.Trim();
            if (server is null && line.StartsWith("server:", StringComparison.Ordinal))
                server = Value(line);
            else if (ca is null && line.StartsWith("certificate-authority-data:", StringComparison.Ordinal))
                ca = Value(line);
        }
        return (server ?? throw new FormatException("The kubeconfig has no server address."), ca);
    }

    private static string Value(string line) => line[(line.IndexOf(':') + 1)..].Trim().Trim('"', '\'');
}
