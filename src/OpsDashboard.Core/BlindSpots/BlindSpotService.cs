using System.Collections.Concurrent;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Pages;

namespace OpsDashboard.Core.BlindSpots;

public enum BlindSpotKind
{
    /// <summary>A background check fails outright, so it checks nothing.</summary>
    Failing,

    /// <summary>A background check should have run by now (they only run while the app is open).</summary>
    Overdue,

    /// <summary>A check ran but couldn't reach or read some things.</summary>
    Partial,
}

/// <summary>Something the app can't see right now, which check found it, and since when.</summary>
public sealed record CurrentBlindSpot(BlindSpotKind Kind, string CheckId, string CheckName, string Source, string What, string Reason, Explanation? Explanation)
{
    public DateTimeOffset Since { get; init; }
    public string Key => $"{Kind}|{CheckId}|{Source}|{What}".ToLowerInvariant();
}

/// <summary>What the background checks couldn't see in their latest runs. Pure, so unit tested.</summary>
public static class BlindSpotRules
{
    /// <summary>A check is overdue once it's missed this many runs, plus a minute's grace.</summary>
    public const int MissedRuns = 2;

    public static IReadOnlyList<CurrentBlindSpot> From(IEnumerable<(string Id, string Name, TimeSpan Interval)> checks, IReadOnlyList<CheckRun> runs, DateTimeOffset now)
    {
        var latest = runs.GroupBy(r => r.CheckId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.StartedAt)!);
        var spots = new List<CurrentBlindSpot>();
        foreach (var check in checks)
        {
            // Never run yet: it runs as soon as the app has started, so it isn't missing anything.
            if (!latest.TryGetValue(check.Id, out var run))
                continue;

            if (now - run.StartedAt > check.Interval * MissedRuns + TimeSpan.FromMinutes(1))
            {
                spots.Add(new CurrentBlindSpot(BlindSpotKind.Overdue, check.Id, check.Name, check.Name, "every run",
                    $"Last ran {TimeText.Ago(run.StartedAt, now)}; it should run every {Every(check.Interval)}.", null));
            }
            if (!run.Succeeded)
            {
                spots.Add(new CurrentBlindSpot(BlindSpotKind.Failing, check.Id, check.Name, check.Name, "everything it checks",
                    run.Explanation?.Summary ?? run.Error ?? "The check failed.", run.Explanation));
                continue;
            }
            spots.AddRange(run.BlindSpots.Select(b => new CurrentBlindSpot(BlindSpotKind.Partial, check.Id, check.Name, b.Source, b.What, b.Reason, b.Explanation)));
        }

        // The same gap seen by two checks (e.g. a subscription both health checks read) is listed once.
        return spots
            .GroupBy(s => (s.Kind, Source: s.Source.ToLowerInvariant(), What: s.What.ToLowerInvariant()))
            .Select(g => g.First())
            .OrderBy(s => s.Kind)
            .ThenBy(s => s.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.What, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Every(TimeSpan interval) =>
        interval.TotalMinutes < 60 ? $"{interval.TotalMinutes:0} minutes" : interval.TotalHours < 24 ? $"{interval.TotalHours:0.#} hours" : $"{interval.TotalDays:0.#} days";
}

/// <summary>The blind spots right now, from the background checks' latest runs, with how long each has lasted.</summary>
public sealed class BlindSpotService(MonitorScheduler scheduler, TimeProvider time)
{
    // When each was first seen while the app has been running; one that goes away and comes back starts again.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _since = new();

    public IReadOnlyList<CurrentBlindSpot> Current()
    {
        var now = time.GetUtcNow();
        var spots = BlindSpotRules.From(scheduler.Tasks.Select(t => (t.Id, t.Name, t.Interval)), scheduler.LatestRuns(), now);
        var keys = spots.Select(s => s.Key).ToHashSet();
        foreach (var gone in _since.Keys.Where(k => !keys.Contains(k)))
            _since.TryRemove(gone, out _);
        return spots.Select(s => s with { Since = _since.GetOrAdd(s.Key, now) }).ToList();
    }

    /// <summary>Raised when a check finishes, so counts can update.</summary>
    public event Action? Changed
    {
        add => scheduler.Changed += value;
        remove => scheduler.Changed -= value;
    }
}
