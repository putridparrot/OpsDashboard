using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Pipelines;

/// <summary>One run of a background job, e.g. a Data Factory pipeline or a Logic App workflow.</summary>
/// <param name="Kind">The kind of job, e.g. "Data Factory" or "Logic App".</param>
/// <param name="Resource">The factory or app that runs it.</param>
/// <param name="Name">The pipeline or workflow.</param>
public sealed record JobRun(string Kind, string Resource, string Name, string Status, DateTimeOffset Start, string EnvironmentName)
{
    public string? Provider { get; init; }
    public DateTimeOffset? End { get; init; }
    public string? Message { get; init; }

    /// <summary>The provider's error code for the run, where it gives one.</summary>
    public string? ErrorCode { get; init; }
    public string? Url { get; init; }

    /// <summary>The run's id, to read which step failed.</summary>
    public string? RunId { get; init; }
    public string? ResourceId { get; init; }

    public bool Failed => Status is "Failed" or "TimedOut" or "Aborted";
    public bool Succeeded => Status == "Succeeded";
    public bool Running => Status is "Running" or "InProgress" or "Queued" or "Waiting";
}

/// <summary>A job's recent history, newest run first.</summary>
public sealed record JobHealth(string Kind, string Resource, string Name, string EnvironmentName, IReadOnlyList<JobRun> Runs)
{
    public JobRun Latest => Runs[0];
    public JobRun? LastSuccess => Runs.FirstOrDefault(r => r.Succeeded);
    public string Key => $"{EnvironmentName}|{Kind}|{Resource}|{Name}".ToLowerInvariant();

    /// <summary>How often it usually runs: the median gap between recent runs, if there are enough to tell.</summary>
    public TimeSpan? UsualInterval
    {
        get
        {
            var gaps = Runs.Zip(Runs.Skip(1), (newer, older) => newer.Start - older.Start).Where(g => g > TimeSpan.Zero).Order().ToList();
            return gaps.Count < 3 ? null : gaps[gaps.Count / 2];
        }
    }
}

/// <summary>A step (activity or action) that failed in a run, with the provider's error. Never inputs, outputs or message bodies.</summary>
/// <param name="Type">The step's type (Copy, WebActivity…); empty when the provider doesn't type steps.</param>
public sealed record JobFailureStep(string Name, string Type, string? Code, string? Message, string? FailureType)
{
    public DateTimeOffset? Start { get; init; }

    /// <summary>"Activity CopyOrders (Copy) failed, error code 2200 (UserError): …".</summary>
    public string Text =>
        $"{(Type.Length == 0 ? "Action" : "Activity")} {Name}{(Type.Length == 0 ? "" : $" ({Type})")} failed"
        + (Code is { Length: > 0 } ? $", error code {Code}" : "")
        + (FailureType is { Length: > 0 } ? $" ({FailureType})" : "")
        + (Message is { Length: > 0 } ? $": {Message}" : "");
}

public sealed record JobProblem(Severity Severity, string Kind, string Title, string Detail);

public static class BackgroundJobRules
{
    /// <summary>Groups runs into jobs, newest run first.</summary>
    public static IReadOnlyList<JobHealth> Group(IEnumerable<JobRun> runs) =>
        runs.GroupBy(r => (r.EnvironmentName, r.Kind, r.Resource, r.Name))
            .Select(g => new JobHealth(g.Key.Kind, g.Key.Resource, g.Key.Name, g.Key.EnvironmentName, g.OrderByDescending(r => r.Start).ToList()))
            .OrderBy(j => j.EnvironmentName).ThenBy(j => j.Resource).ThenBy(j => j.Name)
            .ToList();

    /// <summary>
    /// What's wrong, if anything: the latest run failed (error); it keeps failing on and off (warning); or it has stopped
    /// running: nothing for three times its usual interval, and at least an hour (warning).
    /// </summary>
    public static JobProblem? Judge(JobHealth job, DateTimeOffset now)
    {
        var latest = job.Latest;
        var where = $"{job.Kind} {job.Resource}";
        if (latest.Failed)
        {
            var streak = job.Runs.TakeWhile(r => r.Failed).Count();
            var since = job.LastSuccess is { } ok ? $"Last succeeded {Ago(now - ok.Start)} ago." : "No successful run in the history read.";
            return new JobProblem(Severity.Error, "failed", $"{job.Name} failed ({where})",
                $"{(streak > 1 ? $"The last {streak} runs failed. " : "")}Latest at {latest.Start.ToLocalTime():dd MMM HH:mm}: {latest.Message ?? latest.Status}. {since}");
        }
        var recentFailures = job.Runs.Count(r => r.Failed && now - r.Start <= TimeSpan.FromHours(24));
        if (recentFailures >= 3)
        {
            return new JobProblem(Severity.Warning, "flaky", $"{job.Name} keeps failing on and off ({where})",
                $"{recentFailures} failed runs in the last 24 hours, though the latest succeeded. Latest failure: {job.Runs.First(r => r.Failed).Message ?? "no message"}");
        }
        if (job.UsualInterval is { } usual && !latest.Running)
        {
            var quiet = now - latest.Start;
            var overdue = TimeSpan.FromTicks(Math.Max(usual.Ticks * 3, TimeSpan.FromHours(1).Ticks));
            if (quiet > overdue)
            {
                return new JobProblem(Severity.Warning, "stopped", $"{job.Name} has stopped running ({where})",
                    $"No run for {Ago(quiet)}; it usually runs every {Ago(usual)}. Its trigger may be stopped or disabled, or what starts it has stopped.");
            }
        }
        return null;
    }

    public static FindingReport Finding(JobHealth job, JobProblem problem) =>
        new($"job|{job.Key}", problem.Severity, problem.Title, problem.Detail)
        {
            Provider = job.Latest.Provider,
            ResourceId = job.Latest.ResourceId,
            EnvironmentName = job.EnvironmentName,
            Evidence =
            [
                new EvidenceLink("Background jobs", $"jobs?env={Uri.EscapeDataString(job.EnvironmentName)}&q={Uri.EscapeDataString(job.Name)}"),
                .. job.Latest.Url is null ? Array.Empty<EvidenceLink>() : [new EvidenceLink("Open the run", job.Latest.Url)],
            ],
        };

    public static string Ago(TimeSpan span) =>
        span.TotalDays >= 2 ? $"{span.TotalDays:0} days" : span.TotalHours >= 1 ? $"{span.TotalHours:0.#} h" : $"{Math.Max(span.TotalMinutes, 1):0} min";
}

/// <summary>Implemented by cloud plugins that read background job runs (Azure: Data Factory and Logic Apps). Run history only.</summary>
public interface IPipelineProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>Runs since the time, in these scopes. Switched-off jobs are left out.</summary>
    Task<ProviderResult<IReadOnlyList<JobRun>>> ListRunsAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Which steps failed in a run, innermost cause first; null if this provider can't tell for that run.</summary>
    Task<ProviderResult<IReadOnlyList<JobFailureStep>>?> GetFailureAsync(JobRun run, CancellationToken cancellationToken) =>
        Task.FromResult<ProviderResult<IReadOnlyList<JobFailureStep>>?>(null);

    /// <summary>Why a job of this kind that ran regularly may have stopped: what starts it, and what stops that.</summary>
    IReadOnlyList<KnownError> StoppedCauses(JobHealth job) => [];
}
