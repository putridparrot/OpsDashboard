using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Storage;
using static OpsDashboard.Plugins.Kubernetes.Tests.K;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class InvestigationEvidenceTests
{
    private static ArchivedEvent Event(string name, string reason, string type = "Warning", string message = "", int count = 1, double secondsAfter = 30, string cluster = "kubeconfig:test") =>
        new($"{name}-{reason}-{secondsAfter}", cluster, Ns, "Pod", name, type, reason, message, count, null, Now.AddSeconds(secondsAfter), "kubelet");

    [Fact]
    public void Pod_trouble_becomes_evidence_worst_first_and_routine_events_are_left_out()
    {
        var evidence = KubeEvidence.From(
        [
            Event("payments-7d9f8c6b5-a1b2c", "Unhealthy", message: "Readiness probe failed: HTTP probe failed with statuscode: 503", count: 2),
            Event("payments-7d9f8c6b5-a1b2c", "Unhealthy", message: "Readiness probe failed", count: 3, secondsAfter: 40),
            Event("payments-7d9f8c6b5-a1b2c", "OOMKilling", message: "Memory cgroup out of memory: Killed process 4242 (dotnet)"),
            Event("payments-7d9f8c6b5-a1b2c", "Pulled", type: "Normal", message: "Container image already present"),
        ], Now, Now.AddMinutes(1));

        Assert.Equal(2, evidence.Count);
        Assert.Equal(Severity.Error, evidence[0].Severity);
        Assert.Contains("OOMKilled", evidence[0].Title);
        Assert.Contains("failed its health probe", evidence[1].Title);
        Assert.Contains("(5 times)", evidence[1].Detail);
        Assert.Equal("kubernetes/workload?cluster=kubeconfig%3Atest&kind=Deployment&ns=shop&name=payments", evidence[0].Href);
    }

    [Theory]
    [InlineData("payments-7d9f8c6b5-a1b2c", "Deployment", "payments")]
    [InlineData("orders-api-5c8f9b7d4-xk2lq", "Deployment", "orders-api")]
    [InlineData("redis-0", "Pod", "redis-0")]
    public void A_pod_name_says_which_deployment_it_belongs_to(string pod, string kind, string workload)
    {
        var w = KubeEvidence.WorkloadOf(Event(pod, "Killing"));

        Assert.Equal((kind, workload), (w.Kind, w.Name));
    }

    [Fact]
    public void The_archive_finds_events_about_the_pods_in_the_window_and_these_clusters_only()
    {
        using var db = LocalDatabase.InMemory();
        var archive = new EventArchive(db);
        Corev1Event E(string uid, string pod, double secondsAfter, string reason = "BackOff") => new()
        {
            Metadata = new V1ObjectMeta { Uid = uid, NamespaceProperty = Ns },
            InvolvedObject = new V1ObjectReference { Kind = "Pod", Name = pod, NamespaceProperty = Ns },
            Type = "Warning", Reason = reason, Message = "Back-off restarting failed container",
            LastTimestamp = Now.AddSeconds(secondsAfter).UtcDateTime, FirstTimestamp = Now.AddSeconds(secondsAfter).UtcDateTime, Count = 1,
        };
        archive.Save("kubeconfig:test", [E("1", "payments-a", 10), E("2", "payments-a", -3600), E("3", "orders-b", 10), E("4", "payments-a", 7200)]);
        archive.Save("kubeconfig:other", [E("5", "payments-a", 10)]);

        var found = archive.ForNames(["kubeconfig:test"], ["payments-a"], Now, Now.AddMinutes(5));

        Assert.Equal(["1"], found.Select(e => e.Uid));
    }
}
