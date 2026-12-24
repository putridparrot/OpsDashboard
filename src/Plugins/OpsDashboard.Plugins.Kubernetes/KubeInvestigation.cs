using System.Text.RegularExpressions;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Clusters;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>
/// Tells Investigate what happened to the pods that served an operation. Telemetry on Kubernetes usually records the pod
/// name as the instance (App Insights' cloud_RoleInstance), so the investigation's instances are pod names. Reads the
/// local event archive, which the Kubernetes check fills, so it works after Kubernetes has forgotten the events.
/// </summary>
public sealed class KubeInvestigationContributor(ClusterDirectory clusters, EventArchive archive) : IInvestigationContributor
{
    public string Name => "Kubernetes";

    public async Task<IReadOnlyList<InvestigationEvidence>> GetEvidenceAsync(InvestigationScope scope, CancellationToken cancellationToken)
    {
        if (scope.Instances.Count == 0)
            return [];
        var list = await clusters.ListAsync(scope.Environments, cancellationToken);
        var keys = list.Clusters.Select(ClusterKeys.Of).ToHashSet(StringComparer.Ordinal);
        // Events can come in a little after the operation (an OOM kill a few seconds later), so look a bit past it.
        var events = archive.ForNames(keys, scope.Instances, scope.From, scope.To.AddMinutes(5));
        return KubeEvidence.From(events, scope.From, scope.To);
    }
}

/// <summary>Turns archived events about the pods that served an operation into evidence. Pure, so it is unit tested.</summary>
public static class KubeEvidence
{
    private static readonly Regex DeploymentPod = new(@"^(?<name>.+)-[a-z0-9]{6,10}-[a-z0-9]{5}$", RegexOptions.CultureInvariant);

    public static IReadOnlyList<InvestigationEvidence> From(IReadOnlyList<ArchivedEvent> events, DateTimeOffset from, DateTimeOffset to) =>
        events
            .GroupBy(e => (e.Cluster, e.Namespace, e.Name, e.Reason))
            .Select(g => (Event: g.MaxBy(e => e.LastSeen)!, Count: g.Sum(e => e.Count)))
            .Select(x => Describe(x.Event, x.Count))
            .OfType<InvestigationEvidence>()
            .OrderByDescending(e => e.Severity)
            .ThenBy(e => e.At)
            .ToList();

    private static InvestigationEvidence? Describe(ArchivedEvent e, int count)
    {
        var pod = $"{e.Kind} {e.Name}".Trim();
        var reason = e.Reason;
        (Severity Severity, string Title)? what = reason switch
        {
            _ when reason.Contains("OOM", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("OOMKilled", StringComparison.Ordinal) =>
                (Severity.Error, $"{pod} ran out of memory (OOMKilled)"),
            "Evicted" => (Severity.Error, $"{pod} was evicted"),
            "BackOff" or "CrashLoopBackOff" => (Severity.Error, $"{pod} kept crashing and restarting"),
            "Unhealthy" => (Severity.Warning, $"{pod} failed its health probe"),
            "Killing" => (Severity.Warning, $"{pod} was stopped"),
            "FailedScheduling" => (Severity.Warning, $"{pod} couldn't be scheduled"),
            "FailedMount" or "FailedAttachVolume" => (Severity.Warning, $"{pod} couldn't mount a volume"),
            "Failed" when e.Message.Contains("pull", StringComparison.OrdinalIgnoreCase) => (Severity.Warning, $"{pod} couldn't pull its image"),
            "Started" => (Severity.Info, $"{pod} started"),
            _ when e.Type.Equals("Warning", StringComparison.OrdinalIgnoreCase) => (Severity.Warning, $"{pod}: {reason}"),
            _ => null,
        };
        if (what is not { } w)
            return null;
        return new InvestigationEvidence(w.Severity, $"{w.Title} at {e.LastSeen.ToLocalTime():HH:mm:ss}")
        {
            Detail = $"{e.Message}{(count > 1 ? $" ({count} times)" : "")} · namespace {e.Namespace}",
            Source = "Kubernetes",
            Href = KubeLinks.Workload(e.Cluster, WorkloadOf(e)),
            At = e.LastSeen,
        };
    }

    /// <summary>Best guess from the name alone: "payments-7d9f8c6b5-a1b2c" belongs to deployment "payments".</summary>
    public static WorkloadRef WorkloadOf(ArchivedEvent e) =>
        e.Kind == "Pod" && DeploymentPod.Match(e.Name) is { Success: true } m
            ? new WorkloadRef("Deployment", e.Namespace, m.Groups["name"].Value)
            : new WorkloadRef(e.Kind.Length > 0 ? e.Kind : "Pod", e.Namespace, e.Name);
}
