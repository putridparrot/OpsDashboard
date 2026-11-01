namespace OpsDashboard.Core.Plugins;

/// <summary>Which menu item a page belongs to. Pure.</summary>
public static class NavRoutes
{
    /// <summary>
    /// The menu href that is the longest whole-segment prefix of <paramref name="path"/>, so "kubernetes/logs" belongs to
    /// a "kubernetes/logs" item rather than "kubernetes", while "kubernetes/workload" still belongs to "kubernetes".
    /// The query string and fragment are ignored. Null when no item matches (e.g. the Overview at "").
    /// </summary>
    public static string? MostSpecific(string path, IEnumerable<string> hrefs)
    {
        var page = path.Split('?', '#')[0].Trim('/');
        return hrefs
            .Select(h => h.Trim('/'))
            .Where(h => h.Length > 0 && (page.Equals(h, StringComparison.OrdinalIgnoreCase) || page.StartsWith(h + "/", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(h => h.Length)
            .FirstOrDefault();
    }
}
