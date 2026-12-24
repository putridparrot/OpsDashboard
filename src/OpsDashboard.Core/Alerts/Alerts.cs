using System.Text;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Alerts;

/// <summary>
/// One firing of an alert rule in the cloud's own monitoring (Azure Monitor alerts; later CloudWatch alarms…). Read-only:
/// the app never acknowledges or closes alerts or changes rules.
/// </summary>
/// <param name="ProviderSeverity">The provider's own severity text, e.g. Sev0–Sev4.</param>
/// <param name="Source">What raised it, e.g. "Log Alerts V2", "Platform", "SmartDetector".</param>
/// <param name="Condition">Fired or Resolved.</param>
/// <param name="State">What people did with it: New, Acknowledged or Closed.</param>
public sealed record CloudAlert(string Provider, string Id, string Name, Severity Severity, string ProviderSeverity, string Source, string Condition, string State, DateTimeOffset Start)
{
    public string TargetId { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string TargetType { get; init; } = "";
    public string TargetGroup { get; init; } = "";

    /// <summary>The alert rule's id; empty for some alerts.</summary>
    public string Rule { get; init; } = "";
    public DateTimeOffset? LastModified { get; init; }
    public DateTimeOffset? Resolved { get; init; }
    public string Description { get; init; } = "";

    /// <summary>What the alert's context says, in one line, e.g. "Percentage CPU (Average) was 92.5, threshold &gt; 80".</summary>
    public string Summary { get; init; } = "";

    /// <summary>What kind of alert this is and where to look, in plain words.</summary>
    public string KindExplanation { get; init; } = "";

    /// <summary>Log alerts: the query the rule runs.</summary>
    public string? Query { get; init; }

    /// <summary>The context as text (indented JSON), for the detail view.</summary>
    public string Context { get; init; } = "";
    public string? Url { get; init; }
    public string? RuleUrl { get; init; }
    public string? ResultsUrl { get; init; }
    public string EnvironmentName { get; init; } = "";

    public bool IsFired => Condition.Equals("Fired", StringComparison.OrdinalIgnoreCase);
    public bool IsClosed => State.Equals("Closed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Still firing and nobody has closed it.</summary>
    public bool IsFiring => IsFired && !IsClosed;

    public string RuleKey => Rule.Length > 0 ? Rule : Name;

    /// <summary>Repeat firings of the same rule on the same target share this.</summary>
    public string GroupKey => $"{RuleKey}|{TargetId}".ToLowerInvariant();

    public string TargetDisplay => TargetName.Length > 0 ? TargetName : TargetId.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
}

/// <summary>The repeat firings of one rule on one target, newest first.</summary>
public sealed record AlertGroup(string Key, IReadOnlyList<CloudAlert> Alerts)
{
    public CloudAlert Latest => Alerts[0];
    public int Count => Alerts.Count;
    public DateTimeOffset First => Alerts.Min(a => a.Start);
    public DateTimeOffset Last => Alerts.Max(a => a.Start);
    public bool StillFiring => Alerts.Any(a => a.IsFiring);

    /// <summary>The worst severity of its firings (still-firing ones, if any).</summary>
    public Severity Severity => (StillFiring ? Alerts.Where(a => a.IsFiring) : Alerts).Max(a => a.Severity);
    public string EnvironmentName => Latest.EnvironmentName;
}

public static class AlertRules
{
    /// <summary>Repeat firings grouped by rule and target: still firing first, then worst, then latest.</summary>
    public static IReadOnlyList<AlertGroup> Group(IEnumerable<CloudAlert> alerts) =>
        alerts
            .GroupBy(a => a.GroupKey)
            .Select(g => new AlertGroup(g.Key, g.OrderByDescending(a => a.Start).ToList()))
            .OrderByDescending(g => g.StillFiring)
            .ThenByDescending(g => g.Severity)
            .ThenByDescending(g => g.Last)
            .ToList();

    /// <summary>"Fired 4 times between Mon 27 Oct 09:12 and Tue 28 Oct 10:40, still firing".</summary>
    public static string Describe(AlertGroup g)
    {
        var times = g.Count == 1 ? "Fired once" : $"Fired {g.Count} times";
        var when = g.Count == 1 ? $"at {g.Last.ToLocalTime():ddd dd MMM HH:mm}" : $"between {g.First.ToLocalTime():ddd dd MMM HH:mm} and {g.Last.ToLocalTime():ddd dd MMM HH:mm}";
        return $"{times} {when}, {(g.StillFiring ? "still firing" : "resolved or closed")}";
    }

    /// <summary>The text the likely-cause rules read: name, description, target and what the context says.</summary>
    public static string ErrorText(CloudAlert a)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Alert '{a.Name}' ({a.ProviderSeverity}, {a.Source}) on {a.TargetDisplay}{(a.TargetType.Length > 0 ? $" ({a.TargetType})" : "")}.");
        if (a.Description.Length > 0)
            sb.AppendLine(a.Description);
        if (a.Summary.Length > 0)
            sb.AppendLine(a.Summary);
        if (a.Query is { Length: > 0 } q)
            sb.AppendLine(q.Length > 1000 ? q[..1000] + "…" : q);
        return sb.ToString().Trim();
    }

    /// <summary>A still-firing group as a finding: the same rule on the same target is one finding however often it fires.</summary>
    public static FindingReport Finding(AlertGroup g) =>
        new($"alert|{g.Key}", g.Severity, $"Alert firing: {g.Latest.Name} on {g.Latest.TargetDisplay}",
            string.Join(" ", new[] { Describe(g) + ".", g.Latest.Summary, g.Latest.Description }.Where(s => !string.IsNullOrWhiteSpace(s))))
        {
            Provider = g.Latest.Provider,
            ResourceId = g.Latest.TargetId.StartsWith('/') ? g.Latest.TargetId : null,
            EnvironmentName = g.EnvironmentName,
            Evidence =
            [
                new EvidenceLink("Alerts", $"alerts?env={Uri.EscapeDataString(g.EnvironmentName)}&q={Uri.EscapeDataString(g.Latest.Name)}"),
                .. g.Latest.Url is null ? Array.Empty<EvidenceLink>() : [new EvidenceLink("Open the alert in the portal", g.Latest.Url)],
            ],
        };
}

/// <summary>Implemented by cloud plugins that read the alerts their monitoring raised. Read-only.</summary>
public interface IAlertProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>Alerts that started since the time, plus any still firing, in these scopes.</summary>
    Task<ProviderResult<IReadOnlyList<CloudAlert>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken);
}
