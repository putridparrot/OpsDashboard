namespace OpsDashboard.Core.Snapshots;

/// <param name="Significant">Worth a warning: it's gone, or its size or region changed.</param>
public sealed record ResourceChange(SnapshotResource Resource, IReadOnlyList<string> Changes, bool Significant = false);

/// <summary>What differs between two snapshots of an environment. Pure, so it's unit tested.</summary>
public sealed record SnapshotDiff(IReadOnlyList<ResourceChange> Added, IReadOnlyList<ResourceChange> Removed, IReadOnlyList<ResourceChange> Modified)
{
    private const int MaxProperties = 8;

    public static SnapshotDiff None { get; } = new([], [], []);

    /// <summary>Why some differences were left out, when they'd be misleading.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public int Total => Added.Count + Removed.Count + Modified.Count;

    public bool HasChanges => Total > 0;

    /// <summary>
    /// Compares two snapshots. What only looks added or removed is left out, with a note: everything when the environment's
    /// scopes changed, and resources a snapshot couldn't read.
    /// </summary>
    public static SnapshotDiff Compare(Snapshot before, Snapshot after, IReadOnlyCollection<string>? ignoreTypes = null)
    {
        bool Keep(SnapshotResource r) => ignoreTypes?.Contains(r.Type, StringComparer.OrdinalIgnoreCase) != true;
        var diff = Compare(before.Resources.Where(Keep), after.Resources.Where(Keep));
        var notes = new List<string>();
        if (!before.Scopes.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after.Scopes))
        {
            notes.Add("The environment's scopes changed between these snapshots, so added and removed resources aren't listed.");
            return diff with { Added = [], Removed = [], Notes = notes };
        }
        if (!after.Complete)
            notes.Add("The later snapshot couldn't read every resource, so removed resources aren't listed: they may only be unread.");
        if (!before.Complete)
            notes.Add("The earlier snapshot couldn't read every resource, so added resources aren't listed: they may have been there already.");
        return diff with { Added = before.Complete ? diff.Added : [], Removed = after.Complete ? diff.Removed : [], Notes = notes };
    }

    /// <summary>Compares two inventories by resource id, whatever its case.</summary>
    public static SnapshotDiff Compare(IEnumerable<SnapshotResource> previous, IEnumerable<SnapshotResource> current)
    {
        var before = ById(previous);
        var after = ById(current);
        var added = new List<ResourceChange>();
        var modified = new List<ResourceChange>();
        foreach (var (id, item) in after)
        {
            if (!before.TryGetValue(id, out var old))
                added.Add(new ResourceChange(item, [$"{item.ShortType} created{(item.Group is { Length: > 0 } g ? $" in {g}" : "")}"]));
            else if (Describe(old, item) is { Changes.Count: > 0 } change)
                modified.Add(change);
        }
        var removed = before.Where(b => !after.ContainsKey(b.Key))
            .Select(b => new ResourceChange(b.Value, [$"{b.Value.ShortType} deleted{(b.Value.Group is { Length: > 0 } g ? $" from {g}" : "")}"], Significant: true));
        return new SnapshotDiff(Sort(added), Sort(removed), Sort(modified));
    }

    public SnapshotChangeCounts Counts(DateTimeOffset since) => new(since, Added.Count, Removed.Count, Modified.Count,
        string.Join(", ", Removed.Select(c => $"{c.Resource.Name} removed")
            .Concat(Added.Select(c => $"{c.Resource.Name} added"))
            .Concat(Modified.OrderByDescending(c => c.Significant).Select(c => $"{c.Resource.Name}: {c.Changes[0]}"))
            .Take(4)) + (Total > 4 ? "…" : ""));

    private static Dictionary<string, SnapshotResource> ById(IEnumerable<SnapshotResource> resources) =>
        resources.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static List<ResourceChange> Sort(IEnumerable<ResourceChange> changes) =>
        changes.OrderByDescending(c => c.Significant).ThenBy(c => c.Resource.Name, StringComparer.OrdinalIgnoreCase).ToList();

    private static ResourceChange Describe(SnapshotResource old, SnapshotResource item)
    {
        var changes = new List<string>();
        var sku = !string.Equals(old.Sku, item.Sku, StringComparison.OrdinalIgnoreCase);
        var location = !string.Equals(old.Location, item.Location, StringComparison.OrdinalIgnoreCase);
        if (sku)
            changes.Add($"SKU {old.Sku ?? "none"} → {item.Sku ?? "none"}");
        if (location)
            changes.Add($"location {old.Location} → {item.Location}");

        var (oldTags, newTags) = (AnyCase(old.Tags), AnyCase(item.Tags));
        foreach (var key in oldTags.Keys.Union(newTags.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var (a, b) = (oldTags.GetValueOrDefault(key), newTags.GetValueOrDefault(key));
            if (a != b)
                changes.Add(a is null ? $"tag {key} added ({b})" : b is null ? $"tag {key} removed" : $"tag {key}: {a} → {b}");
        }

        var properties = old.Properties.Keys.Union(item.Properties.Keys)
            .Select(path => (Path: path, Before: old.Properties.GetValueOrDefault(path), After: item.Properties.GetValueOrDefault(path)))
            .Where(p => p.Before != p.After)
            .OrderBy(p => p.Path, StringComparer.Ordinal)
            .ToList();
        changes.AddRange(properties.Take(MaxProperties).Select(p => $"{p.Path}: {Short(p.Before)} → {Short(p.After)}"));
        if (properties.Count > MaxProperties)
            changes.Add($"…and {properties.Count - MaxProperties} more settings");
        return new ResourceChange(item, changes, sku || location);
    }

    private static Dictionary<string, string> AnyCase(IReadOnlyDictionary<string, string> tags) =>
        tags.GroupBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

    private static string Short(string? value) => value switch { null => "∅", { Length: > 60 } => value[..57] + "…", _ => value };
}
