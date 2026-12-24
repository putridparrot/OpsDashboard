namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class ChangeFeedTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    private static ArchivedEvent Scaling(string deployment, string message, int minutes, string reason = "ScalingReplicaSet", string kind = "Deployment") =>
        new(Guid.NewGuid().ToString(), "azure:/aks/dev", "shop", kind, deployment, "Normal", reason, message, 1, T0.AddMinutes(minutes), T0.AddMinutes(minutes + 1), "deployment-controller");

    [Fact]
    public void A_new_replica_set_scaled_up_from_nothing_is_a_rollout_once()
    {
        var rollouts = KubeChangeRules.Rollouts(
        [
            Scaling("orders", "Scaled up replica set orders-7d9f8c6b5d to 1", 10),
            Scaling("orders", "Scaled up replica set orders-7d9f8c6b5d to 3", 12),
            Scaling("orders", "Scaled down replica set orders-5b6c7d8e9f to 0", 13),
            Scaling("web", "Scaled up replica set web-6f7c from 0 to 2", 20),
        ]);

        Assert.Equal([("orders", "orders-7d9f8c6b5d", T0.AddMinutes(10)), ("web", "web-6f7c", T0.AddMinutes(20))],
            rollouts.Select(r => (r.Deployment, r.ReplicaSet, r.At)));
    }

    [Fact]
    public void A_workload_cards_key_names_its_cluster_and_workload()
    {
        var workload = new Analysis.WorkloadRef("Deployment", "shop", "orders");
        var key = Cards.KubernetesCards.WorkloadKey("azure:/subscriptions/s/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/dev", workload);

        Assert.Equal(("azure:/subscriptions/s/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/dev", workload), Cards.KubernetesCards.ParseWorkloadKey(key));
        Assert.Null(Cards.KubernetesCards.ParseWorkloadKey("nonsense"));
        Assert.Null(Cards.KubernetesCards.ParseWorkloadKey(null));
    }

    [Fact]
    public void An_autoscaler_growing_a_replica_set_is_not_a_rollout() =>
        Assert.Empty(KubeChangeRules.Rollouts(
        [
            Scaling("web", "Scaled up replica set web-6f7c from 2 to 4", 5),
            Scaling("web", "Back-off restarting failed container", 6, reason: "BackOff", kind: "Pod"),
        ]));
}
