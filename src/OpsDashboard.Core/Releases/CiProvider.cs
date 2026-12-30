using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Releases;

/// <summary>What went into a release: the build, commits since the previous version, merged pull requests and their work items.</summary>
public sealed class ReleaseChanges
{
    public string? BuildNumber { get; set; }
    public string? BuildUrl { get; set; }
    public string? Commit { get; set; }
    public string? PreviousCommit { get; set; }
    public string? CompareUrl { get; set; }
    public List<CommitInfo> Commits { get; set; } = [];
    public List<PullRequestInfo> PullRequests { get; set; } = [];
    public List<WorkItemInfo> WorkItems { get; set; } = [];

    /// <summary>The release went back in history: these commits were taken out rather than added.</summary>
    public bool Removed { get; set; }

    /// <summary>Why part of it is missing, e.g. the previous version's commit couldn't be found.</summary>
    public List<ChangeNote> Notes { get; set; } = [];

    /// <summary>Read-only commands that show the same.</summary>
    public List<string> Commands { get; set; } = [];
}

public sealed record ChangeNote(string Text, Explanation? Why = null);

public sealed record CommitInfo(string Id, string Message, string Author, DateTimeOffset? At, string Url);

public sealed record PullRequestInfo(int Id, string Title, string Url)
{
    public List<int> WorkItemIds { get; init; } = [];
}

public sealed record WorkItemInfo(int Id, string Title, string Type, string State, string Url);

/// <summary>A build in a CI system, as a deployment recorded it.</summary>
public sealed record BuildReference(string CollectionUrl, string Project, string BuildId);

/// <summary>Why a build ran and for whom.</summary>
/// <param name="Reason">manual, schedule, individualCI, batchedCI, pullRequest, resourceTrigger...</param>
public sealed record BuildTrigger(string Reason, string RequestedFor)
{
    /// <summary>"started manually by Jo", "started by its schedule", "started by a push (CI)"...</summary>
    public string Describe()
    {
        var who = RequestedFor.Length > 0 && !RequestedFor.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ? RequestedFor : null;
        return Reason switch
        {
            "manual" => who is null ? "started manually" : $"started manually by {who}",
            "schedule" => "started by its schedule",
            "individualCI" or "batchedCI" => who is null ? "started by a push (CI)" : $"started by a push from {who} (CI)",
            "pullRequest" => who is null ? "started by a pull request" : $"started by a pull request from {who}",
            "buildCompletion" or "resourceTrigger" => "started by another pipeline finishing",
            _ => who is null ? $"started ({Reason})" : $"started ({Reason}) for {who}",
        };
    }
}

/// <summary>
/// Reads builds, commits, pull requests and work items from where the code lives (Azure DevOps; GitHub could be another).
/// Signs in as you: no personal access tokens. Read-only.
/// </summary>
public interface ICiProvider
{
    /// <summary>e.g. "Azure DevOps".</summary>
    string Name { get; }

    /// <summary>An example of a repository URL it reads, for when a catalogue entry has something else.</summary>
    string ExampleUrl { get; }

    bool Reads(string? repositoryUrl);

    /// <summary>What's between two versions. Throws <see cref="ExplainedException"/> when it can't be read.</summary>
    Task<ReleaseChanges> GetChangesAsync(string repositoryUrl, string version, string? previousVersion, CancellationToken cancellationToken);

    bool Reads(BuildReference build);

    /// <summary>What started a build; null if it no longer exists.</summary>
    Task<BuildTrigger?> GetTriggerAsync(BuildReference build, CancellationToken cancellationToken);
}
