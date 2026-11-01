using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AksTests
{
    private const string Sub = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public void Cluster_query_filters_managed_clusters_in_the_scopes()
    {
        var kql = ResourceGraph.BuildClusterQuery([AzureScopes.ResourceGroup(Sub, "rg-aks")]);

        Assert.Contains($"where type =~ '{ResourceGraph.ClusterType}'", kql);
        Assert.Contains($"(subscriptionId =~ '{Sub}' and resourceGroup =~ 'rg-aks')", kql);
        Assert.Contains("entraManaged = tobool(properties.aadProfile.managed)", kql);
        Assert.DoesNotContain("\r", kql);
    }

    [Fact]
    public void Cluster_rows_become_clusters_with_connection_facts()
    {
        const string json = $$"""
            [{"id":"/subscriptions/{{Sub}}/resourceGroups/rg-aks/providers/Microsoft.ContainerService/managedClusters/prod-aks",
              "name":"prod-aks","location":"uksouth","resourceGroup":"rg-aks","subscriptionId":"{{Sub}}","version":"1.33.2",
              "fqdn":"prod-aks.hcp.uksouth.azmk8s.io","entraManaged":true,"azureRbac":true,"localAccountsDisabled":null,"powerState":"Running"}]
            """;

        var cluster = Assert.Single(ResourceGraph.ParseClusters(json));

        Assert.Equal(("prod-aks", "1.33.2", "prod-aks"), (cluster.Name, cluster.Version, cluster.Context));
        Assert.Equal("true", cluster.Properties["entraManaged"]);
        Assert.Equal("false", cluster.Properties["localAccountsDisabled"]);
        Assert.Equal("Running", cluster.Properties["powerState"]);
        Assert.StartsWith($"az aks get-credentials --subscription {Sub} -g rg-aks -n prod-aks", cluster.GetCredentialsCommand);
    }

    [Fact]
    public void Server_and_ca_are_read_from_an_exec_kubeconfig()
    {
        const string kubeconfig = """
            apiVersion: v1
            clusters:
            - cluster:
                certificate-authority-data: LS0tLS1CRUdJTg==
                server: https://prod-aks.hcp.uksouth.azmk8s.io:443
              name: prod-aks
            users:
            - name: clusterUser_rg-aks_prod-aks
              user:
                exec:
                  command: kubelogin
            """;

        Assert.Equal(("https://prod-aks.hcp.uksouth.azmk8s.io:443", "LS0tLS1CRUdJTg=="), KubeconfigText.ServerAndCertificate(kubeconfig));
    }

    [Fact]
    public async Task Clusters_without_entra_sign_in_are_refused_before_asking_azure_for_credentials()
    {
        var provider = new AzureKubernetesProvider(null!, null!, null!, null!);
        var cluster = new KubernetesCluster(ProviderNames.Azure, "/x", "legacy", "AKS") { Properties = new Dictionary<string, string> { ["entraManaged"] = "false" } };

        var ex = await Assert.ThrowsAsync<ExplainedException>(() => provider.ConnectAsync(cluster, TestContext.Current.CancellationToken));

        Assert.Equal("azure.aks-local-accounts", ex.Explanation.RuleId);
    }

    [Fact]
    public void Missing_cluster_user_role_is_explained()
    {
        var engine = new ExplanationEngine([.. CommonRules.All, .. AzureRules.All]);
        var problem = new ProblemContext("Connecting", "The client does not have authorization to perform action 'Microsoft.ContainerService/managedClusters/listClusterUserCredential/action'")
        {
            Provider = ProviderNames.Azure,
            StatusCode = 403,
            ErrorCode = "AuthorizationFailed",
        };

        Assert.Equal("azure.aks-cluster-user-role", engine.Explain(problem).RuleId);
    }
}
