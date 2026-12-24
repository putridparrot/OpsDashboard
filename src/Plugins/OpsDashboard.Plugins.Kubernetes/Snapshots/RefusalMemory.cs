using System.Collections.Concurrent;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>
/// API calls a cluster refused (403), by what was listed and where ("*" for cluster-wide), kept for a while so each
/// read doesn't ask again. Every refusal is a slow round trip on AKS with Azure RBAC, and permissions rarely change.
/// The refusal itself is kept so the blind spot or note it caused can still be shown, explained.
/// </summary>
public sealed class RefusalMemory(TimeProvider time)
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);

    /// <summary>Stands for every namespace: a cluster-wide list.</summary>
    public const string ClusterWide = "*";

    private readonly ConcurrentDictionary<string, (Exception Error, DateTimeOffset At)> _refused = new(StringComparer.Ordinal);

    /// <summary>The refusal, if this was refused recently; otherwise null, so ask.</summary>
    public Exception? Known(string cluster, string what, string ns) =>
        _refused.TryGetValue(Key(cluster, what, ns), out var refused) && time.GetUtcNow() - refused.At < KeepFor ? refused.Error : null;

    public void Remember(string cluster, string what, string ns, Exception error) =>
        _refused[Key(cluster, what, ns)] = (error, time.GetUtcNow());

    /// <summary>Forgets a cluster's refusals, e.g. after signing in again.</summary>
    public void Forget(string cluster)
    {
        foreach (var key in _refused.Keys.Where(k => k.StartsWith(cluster + "\n", StringComparison.Ordinal)))
            _refused.TryRemove(key, out _);
    }

    private static string Key(string cluster, string what, string ns) => $"{cluster}\n{what}\n{ns}";
}
