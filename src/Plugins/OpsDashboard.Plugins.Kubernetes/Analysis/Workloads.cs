using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

public enum Health
{
    Healthy,
    Idle,
    Degraded,
    Failing,
}

public sealed record WorkloadRow(WorkloadRef Ref, int Ready, int Desired, int Restarts, IReadOnlyList<string> Images, Health Health)
{
    public string? HelmRelease { get; init; }
    public string? Chart { get; init; }
    public DateTimeOffset? LastRollout { get; init; }
    public int Problems { get; init; }
}

/// <summary>Every workload with ready pods, restarts, images, Helm release and last rollout, and a health verdict.</summary>
public static class Workloads
{
    public static IReadOnlyList<WorkloadRow> Build(ClusterSnapshot s, IReadOnlyList<KubeProblem> problems)
    {
        var owners = new Owners(s);
        var podsByWorkload = s.Pods.Where(p => p.Status?.Reason != "Evicted").ToLookup(owners.WorkloadOf);
        var problemsByWorkload = problems.Where(p => p.Workload is not null).ToLookup(p => p.Workload!);

        WorkloadRow Row(WorkloadRef w, V1ObjectMeta meta, V1PodTemplateSpec? template, int ready, int desired, DateTimeOffset? lastRollout)
        {
            var pods = podsByWorkload[w].ToList();
            var issues = problemsByWorkload[w].ToList();
            var health = issues.Any(p => p.Severity >= Severity.Error) ? Health.Failing
                : issues.Count > 0 || ready < desired ? Health.Degraded
                : desired == 0 ? Health.Idle
                : Health.Healthy;

            return new WorkloadRow(w, ready, desired,
                pods.Sum(p => p.Status?.ContainerStatuses?.Sum(c => c.RestartCount) ?? 0),
                (template?.Spec?.Containers ?? []).Select(c => c.Image).ToList(),
                health)
            {
                HelmRelease = Helm.ReleaseOf(meta),
                Chart = Helm.ChartOf(meta),
                LastRollout = lastRollout ?? pods.Select(p => KubeTime.Of(p.Metadata.CreationTimestamp)).Max(),
                Problems = issues.Count,
            };
        }

        var rows = new List<WorkloadRow>();
        foreach (var d in s.Deployments)
        {
            var w = new WorkloadRef("Deployment", d.Metadata.NamespaceProperty, d.Metadata.Name);
            var newest = s.ReplicaSets
                .Where(r => r.Metadata.NamespaceProperty == w.Namespace && Owners.Controller(r.Metadata) is { Kind: "Deployment" } o && o.Name == w.Name)
                .Max(r => KubeTime.Of(r.Metadata.CreationTimestamp));
            rows.Add(Row(w, d.Metadata, d.Spec?.Template, d.Status?.ReadyReplicas ?? 0, d.Spec?.Replicas ?? 1, newest));
        }
        foreach (var x in s.StatefulSets)
            rows.Add(Row(new WorkloadRef("StatefulSet", x.Metadata.NamespaceProperty, x.Metadata.Name), x.Metadata, x.Spec?.Template,
                x.Status?.ReadyReplicas ?? 0, x.Spec?.Replicas ?? 1, null));
        foreach (var x in s.DaemonSets)
            rows.Add(Row(new WorkloadRef("DaemonSet", x.Metadata.NamespaceProperty, x.Metadata.Name), x.Metadata, x.Spec?.Template,
                x.Status?.NumberReady ?? 0, x.Status?.DesiredNumberScheduled ?? 0, null));
        foreach (var x in s.CronJobs)
        {
            var w = new WorkloadRef("CronJob", x.Metadata.NamespaceProperty, x.Metadata.Name);
            var active = x.Status?.Active?.Count ?? 0;
            rows.Add(Row(w, x.Metadata, x.Spec?.JobTemplate?.Spec?.Template, active, active, KubeTime.Of(x.Status?.LastScheduleTime)));
        }

        return rows.OrderByDescending(r => r.Health).ThenBy(r => r.Ref.Namespace).ThenBy(r => r.Ref.Name).ToList();
    }

    public static IReadOnlyList<V1Pod> PodsOf(ClusterSnapshot s, WorkloadRef workload)
    {
        var owners = new Owners(s);
        return s.Pods.Where(p => owners.WorkloadOf(p) == workload).OrderBy(p => p.Metadata.Name).ToList();
    }
}

/// <summary>Helm's labels and annotations on the objects it installs.</summary>
public static class Helm
{
    public static string? ReleaseOf(V1ObjectMeta meta) =>
        meta.Annotations?.TryGetValue("meta.helm.sh/release-name", out var release) == true ? release
        : meta.Labels?.TryGetValue("app.kubernetes.io/managed-by", out var by) == true && by == "Helm"
          && meta.Labels.TryGetValue("app.kubernetes.io/instance", out var instance) ? instance
        : null;

    public static string? ChartOf(V1ObjectMeta meta) =>
        meta.Labels?.TryGetValue("helm.sh/chart", out var chart) == true ? chart : null;
}
