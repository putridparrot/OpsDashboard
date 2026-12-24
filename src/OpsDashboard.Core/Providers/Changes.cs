using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Providers;

public enum ChangeKind
{
    /// <summary>Something was changed: a resource created, updated or deleted, a setting changed.</summary>
    Change,

    /// <summary>A setting, feature flag, secret or certificate was added or updated (never its value).</summary>
    Configuration,

    /// <summary>A new version went out: a Kubernetes rollout, a Helm upgrade, an app deployment.</summary>
    Deployment,

    /// <summary>A monitoring alert fired.</summary>
    Alert,

    /// <summary>The cloud provider reported an issue or maintenance.</summary>
    ProviderHealth,

    /// <summary>The app raised a finding.</summary>
    Finding,
}

/// <summary>One thing that happened, for the Timeline: a change, a deployment, an alert, an outage, a finding.</summary>
public sealed record ChangeEvent(DateTimeOffset At, ChangeKind Kind, string Title, string Source)
{
    public string? Detail { get; init; }

    /// <summary>Who made the change, when known.</summary>
    public string? Actor { get; init; }

    /// <summary>Where to see it outside the app (the cloud's portal…).</summary>
    public string? Link { get; init; }

    /// <summary>Where to see it in the app.</summary>
    public string? Href { get; init; }

    /// <summary>For alerts and findings: how bad.</summary>
    public Severity? Severity { get; init; }
    public string? ResourceId { get; init; }
    public string? EnvironmentName { get; init; }

    /// <summary>A sign of trouble (an alert, an outage or a finding of warning or worse), not a change.</summary>
    public bool IsTrouble => Kind is ChangeKind.Alert or ChangeKind.ProviderHealth or ChangeKind.Finding && Severity >= Model.Severity.Warning;

    /// <summary>Something someone did, so a possible cause of trouble that followed.</summary>
    public bool IsChange => Kind is ChangeKind.Change or ChangeKind.Configuration or ChangeKind.Deployment;
}

/// <summary>
/// What happened in an environment, for the Timeline, "What changed?" and Investigate: Azure's change log, Kubernetes rollouts, alerts… Asked one
/// environment at a time, within that environment's limits.
/// </summary>
public interface IChangeFeed
{
    /// <summary>Shown as the source, and as a toggle on the Timeline.</summary>
    string Name { get; }

    /// <summary>It reports what changed (or the provider's own events), which may explain a problem; false for signs of trouble such as alerts.</summary>
    bool ReportsChanges => true;

    /// <summary>It reports deployments or rollouts, so charts ask it for markers; the others aren't asked.</summary>
    bool ReportsDeployments => false;

    Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
