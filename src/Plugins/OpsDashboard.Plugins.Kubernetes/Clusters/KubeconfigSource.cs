using k8s;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes.Clusters;

/// <summary>
/// Contexts from your own kubeconfig (local clusters, EKS/GKE until their plugins exist…). Only contexts you add to
/// an environment are used. The file is read, never written.
/// </summary>
public sealed class KubeconfigSource : IScopeDiscovery, ISignInProvider, IKubernetesClusterProvider
{
    public const string ProviderName = "kubeconfig";
    public const string ContextKind = ScopeKinds.KubeContext;

    public string Provider => ProviderName;

    public string DisplayName => "kubeconfig";

    public string TopScopesName => "contexts";

    public static string Path =>
        Environment.GetEnvironmentVariable("KUBECONFIG")?.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube", "config");

    public Task<IReadOnlyList<CloudScope>> ListScopesAsync(CloudScope? parent, CancellationToken cancellationToken)
    {
        if (parent is not null)
            return Task.FromResult<IReadOnlyList<CloudScope>>([]);

        var config = KubernetesClientConfiguration.LoadKubeConfig(Path);
        IReadOnlyList<CloudScope> scopes = (config.Contexts ?? [])
            .Select(c => new CloudScope(ProviderName, ContextKind, c.Name, c.Name))
            .OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult(scopes);
    }

    public CloudScope? GetParent(CloudScope scope) => null;

    public string ShowScopeCommand(CloudScope scope) => $"kubectl config get-contexts {scope.Id}";

    public Task<SignInStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path))
        {
            return Task.FromResult(new SignInStatus(false, "kubeconfig file")
            {
                Problem = new Explanation("kubeconfig.missing", "No kubeconfig file",
                    $"There's no kubeconfig at {Path}, so kubeconfig contexts can't be used.",
                    ["Create one with your cluster's CLI (az aks get-credentials, aws eks update-kubeconfig or gcloud container clusters get-credentials), or set KUBECONFIG."],
                    "kubectl config get-contexts"),
            });
        }

        var config = KubernetesClientConfiguration.LoadKubeConfig(Path);
        return Task.FromResult(new SignInStatus(true, "kubeconfig file", $"{config.Contexts?.Count() ?? 0} contexts in {Path}"));
    }

    public Task<ProviderResult<IReadOnlyList<KubernetesCluster>>> ListClustersAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        IReadOnlyList<KubernetesCluster> clusters = scopes
            .Where(s => s.Kind == ContextKind)
            .Select(s => new KubernetesCluster(ProviderName, $"{ProviderName}:{s.Id}", s.Id, "kubeconfig") { Context = s.Id })
            .ToList();
        return Task.FromResult(new ProviderResult<IReadOnlyList<KubernetesCluster>>(clusters, []));
    }

    /// <summary>Not used: kubeconfig contexts are connected directly from the file (see <see cref="KubeClientFactory"/>).</summary>
    public Task<KubernetesConnection> ConnectAsync(KubernetesCluster cluster, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public static KubernetesClientConfiguration Configuration(KubernetesCluster cluster) =>
        KubernetesClientConfiguration.BuildConfigFromConfigFile(Path, currentContext: cluster.Context);
}
