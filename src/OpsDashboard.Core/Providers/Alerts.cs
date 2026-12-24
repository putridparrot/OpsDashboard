using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

/// <summary>
/// One firing of a cloud monitoring alert rule (on Azure: an Azure Monitor alert, whether log search, metric, activity
/// log, smart detection, Site Recovery…). Read-only: the app never acknowledges or closes alerts.
/// </summary>
/// <param name="Severity">The provider's severity mapped to the app's.</param>
public sealed record CloudAlert(string Provider, string Id, string Name, Severity Severity, DateTimeOffset Start, string Source)
{
    /// <summary>The provider's own severity, e.g. "Sev1".</summary>
    public string SeverityLabel { get; init; } = "";

    /// <summary>What raised it, e.g. "Log Alerts V2", "Platform", "SmartDetector".</summary>
    public string MonitorService { get; init; } = "";

    /// <summary>The condition still holds (Azure: monitor condition "Fired" rather than "Resolved").</summary>
    public bool Fired { get; init; }

    /// <summary>What people did with it: New, Acknowledged or Closed.</summary>
    public string State { get; init; } = "";

    public bool Closed => State.Equals("Closed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Firing, and nobody has closed it.</summary>
    public bool StillFiring => Fired && !Closed;

    public string TargetId { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string TargetType { get; init; } = "";

    /// <summary>The alert rule's id; empty for some (e.g. older alerts), when the name stands in for it.</summary>
    public string RuleId { get; init; } = "";
    public DateTimeOffset? Resolved { get; init; }
    public string Description { get; init; } = "";

    /// <summary>What the condition found, e.g. "Percentage CPU (Average) was 92.5, threshold &gt; 80".</summary>
    public string ConditionSummary { get; init; } = "";

    /// <summary>What kind of alert this is and where to look, in plain words.</summary>
    public string KindExplanation { get; init; } = "";

    /// <summary>Log alerts: the query the rule runs, and a link to its results.</summary>
    public string? Query { get; init; }
    public string? ResultsLink { get; init; }

    /// <summary>The provider's raw details of the condition, as readable text.</summary>
    public string ContextText { get; init; } = "";

    /// <summary>The alert in the provider's portal.</summary>
    public string? Link { get; init; }
    public string? EnvironmentName { get; init; }

    public string RuleKey => RuleId.Length > 0 ? RuleId : Name;

    /// <summary>Repeat firings of the same rule on the same target share this.</summary>
    public string GroupKey => $"{Provider}|{RuleKey}|{TargetId}".ToLowerInvariant();

    public string TargetDisplay => TargetName.Length > 0 ? TargetName : TargetId.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
}

/// <summary>The repeat firings of one rule on one target, newest first.</summary>
public sealed record AlertGroup(string Key, IReadOnlyList<CloudAlert> Alerts)
{
    public CloudAlert Latest => Alerts[0];
    public int Count => Alerts.Count;
    public DateTimeOffset First => Alerts.Min(a => a.Start);
    public DateTimeOffset Last => Alerts.Max(a => a.Start);
    public bool StillFiring => Alerts.Any(a => a.StillFiring);

    /// <summary>The firing that matters most: the latest still firing, else the latest.</summary>
    public CloudAlert Current => Alerts.FirstOrDefault(a => a.StillFiring) ?? Latest;

    /// <summary>The worst severity of its firings (of the still-firing ones, if any).</summary>
    public Severity Severity => (StillFiring ? Alerts.Where(a => a.StillFiring) : Alerts).Max(a => a.Severity);
}

/// <summary>Alerts raised by the cloud's own monitoring rules: Azure Monitor alerts, CloudWatch alarms, Cloud Monitoring incidents.</summary>
public interface IAlertProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>Alerts that started in the last <paramref name="history"/>, plus any still firing from before.</summary>
    Task<ProviderResult<IReadOnlyList<CloudAlert>>> ListAlertsAsync(IReadOnlyList<CloudScope> scopes, TimeSpan history, CancellationToken cancellationToken);

    IReadOnlyList<string> DescribeCommands(IReadOnlyList<CloudScope> scopes, TimeSpan history);
}
