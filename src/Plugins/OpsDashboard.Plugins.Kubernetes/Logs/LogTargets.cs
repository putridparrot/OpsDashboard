using OpsDashboard.Ui;

namespace OpsDashboard.Plugins.Kubernetes.Logs;

public sealed record LogWorkload(string Kind, string Namespace, string Name);

public sealed record LogPod(string Namespace, string Name);

/// <summary>What can be followed: suggestions to type, and the running pods (by cluster) to count matches against. Pure.</summary>
public sealed record LogTargets(IReadOnlyList<Suggestion> Suggestions, IReadOnlyList<(string Cluster, string Pod)> RunningPods)
{
    public static LogTargets Empty { get; } = new([], []);

    /// <summary>Workloads first (with how many of their pods are running), then the individual pods.</summary>
    public static LogTargets For(string cluster, IReadOnlyList<LogWorkload> workloads, IReadOnlyList<LogPod> running)
    {
        var suggestions = workloads
            .Select(w =>
            {
                var pods = running.Count(p => p.Namespace == w.Namespace && p.Name.StartsWith(w.Name + "-", StringComparison.Ordinal));
                return (Workload: w, Pods: pods);
            })
            .OrderByDescending(x => x.Pods > 0)
            .ThenBy(x => x.Workload.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new Suggestion(x.Workload.Name,
                $"{x.Workload.Kind} · {x.Workload.Namespace} · {cluster} · {(x.Pods == 1 ? "1 pod" : $"{x.Pods} pods")}"))
            .Concat(running.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new Suggestion(p.Name, $"pod · {p.Namespace} · {cluster}")))
            .ToList();
        return new LogTargets(suggestions, running.Select(p => (cluster, p.Name)).ToList());
    }

    public static LogTargets Combine(IEnumerable<LogTargets> parts)
    {
        var list = parts.ToList();
        return new LogTargets(list.SelectMany(p => p.Suggestions).ToList(), list.SelectMany(p => p.RunningPods).ToList());
    }

    /// <summary>"matches 3 running pods in 2 clusters" for what's typed so far.</summary>
    public string Describe(string? match)
    {
        if (string.IsNullOrWhiteSpace(match))
            return "";
        var hits = RunningPods.Where(p => LogText.PodMatches(p.Pod, match)).ToList();
        if (hits.Count == 0)
            return "no running pod's name contains this (yet)";
        var clusters = hits.Select(h => h.Cluster).Distinct().Count();
        return $"matches {hits.Count} running pod{(hits.Count == 1 ? "" : "s")}{(clusters > 1 ? $" in {clusters} clusters" : "")}";
    }
}
