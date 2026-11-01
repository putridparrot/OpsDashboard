namespace OpsDashboard.Ui;

/// <summary>An autocomplete choice: the text it fills in, and a hint shown beside it.</summary>
public sealed record Suggestion(string Value, string? Detail = null);

/// <summary>Picks and orders suggestions for what's been typed. Pure.</summary>
public static class Suggestions
{
    /// <summary>
    /// Matches containing the text (ignoring case), those starting with it first, then shorter ones; one per value.
    /// With nothing typed, the first <paramref name="max"/> in the order given.
    /// </summary>
    public static IReadOnlyList<Suggestion> Filter(IEnumerable<Suggestion> items, string? text, int max)
    {
        var typed = text?.Trim() ?? "";
        var matches = typed.Length == 0
            ? items
            : items.Where(s => s.Value.Contains(typed, StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.Value.StartsWith(typed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => s.Value.Length)
                .ThenBy(s => s.Value, StringComparer.OrdinalIgnoreCase);
        return matches.DistinctBy(s => s.Value, StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }
}
