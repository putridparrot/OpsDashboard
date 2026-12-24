namespace OpsDashboard.Core.Model;

public enum FindingStatus
{
    Open = 0,
    Muted = 1,
    Resolved = 2,

    /// <summary>The check that raised it ran successfully and no longer reports it.</summary>
    Cleared = 3,
}

public sealed record EvidenceLink(string Label, string? Url = null, string? Command = null);

/// <summary>What a background check reports on each run. <see cref="Key"/> must be stable between runs.</summary>
public sealed record FindingReport(string Key, Severity Severity, string Title, string Detail)
{
    public string? Provider { get; init; }
    public string? ResourceId { get; init; }
    public string? EnvironmentName { get; init; }
    public Explanation? Explanation { get; init; }
    public IReadOnlyList<EvidenceLink> Evidence { get; init; } = [];
}

/// <summary>A de-duplicated problem, as stored locally.</summary>
public sealed record Finding
{
    public required string Key { get; init; }
    public required string CheckId { get; init; }
    public required Severity Severity { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public string? Provider { get; init; }
    public string? ResourceId { get; init; }
    public string? EnvironmentName { get; init; }
    public Explanation? Explanation { get; init; }
    public IReadOnlyList<EvidenceLink> Evidence { get; init; } = [];

    public required DateTimeOffset FirstSeen { get; init; }
    public required DateTimeOffset LastSeen { get; init; }
    public int Occurrences { get; init; } = 1;
    public FindingStatus Status { get; init; } = FindingStatus.Open;
    public DateTimeOffset? StatusChangedAt { get; init; }

    /// <summary>It was resolved or cleared, then came back.</summary>
    public bool Reopened { get; init; }

    /// <summary>Raised during planned work: no notification or tray alert until this time.</summary>
    public DateTimeOffset? HeldUntil { get; init; }

    /// <summary>The planned work that held it.</summary>
    public string? HeldFor { get; init; }

    public bool IsHeld(DateTimeOffset now) => HeldUntil is { } until && now < until;
}
