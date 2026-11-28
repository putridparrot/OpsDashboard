using OpsDashboard.Core.Plugins;
using OpsDashboard.Plugins.Kubernetes.Analysis;

namespace OpsDashboard.Plugins.Kubernetes.Cards;

/// <summary>Overview cards: problems in every cluster or one, and one workload.</summary>
public sealed class KubernetesCards : IOverviewCards
{
    public const string Problems = "k8s.problems";
    public const string Workload = "k8s.workload";
    private const string CheckId = "kubernetes.problems";

    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(Problems, "Kubernetes problems", "Crash loops, OOM kills, stuck rollouts… in every cluster, or one (pinned from its row).", typeof(KubeProblemsCard))
        {
            Href = _ => "kubernetes", CheckId = CheckId,
        },
        new(Workload, "Kubernetes workload", "One workload's readiness, restarts, images and problems.", typeof(WorkloadCard))
        {
            Href = key => ParseWorkloadKey(key) is { } k ? KubeLinks.Workload(k.Cluster, k.Workload) : "kubernetes",
            CheckId = CheckId,
            NeedsKey = true,
        },
    ];

    /// <summary>"cluster key|kind|namespace|name" (cluster keys hold ':' and '/', never '|').</summary>
    public static string WorkloadKey(string clusterKey, WorkloadRef w) => $"{clusterKey}|{w.Kind}|{w.Namespace}|{w.Name}";

    public static (string Cluster, WorkloadRef Workload)? ParseWorkloadKey(string? key) =>
        key?.Split('|') is [var cluster, var kind, var ns, var name] ? (cluster, new WorkloadRef(kind, ns, name)) : null;
}
