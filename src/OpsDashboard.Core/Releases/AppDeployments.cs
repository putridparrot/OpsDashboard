using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Releases;

/// <summary>A deployment the hosting platform recorded for an app (Azure: App Service's history of a Function App or Web App).</summary>
public sealed record AppDeployment(string App, string Kind, DateTimeOffset At, bool Succeeded)
{
    public string EnvironmentName { get; init; } = "";
    public string Provider { get; init; } = "";
    public string? ResourceId { get; init; }

    /// <summary>The deployment's id in the platform's history, for reading its log.</summary>
    public string? Id { get; init; }

    public string? Author { get; init; }
    public string? Deployer { get; init; }

    public string? Message { get; init; }

    /// <summary>Where the platform shows it.</summary>
    public string? Url { get; init; }

    /// <summary>A slot swap (e.g. staging into production) rather than new code going onto a slot.</summary>
    public bool IsSwap { get; init; }

    /// <summary>The slot code went onto, or "staging → production" for a swap.</summary>
    public string? Slot { get; init; }
    public string? BuildNumber { get; init; }

    /// <summary>The build that deployed it, when the deployment says which.</summary>
    public BuildReference? Build { get; init; }
    public string? BuildUrl { get; init; }
    public string? CommitId { get; init; }
    public string? Branch { get; init; }

    /// <summary>Same commit as the deployment before it: a re-run or scheduled pipeline, not new code.</summary>
    public bool SameCodeAsBefore { get; init; }

    /// <summary>What started the pipeline, from the CI system, e.g. "started manually by Jo".</summary>
    public string? StartedBy { get; init; }

    public string Title => !Succeeded
        ? $"{App} {(IsSwap ? "slot swap" : "deployment")} failed"
        : IsSwap ? $"{App}: {Slot ?? "slot"} swapped in" : $"{App} deployed{(Slot is { Length: > 0 } s && s != "production" ? $" to {s}" : "")}";

    public string Detail => string.Join(" · ", new[]
        {
            StartedBy,
            SameCodeAsBefore ? "redeploy of the same commit (no code change)" : null,
            BuildNumber is { Length: > 0 } b ? $"build {b}" : null,
            CommitId is { Length: >= 7 } c ? $"commit {c[..7]}{(Branch is { Length: > 0 } br ? $" ({br})" : "")}" : null,
            Deployer is { Length: > 0 } d ? $"via {d}" : null,
            // The recorded author is often the pipeline's or service connection's identity, not who started it.
            StartedBy is null && Author is { Length: > 0 } a ? $"recorded as {a}" : null,
            Message is { Length: > 120 } m ? m[..119] + "…" : Message,
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>A failed deployment as error text for the likely cause: what failed, on which app, and its message.</summary>
    public string FailureText => string.Join("\n", new[]
        {
            $"{Title}{(Slot is { Length: > 0 } s ? $" ({s})" : "")}.",
            Message,
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>
    /// Marks deployments that put the same commit on the same slot as the previous one: re-runs or scheduled pipelines,
    /// which look like releases but change nothing. Expects one app's history.
    /// </summary>
    public static IReadOnlyList<AppDeployment> MarkRedeploys(IEnumerable<AppDeployment> history)
    {
        var ordered = history.OrderBy(d => d.At).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var d = ordered[i];
            if (d.CommitId is null)
                continue;
            var previous = ordered.Take(i).LastOrDefault(e => e.Succeeded && e.IsSwap == d.IsSwap && e.Slot == d.Slot && e.CommitId is not null);
            if (previous?.CommitId == d.CommitId)
                ordered[i] = d with { SameCodeAsBefore = true };
        }
        return ordered;
    }
}

/// <summary>Why a deployment failed, and its log's lines, oldest first.</summary>
public sealed record DeploymentFailure(Explanation Why, IReadOnlyList<string> Log);

/// <summary>
/// The hosting platform's own record of deployments. Catches those of services that don't report a version in their
/// telemetry, which Azure Functions usually don't. Read-only.
/// </summary>
public interface IDeploymentHistoryProvider
{
    string Provider { get; }

    /// <summary>e.g. "App Service deployments".</summary>
    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<AppDeployment>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Reads a failed deployment's log and says what it means. Doesn't throw when there's no log.</summary>
    Task<DeploymentFailure> ExplainAsync(AppDeployment deployment, CancellationToken cancellationToken);
}
