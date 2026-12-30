using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Releases;

/// <summary>Releases spotted from telemetry, for the Timeline, "What changed?" and chart markers.</summary>
public sealed class ReleaseChangeSource(Lazy<ReleaseService> releases) : IChangeFeed
{
    public string Name => "Releases";

    public bool ReportsDeployments => true;

    public Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderResult<IReadOnlyList<ChangeEvent>>(
            releases.Value.List([environment]).Where(r => r.DetectedAt >= from && r.DetectedAt <= to).Select(ToChange).ToList(), []));

    public static ChangeEvent ToChange(Release r) =>
        new(r.DetectedAt, ChangeKind.Deployment, $"{r.Title} {(r.IsRollback ? "rolled back" : "deployed")}{(r.Status == ReleaseStatus.Degraded ? " (made things worse)" : "")}", "Releases")
        {
            Detail = r.PreviousVersion is null ? null : $"was {r.PreviousVersion}",
            EnvironmentName = r.EnvironmentName,
            Href = r.Href,
        };
}

/// <summary>Deployments the hosting platforms recorded (Azure: App Service), for the same places.</summary>
public sealed class DeploymentHistoryChangeSource(Lazy<ReleaseService> releases) : IChangeFeed
{
    public string Name => "Deployment history";

    public bool ReportsDeployments => true;

    public async Task<ProviderResult<IReadOnlyList<ChangeEvent>>> ListChangesAsync(EnvironmentDefinition environment, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var read = await releases.Value.DeploymentsAsync([environment], from, false, cancellationToken);
        return new ProviderResult<IReadOnlyList<ChangeEvent>>(read.Items.Where(d => d.At <= to).Select(ToChange).ToList(), read.BlindSpots) { Commands = read.Commands };
    }

    public static ChangeEvent ToChange(AppDeployment d) => new(d.At, ChangeKind.Deployment, d.Title, "Deployment history")
    {
        Detail = d.Detail.Length == 0 ? null : d.Detail,
        Actor = d.StartedBy ?? d.Author,
        EnvironmentName = d.EnvironmentName,
        ResourceId = d.ResourceId,
        Link = d.BuildUrl ?? d.Url,
    };
}
