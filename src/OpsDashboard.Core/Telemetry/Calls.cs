using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

/// <summary>One telemetry item in an operation: a request, dependency call, exception, trace or event.</summary>
public sealed record CallRecord
{
    public DateTimeOffset Timestamp { get; init; }
    public string ItemType { get; init; } = "";
    public string Name { get; init; } = "";
    public TimeSpan Duration { get; init; }
    public bool Failed { get; init; }
    public string ResultCode { get; init; } = "";
    public string Target { get; init; } = "";
    public string Role { get; init; } = "";

    /// <summary>The instance that served it: the pod name on Kubernetes.</summary>
    public string Instance { get; init; } = "";

    public string Id { get; init; } = "";
    public string ParentId { get; init; } = "";

    /// <summary>Exceptions: the problem id they're grouped by (type and method).</summary>
    public string ProblemId { get; init; } = "";

    /// <summary>Exception message, trace message, dependency command/URL or request URL.</summary>
    public string Detail { get; init; } = "";

    /// <summary>Dependencies: the kind of call (SQL, HTTP, Azure Service Bus...), which says what <see cref="ResultCode"/> means.</summary>
    public string DependencyType { get; init; } = "";

    /// <summary>Exceptions: the outermost exception's message (<see cref="Detail"/> prefers the innermost).</summary>
    public string OuterMessage { get; init; } = "";

    /// <summary>Exceptions: the innermost exception's type and message, often the real cause.</summary>
    public string InnermostType { get; init; } = "";

    public string InnermostMessage { get; init; } = "";

    /// <summary>Exceptions: the method it was thrown from.</summary>
    public string Method { get; init; } = "";

    /// <summary>Traces: severity level (3 = Error, 4 = Critical).</summary>
    public int? SeverityLevel { get; init; }

    public bool IsErrorLog => ItemType == "trace" && SeverityLevel >= 3;
}

/// <summary>An operation that matched what was reported, summarised for picking which one to investigate.</summary>
public sealed record OperationMatch(string OperationId, DateTimeOffset Start, string Name, string User, string Role, int Items, int Failures, int Exceptions);

/// <summary>Normal duration and failure rate for a call over the previous 7 days.</summary>
public sealed record CallBaseline(string ItemType, string Role, string Name, string Target, long Count, double P50Ms, double P95Ms, double FailurePct)
{
    public string Key => CallAnalyzer.BaselineKey(ItemType, Role, Name, Target);
}

/// <summary>How widespread a failure is: around the reported time and over the last 7 days.</summary>
public sealed record BlastRadius(string Signature, long AroundCount, long AroundOperations, long AroundUsers, long Total7d, DateTimeOffset? FirstSeen);

public enum ClueKind
{
    RootCause,
    Exception,
    ErrorLog,
    Slow,
    Spread,
    New,
    Change,

    /// <summary>From another plugin, e.g. Kubernetes pod restarts.</summary>
    Infrastructure,
}

public sealed record Clue(ClueKind Kind, Severity Severity, string Title)
{
    public string? Detail { get; init; }

    /// <summary>The call this clue is about, so the call list can highlight it.</summary>
    public CallRecord? Call { get; init; }

    /// <summary>In-app link to see more.</summary>
    public string? Href { get; init; }
}

/// <summary>Everything found for one operation, ready to show, export or hand to an AI assistant.</summary>
public sealed class InvestigationReport
{
    public required string Environment { get; init; }
    public required string OperationId { get; init; }
    public IReadOnlyList<CallRecord> Calls { get; init; } = [];
    public IReadOnlyList<Clue> Clues { get; init; } = [];
    public IReadOnlyList<ChangeEvent> Changes { get; init; } = [];
    public IReadOnlyList<InvestigationEvidence> Evidence { get; init; } = [];
    public BlastRadius? Spread { get; init; }
    public CallRecord? RootCause { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];

    /// <summary>Read-only commands that show the same telemetry, for "see it yourself".</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    public DateTimeOffset Start => Calls.Count > 0 ? Calls[0].Timestamp : default;
    public TimeSpan Duration => Calls.Count > 0 ? Calls.Max(c => c.Timestamp + c.Duration) - Start : TimeSpan.Zero;
}

/// <summary>A saved investigation: what was reported, the operation looked at, and the user's notes.</summary>
public sealed class SavedInvestigation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public string Environment { get; set; } = "";
    public string? SearchText { get; set; }
    public DateTimeOffset? Around { get; set; }
    public string? OperationId { get; set; }
    public string Summary { get; set; } = "";
    public string Notes { get; set; } = "";
}
