using OpsDashboard.Core.Model;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Monitoring;

/// <summary>Something a check couldn't see, kept so we know since when.</summary>
public sealed record GapState(string Key, string Source, string What, string Reason, DateTimeOffset FirstSeen, DateTimeOffset LastSeen)
{
    public Explanation? Explanation { get; init; }
}

/// <summary>A check's blind spots and failures over time (the latest run only says what's true now).</summary>
public sealed record CheckGaps(string CheckId, string Name)
{
    public IReadOnlyList<GapState> Gaps { get; init; } = [];

    /// <summary>When the current run of failures began; null while it's working.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    public string? LastError { get; init; }
}

public static class LongBlindSpotRules
{
    /// <summary>A gap that lasts this long becomes a finding: it's not a blip any more.</summary>
    public static readonly TimeSpan FindingAfter = TimeSpan.FromDays(1);

    /// <summary>Identifies a gap across runs, so its first-seen time survives the reason's wording changing.</summary>
    public static string KeyOf(BlindSpot spot) => $"{spot.Source}|{spot.What}".Trim().ToLowerInvariant();

    /// <summary>
    /// Records one run: its blind spots keep the time each was first seen and those that went away are dropped. A failed
    /// run proves nothing about the gaps, so they're kept as they were.
    /// </summary>
    public static CheckGaps Record(CheckGaps? previous, CheckRun run)
    {
        var before = previous ?? new CheckGaps(run.CheckId, run.Name);
        if (!run.Succeeded)
        {
            return before with
            {
                Name = run.Name,
                FailingSince = before.FailingSince ?? run.StartedAt,
                LastError = run.Error,
            };
        }

        var known = before.Gaps.ToDictionary(g => g.Key);
        var gaps = run.BlindSpots
            .GroupBy(KeyOf)
            .Select(g =>
            {
                var spot = g.First();
                var firstSeen = known.TryGetValue(g.Key, out var seen) ? seen.FirstSeen : run.StartedAt;
                return new GapState(g.Key, spot.Source, spot.What, spot.Reason, firstSeen, run.StartedAt) { Explanation = spot.Explanation };
            })
            .ToList();
        return before with { Name = run.Name, Gaps = gaps, FailingSince = null, LastError = null };
    }

    /// <summary>Gaps and failures that have lasted at least <see cref="FindingAfter"/>, as findings.</summary>
    public static IReadOnlyList<FindingReport> LongLasting(IEnumerable<CheckGaps> checks, DateTimeOffset now, string ownCheckId)
    {
        var findings = new List<FindingReport>();
        foreach (var check in checks.Where(c => c.CheckId != ownCheckId))
        {
            if (check.FailingSince is { } failing && now - failing >= FindingAfter)
            {
                findings.Add(new FindingReport($"failing|{check.CheckId}", Severity.Error,
                    $"The \"{check.Name}\" check has been failing for {Days(now - failing)}",
                    $"It hasn't run successfully since {failing.ToLocalTime():ddd d MMM HH:mm}, so the problems it looks for aren't being watched. Last error: {check.LastError ?? "none recorded"}")
                {
                    Evidence = [new EvidenceLink("Blind spots", "blind-spots")],
                });
            }

            foreach (var gap in check.Gaps.Where(g => now - g.FirstSeen >= FindingAfter))
            {
                findings.Add(new FindingReport($"gap|{check.CheckId}|{gap.Key}", Severity.Warning,
                    $"Can't see {gap.What} ({gap.Source}) for {Days(now - gap.FirstSeen)}",
                    $"The \"{check.Name}\" check has been unable to look at it since {gap.FirstSeen.ToLocalTime():ddd d MMM HH:mm}: {gap.Reason} Until it can, no findings there doesn't mean all is well, and findings there aren't cleared.")
                {
                    Explanation = gap.Explanation,
                    Evidence = [new EvidenceLink("Blind spots", "blind-spots")],
                });
            }
        }
        return findings;
    }

    private static string Days(TimeSpan span) => span.TotalDays < 2 ? "over a day" : $"{(int)span.TotalDays} days";
}

/// <summary>Each check's blind spots and failures over time, kept locally.</summary>
public sealed class BlindSpotHistory(DocumentStore store)
{
    private const string Collection = "check-gaps";

    public IReadOnlyList<CheckGaps> All() => store.All<CheckGaps>(Collection);

    public void Record(CheckRun run) =>
        store.Set(Collection, run.CheckId, LongBlindSpotRules.Record(store.Get<CheckGaps>(Collection, run.CheckId), run));

    /// <summary>Forgets checks that aren't there any more, so what they couldn't see isn't reported for ever.</summary>
    public void Keep(IReadOnlyCollection<string> checkIds)
    {
        foreach (var gone in All().Where(g => !checkIds.Contains(g.CheckId)))
            store.Delete(Collection, gone.CheckId);
    }
}

/// <summary>Raises blind spots and check failures that have lasted a day, so a check that silently can't see isn't mistaken for "all fine".</summary>
public sealed class LongBlindSpotCheck(BlindSpotHistory history) : IMonitorTask
{
    public const string CheckId = "core.blind-spots";

    public string Id => CheckId;

    public string Name => "Long-lasting blind spots";

    public string Description => "Raises a finding when another check has failed, or couldn't see something, for over a day.";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new MonitorResult(LongBlindSpotRules.LongLasting(history.All(), context.Now, Id), []));
}
