namespace OpsDashboard.Core.Model;

/// <summary>
/// Limits by name that an environment can set (which Redis caches, which SignalR services): names, or patterns where
/// <c>*</c> matches any run of characters (<c>payments-*</c>, <c>*-dev-*</c>). Case doesn't matter, as in cloud
/// resource names. No patterns means everything.
/// </summary>
public static class NamePatterns
{
    public static bool Allows(IReadOnlyCollection<string>? patterns, string name) =>
        patterns is not { Count: > 0 } || patterns.Any(p => Matches(p.Trim(), name));

    public static bool Matches(string pattern, string name)
    {
        if (!pattern.Contains('*'))
            return string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);

        var parts = pattern.Split('*');
        const StringComparison Ignore = StringComparison.OrdinalIgnoreCase;
        if (name.Length < parts[0].Length + parts[^1].Length || !name.StartsWith(parts[0], Ignore) || !name.EndsWith(parts[^1], Ignore))
            return false;
        var at = parts[0].Length;
        var end = name.Length - parts[^1].Length;
        foreach (var middle in parts[1..^1])
        {
            var found = name.IndexOf(middle, at, Ignore);
            if (found < 0 || found + middle.Length > end)
                return false;
            at = found + middle.Length;
        }
        return true;
    }

    /// <summary>"all" or the patterns, for a page's note.</summary>
    public static string Describe(IReadOnlyCollection<string>? patterns) =>
        patterns is not { Count: > 0 } ? "all" : string.Join(", ", patterns);
}
