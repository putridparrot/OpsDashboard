using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Digest;

/// <summary>When the digest was last posted, and the last attempt's problem if it failed.</summary>
public sealed record DigestPostState(DateTimeOffset? LastPosted, DateTimeOffset? LastAttempt, string? Problem);

public static class DigestSchedule
{
    /// <summary>A digest never reaches back further than this, however long the app was off.</summary>
    public static readonly TimeSpan LongestPeriod = TimeSpan.FromDays(4);

    /// <summary>A failed post is retried this long after.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>Due: past the hour on a day it hasn't been posted yet (not at weekends if skipped), and not just failed.</summary>
    public static bool IsDue(DateTimeOffset now, TimeZoneInfo zone, DigestSettings settings, DigestPostState state)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (settings.SkipWeekends && local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return false;
        if (local.Hour < Math.Clamp(settings.Hour, 0, 23))
            return false;
        if (state.LastPosted is { } posted && TimeZoneInfo.ConvertTime(posted, zone).Date == local.Date)
            return false;
        return state.Problem is null || state.LastAttempt is not { } attempt || now - attempt >= RetryAfter;
    }

    /// <summary>Since the last digest, so nothing is missed or repeated; otherwise since yesterday (Friday on a Monday).</summary>
    public static DateTimeOffset Since(DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? lastPosted) =>
        lastPosted is { } last && now - last <= LongestPeriod ? last : DigestService.DefaultSince(now, zone);

    public static IReadOnlyList<EnvironmentDefinition> Environments(IReadOnlyList<EnvironmentDefinition> all, DigestSettings settings) =>
        settings.Environments.Count == 0
            ? all
            : all.Where(e => settings.Environments.Contains(e.Name, StringComparer.OrdinalIgnoreCase)).ToList();
}

/// <summary>Posts the daily digest to Teams each morning, when that's turned on. Raises a finding while posting fails.</summary>
public sealed class DailyDigestCheck(DigestService digests, TeamsWebhook teams, SettingsService settings, DocumentStore store, TimeProvider time) : IMonitorTask
{
    private const string Collection = "digest";
    private const string StateKey = "post-state";

    public string Id => "digest.daily";

    public string Name => "Daily digest";

    public string Description => "When turned on (Digest page), posts what happened since the last digest to your Teams channel each morning.";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public DigestPostState State => store.Get<DigestPostState>(Collection, StateKey) ?? new DigestPostState(null, null, null);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var options = settings.Current.Digest;
        var state = State;
        if (!options.PostToTeams || !teams.HasAddress)
            return MonitorResult.Empty;

        if (DigestSchedule.IsDue(context.Now, time.LocalTimeZone, options, state))
        {
            var scope = new DigestScope(
                DigestSchedule.Environments(context.Environments, options),
                DigestSchedule.Since(context.Now, time.LocalTimeZone, state.LastPosted));
            var digest = await digests.BuildAsync(scope, cancellationToken);
            var problem = await teams.PostAsync(DigestService.ToMarkdown(digest, time.LocalTimeZone), cancellationToken);
            state = problem is null
                ? new DigestPostState(context.Now, context.Now, null)
                : state with { LastAttempt = context.Now, Problem = problem };
            store.Set(Collection, StateKey, state);
        }

        if (state.Problem is not { } why)
            return MonitorResult.Empty;
        return new MonitorResult(
        [
            new FindingReport("digest|teams", Severity.Warning, "Couldn't post the daily digest to Teams", why)
            {
                Evidence = [new EvidenceLink("Digest page", "digest")],
            },
        ], []);
    }
}
