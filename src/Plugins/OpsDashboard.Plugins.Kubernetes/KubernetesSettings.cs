using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Plugins.Kubernetes;

public sealed class KubernetesSettings
{
    /// <summary>
    /// Namespaces to watch per cluster (key: <see cref="ClusterKeys.Of"/>): names, or patterns with <c>*</c> such as
    /// <c>payments-*</c> (<c>*</c> alone is every namespace). Missing means the default scope.
    /// </summary>
    public Dictionary<string, List<string>> Namespaces { get; set; } = [];

    /// <summary>Where each cluster is read from (key: <see cref="ClusterKeys.Of"/>). Missing means automatic.</summary>
    public Dictionary<string, ClusterSource> Sources { get; set; } = [];

    /// <summary>Kubernetes keeps events for about an hour; the app keeps its own copy this long.</summary>
    public int EventRetentionDays { get; set; } = 7;
}

public enum ClusterSource
{
    /// <summary>The cluster's API; its cloud's monitoring if that can't be used.</summary>
    Automatic,
    Api,
    Monitoring,
}

public static class ClusterKeys
{
    public static string Of(KubernetesCluster cluster) => $"{cluster.Provider}:{cluster.Id}";
}

/// <summary>Where a cluster's watched namespaces come from: its own choice, else its environments', else the default.</summary>
public static class WatchedNamespaces
{
    public static IReadOnlyCollection<string>? Own(SettingsService settings, KubernetesCluster cluster) =>
        settings.Plugin<KubernetesSettings>(KubernetesPlugin.PluginId).Namespaces.GetValueOrDefault(ClusterKeys.Of(cluster)) is { Count: > 0 } own ? own : null;

    /// <summary>The namespace patterns of the environments the cluster is listed under (all of them, if it's in several).</summary>
    public static IReadOnlyCollection<string>? FromEnvironments(SettingsService settings, KubernetesCluster cluster)
    {
        var names = (cluster.EnvironmentName ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries);
        var patterns = settings.Current.Environments.Where(e => names.Contains(e.Name))
            .SelectMany(e => e.KubernetesNamespaces).Where(p => p.Trim().Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return patterns.Count > 0 ? patterns : null;
    }

    public static IReadOnlyCollection<string>? For(SettingsService settings, KubernetesCluster cluster) =>
        Own(settings, cluster) ?? FromEnvironments(settings, cluster);

    /// <summary>Changes whenever the effective choice does, so a read made under another choice isn't reused.</summary>
    public static string Signature(SettingsService settings, KubernetesCluster cluster) =>
        For(settings, cluster) is { } chosen ? string.Join(',', chosen.Order(StringComparer.Ordinal)) : "";
}

/// <summary>
/// Which namespaces are watched: the ones chosen (names or <c>*</c> patterns), or by default every one you can read
/// except system namespaces.
/// </summary>
public static class NamespaceScope
{
    /// <summary>The choice that means every namespace, system ones included.</summary>
    public const string All = "*";

    private static readonly HashSet<string> SystemNamespaces = new(StringComparer.Ordinal)
    {
        "gatekeeper-system", "calico-system", "tigera-operator", "app-routing-system", "aks-command", "azure-arc",
    };

    public static bool IsSystem(string ns) => ns.StartsWith("kube-", StringComparison.Ordinal) || SystemNamespaces.Contains(ns);

    public static bool IsPattern(string entry) => entry.Contains('*');

    /// <summary>A name matches itself; a pattern's <c>*</c> matches any run of characters ("*-dev-*", "payments-*").</summary>
    public static bool Matches(string entry, string ns)
    {
        if (!IsPattern(entry))
            return string.Equals(entry, ns, StringComparison.Ordinal);
        var parts = entry.Split('*');
        if (!ns.StartsWith(parts[0], StringComparison.Ordinal) || !ns.EndsWith(parts[^1], StringComparison.Ordinal) || ns.Length < parts[0].Length + parts[^1].Length)
            return false;
        var at = parts[0].Length;
        foreach (var middle in parts[1..^1])
        {
            var found = ns.IndexOf(middle, at, StringComparison.Ordinal);
            if (found < 0 || found + middle.Length > ns.Length - parts[^1].Length)
                return false;
            at = found + middle.Length;
        }
        return true;
    }

    public static Func<string, bool> For(IReadOnlyCollection<string>? chosen) =>
        chosen is { Count: > 0 } ? ns => chosen.Any(entry => Matches(entry, ns)) : ns => !IsSystem(ns);

    /// <summary>
    /// Namespaces chosen by name, where a refusal is worth a blind spot. Ones only matched by a pattern or the default
    /// are "whatever's there that I can see", so not being able to read some of them isn't a gap.
    /// </summary>
    public static bool IsNamed(IReadOnlyCollection<string>? chosen, string ns) =>
        chosen is { Count: > 0 } && chosen.Contains(ns);

    public static string Describe(IReadOnlyCollection<string>? chosen)
    {
        if (chosen is not { Count: > 0 })
            return "all you can read, except system";
        if (chosen.Contains(All))
            return "all namespaces";
        var sorted = chosen.Order(StringComparer.Ordinal).ToList();
        return sorted.Count <= 4 ? string.Join(", ", sorted) : $"{string.Join(", ", sorted.Take(3))} and {sorted.Count - 3} more";
    }
}
