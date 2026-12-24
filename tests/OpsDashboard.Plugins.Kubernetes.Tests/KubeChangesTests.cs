using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Kubernetes;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class KubeChangesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly KubernetesCluster Cluster = new("Azure", "aks-1", "aks-prod", "test") { EnvironmentName = "prod" };
    private static readonly Dictionary<string, KubernetesCluster> Clusters = new() { ["Azure:aks-1"] = Cluster };

    private static ArchivedEvent Scaling(string deployment, string message, int minutes) =>
        new(Guid.NewGuid().ToString(), "Azure:aks-1", "shop", "Deployment", deployment, "Normal", "ScalingReplicaSet", message, 1, T0.AddMinutes(minutes), T0.AddMinutes(minutes), "deployment-controller");

    [Fact]
    public void A_new_replica_set_replacing_the_old_one_is_a_rollout()
    {
        var rollout = Assert.Single(KubeChanges.Rollouts(
        [
            Scaling("orders", "Scaled up replica set orders-7d9f8 to 1 from 0", 0),
            Scaling("orders", "Scaled down replica set orders-5c4b2 to 2 from 3", 1),
            Scaling("orders", "Scaled up replica set orders-7d9f8 to 3 from 1", 2),
        ], Clusters));

        Assert.Equal("orders rolled out on aks-prod", rollout.Title);
        Assert.Equal(ChangeKind.Rollout, rollout.Kind);
        Assert.Equal("prod", rollout.EnvironmentName);
        Assert.Contains("orders-7d9f8 replacing orders-5c4b2", rollout.Detail);
        Assert.Contains("kubernetes/workload", rollout.Href);
    }

    [Fact]
    public void Scaling_one_replica_set_is_not_a_rollout()
    {
        Assert.Empty(KubeChanges.Rollouts(
        [
            Scaling("orders", "Scaled up replica set orders-7d9f8 to 5 from 3", 0),
            Scaling("orders", "Scaled down replica set orders-7d9f8 to 3 from 5", 20),
        ], Clusters));
    }

    [Fact]
    public void Scale_downs_of_another_deployment_dont_count()
    {
        Assert.Empty(KubeChanges.Rollouts(
        [
            Scaling("orders", "Scaled up replica set orders-7d9f8 to 1", 0),
            Scaling("payments", "Scaled down replica set payments-1a2b3 to 0", 1),
        ], Clusters));
    }

    [Fact]
    public void Helm_installs_and_upgrades_in_the_range_are_changes()
    {
        var changes = KubeChanges.HelmChanges(
        [
            new HelmRevisionSeen("Azure:aks-1", "shop", "orders", 1, "deployed", T0.AddHours(-2)),
            new HelmRevisionSeen("Azure:aks-1", "shop", "orders", 7, "failed", T0.AddHours(-1)),
            new HelmRevisionSeen("Azure:aks-1", "shop", "orders", 6, "superseded", T0.AddDays(-3)),
        ], Clusters, T0.AddHours(-6), T0);

        Assert.Equal(["Helm orders installed on aks-prod", "Helm orders upgraded to revision 7 on aks-prod"], changes.Select(c => c.Title));
        Assert.Equal("shop: now failed", changes[1].Detail);
    }
}
