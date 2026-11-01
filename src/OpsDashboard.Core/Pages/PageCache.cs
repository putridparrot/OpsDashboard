using System.Collections.Concurrent;

namespace OpsDashboard.Core.Pages;

/// <summary>Keeps each page's last result for the session, so going back to a page shows it at once.</summary>
public sealed class PageCache
{
    private readonly ConcurrentDictionary<string, object> _pages = new();

    /// <param name="key">The page plus anything that changes its data, e.g. the selected environments.</param>
    public PageData<T> Get<T>(string key) => (PageData<T>)_pages.GetOrAdd(key, _ => new PageData<T>());

    /// <summary>Remembers a page's inputs (search text, filters) for the session.</summary>
    public T State<T>(string key) where T : class, new() => (T)_pages.GetOrAdd($"state:{key}", _ => new T());
}

public static class RefreshSchedule
{
    /// <summary>
    /// An auto-refresh is due once the interval has passed since the last attempt, successful or not, so a
    /// failing source is retried at the page's interval rather than hammered.
    /// </summary>
    public static bool IsDue(IPageData data, int intervalSeconds, DateTimeOffset now)
    {
        if (intervalSeconds <= 0 || data.IsRefreshing)
            return false;

        var lastAttempt = Max(data.UpdatedAt, data.Problem?.At);
        return lastAttempt is null || now - lastAttempt.Value >= TimeSpan.FromSeconds(intervalSeconds);
    }

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;
}

public static class TimeText
{
    public static string Ago(DateTimeOffset when, DateTimeOffset now) => Ago(now - when);

    public static string Ago(TimeSpan age) => age switch
    {
        { TotalSeconds: < 60 } => "just now",
        { TotalMinutes: < 2 } => "1 min ago",
        { TotalMinutes: < 60 } => $"{(int)age.TotalMinutes} min ago",
        { TotalHours: < 2 } => "1 hour ago",
        { TotalHours: < 24 } => $"{(int)age.TotalHours} hours ago",
        { TotalDays: < 2 } => "1 day ago",
        _ => $"{(int)age.TotalDays} days ago",
    };
}
