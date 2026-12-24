using k8s.Models;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public class KubeLimitsTests
{
    private static Dictionary<string, ResourceQuantity> Q(params (string Name, string Amount)[] amounts) =>
        amounts.ToDictionary(a => a.Name, a => new ResourceQuantity(a.Amount));

    private static V1Container C(string? restart = null, params (string, string)[] requests) =>
        new() { Name = "c", RestartPolicy = restart, Resources = new V1ResourceRequirements { Requests = Q(requests) } };

    private static V1Pod Pod(string phase, V1Container[] containers, V1Container[]? init = null) =>
        new() { Metadata = K.Meta("p"), Spec = new V1PodSpec { NodeName = "n1", Containers = containers, InitContainers = init }, Status = new V1PodStatus { Phase = phase } };

    [Fact]
    public void Reads_every_hard_limit_in_a_quota_in_readable_units()
    {
        var quota = new V1ResourceQuota
        {
            Metadata = K.Meta("compute"),
            Status = new V1ResourceQuotaStatus
            {
                Hard = Q(("requests.cpu", "4"), ("requests.memory", "8Gi"), ("pods", "20"), ("persistentvolumeclaims", "5"), ("services", "3")),
                Used = Q(("requests.cpu", "3500m"), ("requests.memory", "6Gi"), ("pods", "18"), ("persistentvolumeclaims", "2")),
            },
        };

        var quotas = KubeLimits.Quotas([quota, new V1ResourceQuota { Metadata = K.Meta("new") }]);

        Assert.Equal(5, quotas.Count);
        Assert.Contains(new QuotaUse("shop", "compute", "requests.cpu", 3.5, 4), quotas);
        Assert.Contains(new QuotaUse("shop", "compute", "requests.memory", 6, 8), quotas);
        Assert.Contains(new QuotaUse("shop", "compute", "pods", 18, 20), quotas);
        Assert.Contains(new QuotaUse("shop", "compute", "persistentvolumeclaims", 2, 5), quotas);
        Assert.Contains(new QuotaUse("shop", "compute", "services", 0, 3), quotas);
    }

    [Fact]
    public void Adds_up_requests_per_node_and_skips_finished_pods()
    {
        var node = new V1Node
        {
            Metadata = new V1ObjectMeta { Name = "n1", Labels = new Dictionary<string, string> { ["kubernetes.azure.com/agentpool"] = "user" } },
            Status = new V1NodeStatus { Allocatable = Q(("cpu", "3860m"), ("memory", "4Gi"), ("pods", "30")) },
        };

        var allocation = Assert.Single(KubeLimits.Allocation([node],
        [
            Pod("Running", [C(null, ("cpu", "500m"), ("memory", "1Gi")), C(null, ("cpu", "250m"))]),
            Pod("Running", [C(null, ("cpu", "100m"), ("memory", "512Mi"))], [C(null, ("cpu", "2"))]),
            Pod("Succeeded", [C(null, ("cpu", "1"))]),
        ]));

        Assert.Equal(new NodeAllocation("n1", "user", 2.75, 3.86, 1.5, 4, 2, 30), allocation);
    }

    [Fact]
    public void Sidecars_count_for_as_long_as_the_pod_runs()
    {
        var pod = Pod("Running", [C(null, ("cpu", "1"))], [C("Always", ("cpu", "200m")), C(null, ("cpu", "500m"))]);

        Assert.Equal(1.2, KubeLimits.Requested(pod, "cpu"), 6);
    }

    [Fact]
    public void Nodes_become_one_sample_per_pool_and_one_per_node()
    {
        var samples = KubeSignals.Samples(K.Cluster with { EnvironmentName = "dev" },
            [new QuotaUse("shop", "compute", "pods", 18, 20)],
            [new NodeAllocation("n1", "user", 1, 4, 2, 8, 10, 30), new NodeAllocation("n2", "user", 2, 4, 1, 8, 5, 30), new NodeAllocation("n3", "", 1, 2, 1, 4, 1, 0)]);

        SignalSample One(string metric, string subject) => samples.Single(s => s.Metric == metric && s.Subject == subject);
        Assert.Equal((18, 20), (One(KubeSignals.Quota, "test/shop/compute/pods").Value, One(KubeSignals.Quota, "test/shop/compute/pods").Limit));
        Assert.Equal((3, 8), (One(KubeSignals.Cpu, "test/user").Value, One(KubeSignals.Cpu, "test/user").Limit));
        Assert.Equal(1, One(KubeSignals.Cpu, "test/nodes").Value);
        Assert.Null(One(KubeSignals.NodePods, "test/n3").Limit);
        Assert.All(samples, s => Assert.Equal("dev", s.EnvironmentName));
    }
}
