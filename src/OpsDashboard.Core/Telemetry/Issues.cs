namespace OpsDashboard.Core.Telemetry;

/// <summary>One exception type in one place (a problem id) over the last 14 days.</summary>
public sealed record IssueSummary
{
    public required string ProblemId { get; init; }
    public string Type { get; init; } = "";
    public string Method { get; init; } = "";
    public string Message { get; init; } = "";
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>App versions it occurred in.</summary>
    public IReadOnlyList<string> Versions { get; init; } = [];
    public long Total { get; init; }
    public long Last24h { get; init; }
    public long Previous24h { get; init; }
    public long Users { get; init; }
    public long Operations { get; init; }

    /// <summary>First occurrence within the 14-day window.</summary>
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public string? SampleOperationId { get; init; }

    /// <summary>Occurrences per 6 hours over the last 7 days, oldest first.</summary>
    public IReadOnlyList<long> Trend { get; init; } = [];

    /// <summary>Where it came from (e.g. the App Insights resource), to open it there.</summary>
    public string? SourceId { get; init; }
}

public enum IssueResolution
{
    Open,
    Resolved,
    Ignored,
}

/// <summary>What the team decided about an issue. Kept locally per environment, separate from the telemetry.</summary>
public sealed class IssueState
{
    public IssueResolution Resolution { get; set; }
    public DateTimeOffset? Changed { get; set; }

    /// <summary>
    /// Versions the issue had been seen in when it was resolved. It keeps happening on those until the fix is
    /// deployed, so only a different version hitting it counts as a regression.
    /// </summary>
    public List<string> KnownVersions { get; set; } = [];
    public string? Note { get; set; }
}

public enum IssueStatus
{
    New,
    Regressed,
    Open,
    Resolved,
    Ignored,
}

public static class IssueRules
{
    /// <summary>A new issue raises a finding once it has happened this many times in a day.</summary>
    public const long NewIssueMinimum = 5;

    /// <summary>...and an error once it has hit this many users.</summary>
    public const long ManyUsers = 10;

    /// <summary>Every service that hit it is hidden in the catalogue (known noise), so it's left off unless asked for.</summary>
    public static bool OnlyFromHidden(IssueSummary issue, IReadOnlySet<string> hidden) =>
        hidden.Count > 0 && issue.Services.Count > 0 && issue.Services.All(hidden.Contains);

    public static IssueStatus StatusOf(IssueSummary issue, IssueState? state, DateTimeOffset now) => state?.Resolution switch
    {
        IssueResolution.Ignored => IssueStatus.Ignored,
        IssueResolution.Resolved when IsRegression(issue, state) => IssueStatus.Regressed,
        IssueResolution.Resolved => IssueStatus.Resolved,
        _ when issue.FirstSeen > now.AddDays(-1) => IssueStatus.New,
        _ => IssueStatus.Open,
    };

    /// <summary>
    /// Seen since it was resolved, in a version it wasn't seen in before. Without version information any
    /// occurrence after resolving counts.
    /// </summary>
    public static bool IsRegression(IssueSummary issue, IssueState state) =>
        state.Changed is { } resolved && issue.LastSeen > resolved
        && (state.KnownVersions.Count == 0 || issue.Versions.Count == 0 || issue.Versions.Any(v => !state.KnownVersions.Contains(v)));

    /// <summary>Resolved, but still happening on a version it was already seen in: the fix probably isn't deployed yet.</summary>
    public static bool AwaitingFix(IssueSummary issue, IssueState? state) =>
        state is { Resolution: IssueResolution.Resolved, Changed: { } resolved } && issue.LastSeen > resolved && !IsRegression(issue, state);

    /// <summary>At least doubling day on day, and not just a handful.</summary>
    public static bool IsTrendingUp(IssueSummary issue) => issue.Last24h >= 10 && issue.Last24h >= 2 * Math.Max(1, issue.Previous24h);

    /// <summary>The same problem id reported by several telemetry resources, combined.</summary>
    public static IssueSummary Merge(IReadOnlyList<IssueSummary> parts)
    {
        if (parts.Count == 1)
            return parts[0];
        var trendLength = parts.Max(p => p.Trend.Count);
        return parts[0] with
        {
            Services = parts.SelectMany(p => p.Services).Distinct().ToList(),
            Versions = parts.SelectMany(p => p.Versions).Distinct().ToList(),
            Total = parts.Sum(p => p.Total),
            Last24h = parts.Sum(p => p.Last24h),
            Previous24h = parts.Sum(p => p.Previous24h),
            Users = parts.Sum(p => p.Users),
            Operations = parts.Sum(p => p.Operations),
            FirstSeen = parts.Min(p => p.FirstSeen),
            LastSeen = parts.Max(p => p.LastSeen),
            SampleOperationId = parts.MaxBy(p => p.LastSeen)!.SampleOperationId,
            Trend = Enumerable.Range(0, trendLength).Select(i => parts.Sum(p => i < p.Trend.Count ? p.Trend[i] : 0)).ToList(),
        };
    }

    /// <summary>
    /// What the background check reports: a new issue that's happened at least <paramref name="newIssueMinimum"/> times
    /// (an error once many users hit it), or a regression. Null when it needs no attention.
    /// </summary>
    public static Model.FindingReport? Finding(string environment, IssueSummary issue, IssueStatus status, long newIssueMinimum = NewIssueMinimum)
    {
        var evidence = new List<Model.EvidenceLink> { new("Open the issue", Href(environment, issue.ProblemId)) };
        if (issue.SampleOperationId is { Length: > 0 } op)
            evidence.Add(new Model.EvidenceLink("Investigate a recent occurrence", InvestigateHref(environment, op)));
        return status switch
        {
            IssueStatus.Regressed => new Model.FindingReport($"{Key(environment, issue.ProblemId)}|regressed", Model.Severity.Error,
                $"Regressed: {issue.ProblemId}",
                $"Marked resolved, but seen again in {string.Join(", ", issue.Versions.TakeLast(3).DefaultIfEmpty("an unknown version"))}. " +
                $"{issue.Last24h:N0} in the last day, {issue.Users:N0} users.\n{issue.Message}")
            {
                EnvironmentName = environment,
                Evidence = evidence,
            },
            IssueStatus.New when issue.Last24h >= newIssueMinimum => new Model.FindingReport($"{Key(environment, issue.ProblemId)}|new",
                issue.Users >= ManyUsers ? Model.Severity.Error : Model.Severity.Warning,
                $"New issue: {issue.ProblemId}",
                $"{issue.Last24h:N0} times since {issue.FirstSeen:dd MMM HH:mm} UTC, {issue.Users:N0} users, in {string.Join(", ", issue.Services.DefaultIfEmpty("an unnamed service"))}.\n{issue.Message}")
            {
                EnvironmentName = environment,
                Evidence = evidence,
            },
            _ => null,
        };
    }

    public static string Key(string environment, string problemId) => $"issue|{environment}|{problemId}";

    public static string Href(string environment, string problemId) =>
        $"/issues?env={Uri.EscapeDataString(environment)}&problem={Uri.EscapeDataString(problemId)}";

    public static string InvestigateHref(string environment, string operationId) =>
        $"/investigate?env={Uri.EscapeDataString(environment)}&op={Uri.EscapeDataString(operationId)}";

    /// <summary>"System.Data.SqlClient.SqlException" → "SqlException".</summary>
    public static string ShortType(string type) => type.LastIndexOf('.') is var i and >= 0 ? type[(i + 1)..] : type;
}
