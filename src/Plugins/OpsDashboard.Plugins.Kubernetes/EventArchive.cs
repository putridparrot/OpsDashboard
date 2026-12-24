using System.Globalization;
using System.Text.Json;
using k8s.Models;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes;

public sealed record ArchivedEvent(
    string Uid, string Cluster, string Namespace, string Kind, string Name, string Type, string Reason, string Message,
    int Count, DateTimeOffset? FirstSeen, DateTimeOffset LastSeen, string? Source)
{
    public PodEvent ToPodEvent() => new(LastSeen, Type, Reason, Message, Count);
}

/// <summary>
/// Kubernetes only keeps events for about an hour, so every snapshot's events are copied into the local database
/// and kept for <see cref="KubernetesSettings.EventRetentionDays"/>.
/// </summary>
public sealed class EventArchive
{
    private readonly LocalDatabase _db;

    public EventArchive(LocalDatabase db)
    {
        _db = db;
        _db.Execute("""
            CREATE TABLE IF NOT EXISTS k8s_events (
                uid TEXT PRIMARY KEY, cluster TEXT NOT NULL, namespace TEXT NOT NULL, name TEXT NOT NULL,
                last_seen TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_k8s_events_object ON k8s_events (cluster, namespace, name);
            CREATE INDEX IF NOT EXISTS ix_k8s_events_time ON k8s_events (last_seen);
            """);
    }

    public void Save(string clusterKey, IEnumerable<Corev1Event> events)
    {
        var rows = events
            .Where(e => e.Metadata?.Uid is not null && KubeTime.Of(e) is not null)
            .Select(e => new ArchivedEvent(
                e.Metadata.Uid, clusterKey, e.InvolvedObject?.NamespaceProperty ?? "", e.InvolvedObject?.Kind ?? "", e.InvolvedObject?.Name ?? "",
                e.Type ?? "", e.Reason ?? "", e.Message ?? "", Math.Max(1, e.Count ?? 1),
                KubeTime.Of(e.FirstTimestamp), KubeTime.Of(e)!.Value, e.Source?.Component ?? e.ReportingComponent))
            .Select(a => new (string, object?)[]
            {
                ("$uid", a.Uid), ("$cluster", a.Cluster), ("$ns", a.Namespace), ("$name", a.Name),
                ("$last", Stamp(a.LastSeen)), ("$json", JsonSerializer.Serialize(a, LocalDatabase.Json)),
            });

        _db.ExecuteBatch("""
            INSERT INTO k8s_events (uid, cluster, namespace, name, last_seen, json) VALUES ($uid, $cluster, $ns, $name, $last, $json)
            ON CONFLICT(uid) DO UPDATE SET last_seen = excluded.last_seen, json = excluded.json
            """, rows);
    }

    public void Prune(DateTimeOffset before) =>
        _db.Execute("DELETE FROM k8s_events WHERE last_seen < $before", ("$before", Stamp(before)));

    /// <summary>Events about one object, or every object whose name starts with <paramref name="namePrefix"/>.</summary>
    public IReadOnlyList<ArchivedEvent> ForObject(string clusterKey, string ns, string namePrefix, DateTimeOffset since) =>
        Read("""
            SELECT json FROM k8s_events
            WHERE cluster = $cluster AND namespace = $ns AND name LIKE $prefix ESCAPE '\' AND last_seen >= $since
            ORDER BY last_seen
            """,
            ("$cluster", clusterKey), ("$ns", ns), ("$prefix", Like(namePrefix) + "%"), ("$since", Stamp(since)));

    /// <summary>Events about any of these objects (e.g. pod names) in these clusters that were active between the two times.</summary>
    public IReadOnlyList<ArchivedEvent> ForNames(IReadOnlyCollection<string> clusterKeys, IReadOnlyCollection<string> names, DateTimeOffset from, DateTimeOffset to)
    {
        if (names.Count == 0 || clusterKeys.Count == 0)
            return [];
        var parameters = names.Take(200).Select((n, i) => ($"$n{i}", (object?)n)).ToList();
        var sql = $"SELECT json FROM k8s_events WHERE name IN ({string.Join(", ", parameters.Select(p => p.Item1))}) AND last_seen >= $from ORDER BY last_seen";
        return Read(sql, [.. parameters, ("$from", Stamp(from))])
            .Where(e => clusterKeys.Contains(e.Cluster) && (e.FirstSeen ?? e.LastSeen) <= to)
            .ToList();
    }

    /// <summary>Deployments scaling their ReplicaSets (rollouts and scaling) in these clusters, in the range.</summary>
    public IReadOnlyList<ArchivedEvent> Scaling(IReadOnlyCollection<string> clusterKeys, DateTimeOffset from, DateTimeOffset to) =>
        Read("SELECT json FROM k8s_events WHERE last_seen >= $from AND json LIKE '%ScalingReplicaSet%' ORDER BY last_seen", ("$from", Stamp(from)))
            .Where(e => clusterKeys.Contains(e.Cluster) && e.Reason == "ScalingReplicaSet" && (e.FirstSeen ?? e.LastSeen) <= to)
            .ToList();

    public IReadOnlyList<ArchivedEvent> Recent(IReadOnlyCollection<string> clusterKeys, DateTimeOffset since, int max = 2000) =>
        Read("SELECT json FROM k8s_events WHERE last_seen >= $since ORDER BY last_seen DESC LIMIT $max", ("$since", Stamp(since)), ("$max", max))
            .Where(e => clusterKeys.Contains(e.Cluster))
            .ToList();

    private List<ArchivedEvent> Read(string sql, params (string, object?)[] parameters) =>
        _db.QueryStrings(sql, parameters).Select(json => JsonSerializer.Deserialize<ArchivedEvent>(json, LocalDatabase.Json)!).ToList();

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Like(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
