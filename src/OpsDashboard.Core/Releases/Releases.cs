using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Releases;

public enum ReleaseStatus
{
    /// <summary>Deployed recently; not enough time or traffic yet to judge.</summary>
    Watching = 0,
    Healthy = 1,
    Degraded = 2,

    /// <summary>An hour on, the new version still had too little traffic to compare.</summary>
    NoTraffic = 3,
}

/// <summary>A new version of a service appearing in an environment, spotted from the version its telemetry reports.</summary>
public sealed class Release
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EnvironmentId { get; set; }
    public string EnvironmentName { get; set; } = "";

    /// <summary>The service's name as telemetry reports it.</summary>
    public string Service { get; set; } = "";
    public string Version { get; set; } = "";
    public string? PreviousVersion { get; set; }
    public DateTimeOffset DetectedAt { get; set; }

    /// <summary>Went back to a version that ran before.</summary>
    public bool IsRollback { get; set; }

    public ReleaseStatus Status { get; set; }
    public ReleaseMetrics? Metrics { get; set; }
    public List<Regression> Regressions { get; set; } = [];
    public DateTimeOffset? LastChecked { get; set; }

    /// <summary>Why the last comparison couldn't be made; the verdict is then from the one before.</summary>
    public Explanation? Problem { get; set; }

    /// <summary>Telemetry the verdict was made without, because it couldn't be read.</summary>
    public List<BlindSpot> BlindSpots { get; set; } = [];

    /// <summary>Queries behind the comparison, to run yourself.</summary>
    public List<string> Commands { get; set; } = [];

    /// <summary>What went into it (commits, pull requests, work items), loaded on demand and kept.</summary>
    public ReleaseChanges? Changes { get; set; }

    public string Title => $"{Service} {Version}";

    public string Href => $"releases/{Id}";
}

/// <summary>Request volume, failures, latency and exceptions in a window either side of a release.</summary>
public sealed record HealthWindow(long Requests, long Failures, double P95Ms, long Exceptions, double Minutes)
{
    public double FailurePct => Requests == 0 ? 0 : 100.0 * Failures / Requests;
    public double PerMinute => Minutes <= 0 ? 0 : Requests / Minutes;
    public double ExceptionsPer1k => Requests == 0 ? 0 : 1000.0 * Exceptions / Requests;
}

/// <summary>One kind of exception (telemetry's problem id) before and after a release.</summary>
public sealed record ExceptionChange(string ProblemId, long After, long BeforeWindow, bool IsNew, string Message, string? SampleOperationId)
{
    public string? Type { get; init; }

    /// <summary>The innermost exception's type and message, when it has inner exceptions.</summary>
    public string? InnerType { get; init; }
    public string? InnerMessage { get; init; }
}

/// <summary>Outgoing calls to one target before and after a release.</summary>
public sealed record DependencyChange(string Target, long BeforeTotal, long BeforeFailed, long AfterTotal, long AfterFailed)
{
    /// <summary>The kind of call: HTTP, SQL, Azure Service Bus...</summary>
    public string? Type { get; init; }

    /// <summary>
    /// Result codes of the failed calls after the release: the HTTP status for HTTP calls, the SQL error number for SQL
    /// calls, or e.g. "Canceled" or "Faulted".
    /// </summary>
    public IReadOnlyList<string> FailedCodes { get; init; } = [];

    public double BeforePct => BeforeTotal == 0 ? 0 : 100.0 * BeforeFailed / BeforeTotal;
    public double AfterPct => AfterTotal == 0 ? 0 : 100.0 * AfterFailed / AfterTotal;

    /// <summary>Failing at least 5 points more often than before, with 5 or more failures.</summary>
    public bool Regressed => AfterFailed >= 5 && AfterPct - BeforePct >= 5;
}

public sealed record ReleaseMetrics(HealthWindow Before, HealthWindow After, IReadOnlyList<ExceptionChange> Exceptions, IReadOnlyList<DependencyChange> Dependencies);

/// <summary>One thing the release made worse.</summary>
public sealed record Regression(Severity Severity, string Title)
{
    public string? Detail { get; init; }
}

/// <summary>What a service's telemetry said about one version in the lookback window. An empty version means it reports none.</summary>
public sealed record VersionObservation(string Service, string Version, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, long Requests, long RecentRequests);

/// <summary>A version change found by <see cref="VersionTracker"/>, before it is saved as a <see cref="Release"/>.</summary>
public sealed record DetectedRelease(string Service, string Version, string? PreviousVersion, DateTimeOffset DetectedAt, bool IsRollback);

/// <summary>Which service and versions to compare, around when.</summary>
public sealed record ReleaseWindow(string Service, string Version, string? PreviousVersion, DateTimeOffset At, DateTimeOffset End)
{
    /// <summary>How long before the release (old version) and after it (new version) is compared.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);

    /// <summary>An exception not seen in this long before the release is new.</summary>
    public static readonly TimeSpan ExceptionHistory = TimeSpan.FromDays(7);

    public DateTimeOffset Start => At - Length;

    public static ReleaseWindow For(Release release, DateTimeOffset now) =>
        new(release.Service, release.Version, release.PreviousVersion, release.DetectedAt, now < release.DetectedAt + Length ? now : release.DetectedAt + Length);
}

/// <summary>Requests in one window ("before" or "after") as one telemetry resource counted them.</summary>
public sealed record PhaseRow(bool After, long Requests, long Failures, double P95Ms);

public sealed record ExceptionRow(string ProblemId, long Before7d, long BeforeWindow, long After, string Message, string OperationId, string Type, string InnerType, string InnerMessage);

public sealed record DependencyRow(string Target, bool After, long Total, long Failed, string Type, IReadOnlyList<string> Codes);

/// <summary>The rows behind a before/after comparison; a service can report to several telemetry resources, so rows repeat.</summary>
public sealed record ReleaseMeasurement(IReadOnlyList<PhaseRow> Phases, IReadOnlyList<ExceptionRow> Exceptions, IReadOnlyList<DependencyRow> Dependencies)
{
    public static ReleaseMeasurement Empty { get; } = new([], [], []);
}
