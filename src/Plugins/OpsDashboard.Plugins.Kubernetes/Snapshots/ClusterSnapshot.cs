using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>Everything read from one cluster in one pass, limited to the watched namespaces.</summary>
public sealed record ClusterSnapshot(KubernetesCluster Cluster, DateTimeOffset TakenAt)
{
    /// <summary>Every namespace, for the namespace picker.</summary>
    public IReadOnlyList<string> AllNamespaces { get; init; } = [];
    public IReadOnlyList<string> Namespaces { get; init; } = [];
    public IReadOnlyList<V1Node> Nodes { get; init; } = [];
    public IReadOnlyList<V1Pod> Pods { get; init; } = [];
    public IReadOnlyList<V1Deployment> Deployments { get; init; } = [];
    public IReadOnlyList<V1StatefulSet> StatefulSets { get; init; } = [];
    public IReadOnlyList<V1DaemonSet> DaemonSets { get; init; } = [];
    public IReadOnlyList<V1ReplicaSet> ReplicaSets { get; init; } = [];
    public IReadOnlyList<V1Job> Jobs { get; init; } = [];
    public IReadOnlyList<V1CronJob> CronJobs { get; init; } = [];
    public IReadOnlyList<V2HorizontalPodAutoscaler> Autoscalers { get; init; } = [];
    public IReadOnlyList<Corev1Event> Events { get; init; } = [];
    public IReadOnlyList<V1Ingress> Ingresses { get; init; } = [];
    public IReadOnlyList<V1Service> Services { get; init; } = [];
    public IReadOnlyList<V1EndpointSlice> EndpointSlices { get; init; } = [];
    public IReadOnlyList<HttpRouteInfo> HttpRoutes { get; init; } = [];
    public IReadOnlyList<HelmRelease> HelmReleases { get; init; } = [];
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];

    /// <summary>
    /// What wasn't read and why, when that's expected rather than a gap: namespaces you can't read that you didn't
    /// name, or nodes with namespace-scoped access. Shown on the page, not raised as blind spots.
    /// </summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>"kubectl --context … " for see-it-yourself commands.</summary>
    public string Kubectl(string args) => Commands.Kubectl(Cluster, args);
}

public static class Commands
{
    public static string Kubectl(KubernetesCluster cluster, string args) =>
        string.IsNullOrEmpty(cluster.Context) ? $"kubectl {args}" : $"kubectl --context {cluster.Context} {args}";
}

/// <summary>A Gateway API HTTPRoute, reduced to what routing checks need.</summary>
public sealed record HttpRouteInfo(string Namespace, string Name, IReadOnlyList<string> Hostnames, IReadOnlyList<string> Gateways, IReadOnlyList<HttpRouteRule> Rules);

public sealed record HttpRouteRule(string Path, IReadOnlyList<(string Namespace, string Service, int? Port)> Backends);

/// <summary>A Helm release, from its release record's labels only (the record's contents hold values and are never read).</summary>
public sealed record HelmRelease(string Namespace, string Name, int Revision, string Status, DateTimeOffset? Modified, int Revisions);

public static class KubeTime
{
    public static DateTimeOffset? Of(DateTime? value) =>
        value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, v.Kind == DateTimeKind.Local ? DateTimeKind.Local : DateTimeKind.Utc)) : null;

    /// <summary>When an event last happened, whichever timestamp field the emitter used.</summary>
    public static DateTimeOffset? Of(Corev1Event e) =>
        Of(e.LastTimestamp) ?? Of(e.EventTime) ?? Of(e.FirstTimestamp) ?? Of(e.Metadata?.CreationTimestamp);
}
