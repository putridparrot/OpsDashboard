using OpsDashboard.Plugins.Kubernetes.Clusters;
using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes.Snapshots;

/// <summary>
/// Helm 3 keeps each release revision in a Secret labelled owner=helm, whose contents include the chart's values.
/// Those Secrets are listed as <em>metadata only</em> (Kubernetes' PartialObjectMetadataList), so their contents are
/// never transferred; release name, revision, status and time come from the labels.
/// </summary>
internal static class HelmRecords
{
    private const string MetadataOnly = "application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1";
    private const string Selector = "owner%3Dhelm";

    public static async Task<IReadOnlyList<HelmRelease>> ReadAsync(
        KubeClientFactory clients, k8s.Kubernetes client, IReadOnlyList<string> namespaces, KubernetesCluster cluster, List<BlindSpot> blindSpots,
        ExplanationEngine explanations, CancellationToken cancellationToken)
    {
        try
        {
            var all = await clients.GetRawAsync(client, $"api/v1/secrets?labelSelector={Selector}", MetadataOnly, cancellationToken);
            return Releases(Parse(all).Where(r => namespaces.Contains(r.Namespace)));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden && namespaces.Count > 0)
        {
            var records = new List<Record>();
            foreach (var ns in namespaces)
            {
                try
                {
                    records.AddRange(Parse(await clients.GetRawAsync(client, $"api/v1/namespaces/{Uri.EscapeDataString(ns)}/secrets?labelSelector={Selector}", MetadataOnly, cancellationToken)));
                }
                catch (HttpRequestException inner) when (inner.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    // Not allowed to list Secrets here: Helm releases in this namespace aren't shown.
                }
            }
            return Releases(records);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var why = ex is MetadataOnlyRefusedException refused
                ? refused.Explanation
                : explanations.Explain(KubeErrors.Context(ex, "Listing Helm releases", cluster));
            lock (blindSpots)
                blindSpots.Add(new BlindSpot(cluster.Name, "Helm releases", why.Summary, why));
            return [];
        }
    }


    internal sealed record Record(string Namespace, string Name, int Revision, string Status, DateTimeOffset? Modified);

    internal static IReadOnlyList<Record> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("kind", out var kind) || kind.GetString() != "PartialObjectMetadataList")
            throw new MetadataOnlyRefusedException();

        var records = new List<Record>();
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return records; // An empty list comes back as "items": null.

        foreach (var item in items.EnumerateArray())
        {
            var meta = item.GetProperty("metadata");
            var labels = meta.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Object
                ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                : [];
            if (!labels.TryGetValue("name", out var name))
                continue;

            DateTimeOffset? modified = labels.TryGetValue("modifiedAt", out var m) && long.TryParse(m, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : meta.TryGetProperty("creationTimestamp", out var created) && created.TryGetDateTimeOffset(out var c) ? c : null;

            records.Add(new Record(
                meta.TryGetProperty("namespace", out var ns) ? ns.GetString() ?? "" : "",
                name,
                labels.TryGetValue("version", out var v) && int.TryParse(v, out var revision) ? revision : 0,
                labels.GetValueOrDefault("status", "unknown"),
                modified));
        }
        return records;
    }

    /// <summary>One row per release: its latest revision, plus how many revisions are kept.</summary>
    internal static IReadOnlyList<HelmRelease> Releases(IEnumerable<Record> records) =>
        records.GroupBy(r => (r.Namespace, r.Name))
            .Select(g =>
            {
                var latest = g.MaxBy(r => r.Revision)!;
                return new HelmRelease(latest.Namespace, latest.Name, latest.Revision, latest.Status, latest.Modified, g.Count());
            })
            .OrderBy(r => r.Namespace).ThenBy(r => r.Name)
            .ToList();

    private sealed class MetadataOnlyRefusedException() : Exception("The API server didn't return metadata only.")
    {
        public Explanation Explanation { get; } = new("k8s.metadata-only",
            "Helm releases not read",
            "The API server didn't honour the metadata-only request, so the release records' contents (which hold values) were not used.",
            ["Upgrade the cluster: metadata-only listing has been standard since Kubernetes 1.15."]);
    }
}
