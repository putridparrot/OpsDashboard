using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Plugins.Azure;

/// <summary>An Azure Repos Git repository, from its URL.</summary>
public sealed partial record AzureDevOpsRepo(string Organization, string Project, string Repository)
{
    public string BaseUrl => $"https://dev.azure.com/{Uri.EscapeDataString(Organization)}/{Uri.EscapeDataString(Project)}";

    public string WebUrl => $"{BaseUrl}/_git/{Uri.EscapeDataString(Repository)}";

    /// <summary>
    /// Reads https://dev.azure.com/org/project/_git/repo, https://org.visualstudio.com/project/_git/repo and the SSH form
    /// git@ssh.dev.azure.com:v3/org/project/repo. Null for anything else (e.g. GitHub).
    /// </summary>
    public static AzureDevOpsRepo? TryParse(string? url)
    {
        var match = new[] { DevAzure(), VisualStudio(), Ssh() }.Select(r => r.Match((url ?? "").Trim())).FirstOrDefault(m => m.Success);
        return match is null ? null : new(Part("org"), Part("project"), Part("repo"));
        string Part(string name) => Uri.UnescapeDataString(match.Groups[name].Value);
    }

    /// <summary>
    /// The address is Azure DevOps itself. Your sign-in's token goes with every call, so nothing else may be called,
    /// whatever address a deployment's record gives.
    /// </summary>
    public static bool IsAzureDevOps(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>A commit SHA inside a version string, e.g. "1.4.3+a1b2c3d" or "20261029.3-a1b2c3d4e5".</summary>
    public static string? CommitInVersion(string version) => ShaPattern().Match(version) is { Success: true } m ? m.Value : null;

    /// <summary>"Merged PR 123: Fix the thing" (Azure Repos' merge commit message) → (123, "Fix the thing").</summary>
    public static (int Id, string Title)? MergedPullRequest(string commitMessage) =>
        MergedPr().Match(commitMessage) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var id) ? (id, m.Groups[2].Value.Trim()) : null;

    [GeneratedRegex(@"^https://(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)/(?<project>[^/]+)/_git/(?<repo>[^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DevAzure();

    [GeneratedRegex(@"^https://(?<org>[^./]+)\.visualstudio\.com/(?:DefaultCollection/)?(?<project>[^/]+)/_git/(?<repo>[^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudio();

    [GeneratedRegex(@"^git@ssh\.dev\.azure\.com:v3/(?<org>[^/]+)/(?<project>[^/]+)/(?<repo>[^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Ssh();

    // 7-40 hex characters with at least one letter and one digit, so plain numbers and words like "deadbeef" in a name are less likely.
    [GeneratedRegex(@"(?<![0-9a-z])(?=[0-9a-f]*[a-f])(?=[0-9a-f]*\d)[0-9a-f]{7,40}(?![0-9a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ShaPattern();

    [GeneratedRegex(@"^Merged PR (\d+):\s*(.+)", RegexOptions.IgnoreCase)]
    private static partial Regex MergedPr();
}

/// <summary>
/// Azure DevOps builds, commits, pull requests and work items, with your Azure sign-in: Azure DevOps accepts Entra tokens
/// for its own resource, so no personal access token is needed. GETs only.
/// </summary>
public sealed class AzureDevOps : ICiProvider
{
    /// <summary>The Entra application for Azure DevOps (the one az devops uses).</summary>
    public const string Resource = "499b84ac-1321-427f-aa17-267ca6975798";
    private const string Api = "api-version=7.1";

    // Unauthenticated calls are redirected to a sign-in page: that's a refusal, not something to follow.
    private static readonly HttpMessageHandler SharedHandler = new HttpClientHandler { AllowAutoRedirect = false };

    private readonly Func<CancellationToken, Task<string>> _token;
    private readonly Func<CancellationToken, Task> _forgetToken;
    private readonly HttpClient _http;

    public AzureDevOps(ArmHttp arm)
        : this(ct => arm.TokenAsync($"{Resource}/.default", ct), arm.ForgetTokensAsync, SharedHandler)
    {
    }

    internal AzureDevOps(Func<CancellationToken, Task<string>> token, Func<CancellationToken, Task> forgetToken, HttpMessageHandler handler)
    {
        _token = token;
        _forgetToken = forgetToken;
        _http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public string Name => "Azure DevOps";

    public string ExampleUrl => "https://dev.azure.com/org/project/_git/repo";

    public bool Reads(string? repositoryUrl) => AzureDevOpsRepo.TryParse(repositoryUrl) is not null;

    public bool Reads(BuildReference build) => AzureDevOpsRepo.IsAzureDevOps(build.CollectionUrl);

    public async Task<ReleaseChanges> GetChangesAsync(string repositoryUrl, string version, string? previousVersion, CancellationToken cancellationToken)
    {
        var repo = AzureDevOpsRepo.TryParse(repositoryUrl) ?? throw new ArgumentException("Not an Azure Repos URL.", nameof(repositoryUrl));
        var changes = new ReleaseChanges();
        var repoId = Str(await GetAsync($"{repo.BaseUrl}/_apis/git/repositories/{Uri.EscapeDataString(repo.Repository)}?{Api}", cancellationToken), "id");

        var (commit, build) = await ResolveAsync(repo, repoId, version, cancellationToken);
        changes.Commit = commit;
        changes.BuildNumber = build?.Number;
        changes.BuildUrl = build?.Url;
        changes.Commands.Add(Rest(BuildsUrl(repo, repoId, version)));
        if (commit is null)
        {
            changes.Notes.Add(new($"Couldn't find the commit for {version}: it has no commit SHA in it, and no build in {repo.Repository} has that build number.", AzureDevOpsErrors.VersionNotMatched));
            return changes;
        }

        var previous = previousVersion is null ? null : (await ResolveAsync(repo, repoId, previousVersion, cancellationToken)).Commit;
        changes.PreviousCommit = previous;
        IReadOnlyList<JsonElement> commits;
        if (previous is null)
        {
            var url = CommitsUrl(repo, repoId, commit, null, 20);
            commits = Items(await GetAsync(url, cancellationToken));
            changes.Commands.Add(Rest(url));
            changes.Notes.Add(previousVersion is null
                ? new("No previous version, so these are the latest 20 commits up to this one.")
                : new($"Couldn't find the commit for the previous version ({previousVersion}), so these are the latest 20 commits up to this one.", AzureDevOpsErrors.VersionNotMatched));
        }
        else if (previous.Equals(commit, StringComparison.OrdinalIgnoreCase))
        {
            commits = [];
            changes.Notes.Add(new("Both versions were built from the same commit, so no code changed: a rebuild, or only settings or packages did."));
        }
        else
        {
            changes.CompareUrl = $"{repo.WebUrl}/branchCompare?baseVersion=GC{previous}&targetVersion=GC{commit}";
            (commits, changes.Removed, var url) = await CompareAsync(repo, repoId, commit, previous, cancellationToken);
            changes.Commands.Add(Rest(url));
            if (commits.Count == MaxCommits)
                changes.Notes.Add(new($"Only the latest {MaxCommits} commits are listed."));
        }

        changes.Commits = commits.Select(c =>
        {
            var author = c.TryGetProperty("author", out var a) ? a : default;
            return new CommitInfo(Str(c, "commitId"), Str(c, "comment").Split('\n')[0].Trim(), Str(author, "name"),
                DateTimeOffset.TryParse(Str(author, "date"), System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : null, $"{repo.WebUrl}/commit/{Str(c, "commitId")}");
        }).ToList();
        changes.PullRequests = await PullRequestsAsync(repo, repoId, changes.Commits, cancellationToken);
        changes.WorkItems = await WorkItemsAsync(repo, changes.PullRequests, cancellationToken);
        return changes;
    }

    private const int MaxCommits = 200;

    /// <summary>
    /// Commits in the new version that aren't in the previous one. The API's documentation doesn't say which side of a
    /// comparison is left out, so the answer is checked: it must contain the new commit itself. When neither direction does,
    /// the new commit is older than the previous one, and what's between them was taken out.
    /// </summary>
    private async Task<(IReadOnlyList<JsonElement> Commits, bool Removed, string Url)> CompareAsync(AzureDevOpsRepo repo, string repoId, string commit, string previous, CancellationToken cancellationToken)
    {
        (IReadOnlyList<JsonElement>, bool, string)? removed = null;
        foreach (var (item, compare) in new[] { (commit, previous), (previous, commit) })
        {
            var url = CommitsUrl(repo, repoId, item, compare, MaxCommits);
            var found = Items(await GetAsync(url, cancellationToken));
            if (Has(found, commit))
                return (found, false, url);
            if (Has(found, previous))
                removed = (found, true, url);
        }
        return removed ?? ([], false, CommitsUrl(repo, repoId, commit, previous, MaxCommits));

        // A version can carry a shortened SHA.
        static bool Has(IReadOnlyList<JsonElement> commits, string id) => commits.Any(c => Str(c, "commitId").StartsWith(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Azure Repos' merge commits read "Merged PR 123: title".</summary>
    private async Task<List<PullRequestInfo>> PullRequestsAsync(AzureDevOpsRepo repo, string repoId, IReadOnlyList<CommitInfo> commits, CancellationToken cancellationToken)
    {
        var merged = commits.Select(c => AzureDevOpsRepo.MergedPullRequest(c.Message)).OfType<(int Id, string Title)>().DistinctBy(p => p.Id).Take(30).ToList();
        using var gate = new SemaphoreSlim(6);
        return [.. await Task.WhenAll(merged.Select(async pr =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var items = await TryGetAsync($"{repo.BaseUrl}/_apis/git/repositories/{repoId}/pullRequests/{pr.Id}/workitems?{Api}", cancellationToken);
                return new PullRequestInfo(pr.Id, pr.Title, $"{repo.WebUrl}/pullrequest/{pr.Id}")
                {
                    WorkItemIds = items is { } w ? Items(w).Select(i => int.TryParse(Str(i, "id"), out var id) ? id : 0).Where(id => id > 0).ToList() : [],
                };
            }
            finally
            {
                gate.Release();
            }
        }))];
    }

    private async Task<List<WorkItemInfo>> WorkItemsAsync(AzureDevOpsRepo repo, IReadOnlyList<PullRequestInfo> pullRequests, CancellationToken cancellationToken)
    {
        var ids = pullRequests.SelectMany(p => p.WorkItemIds).Distinct().Take(100).ToList();
        if (ids.Count == 0 || await TryGetAsync(
                $"{repo.BaseUrl}/_apis/wit/workitems?ids={string.Join(",", ids)}&fields=System.Title,System.WorkItemType,System.State&errorPolicy=omit&{Api}", cancellationToken) is not { } found)
            return [];
        return Items(found)
            .Where(w => w.ValueKind == JsonValueKind.Object && w.TryGetProperty("fields", out _) && w.TryGetProperty("id", out _))
            .Select(w =>
            {
                var fields = w.GetProperty("fields");
                var id = w.GetProperty("id").GetInt32();
                return new WorkItemInfo(id, Str(fields, "System.Title"), Str(fields, "System.WorkItemType"), Str(fields, "System.State"), $"{repo.BaseUrl}/_workitems/edit/{id}");
            }).ToList();
    }

    public async Task<BuildTrigger?> GetTriggerAsync(BuildReference build, CancellationToken cancellationToken)
    {
        if (await TryGetAsync($"{build.CollectionUrl}/{Uri.EscapeDataString(build.Project)}/_apis/build/builds/{Uri.EscapeDataString(build.BuildId)}?{Api}", cancellationToken) is not { } found)
            return null;
        return new BuildTrigger(Str(found, "reason"), found.TryGetProperty("requestedFor", out var who) ? Str(who, "displayName") : "");
    }

    /// <summary>A version's commit: from the build with that build number in this repo, or a SHA in the version itself.</summary>
    private async Task<(string? Commit, (string Number, string Url)? Build)> ResolveAsync(AzureDevOpsRepo repo, string repoId, string version, CancellationToken cancellationToken)
    {
        if (await TryGetAsync(BuildsUrl(repo, repoId, version), cancellationToken) is { } builds
            && Items(builds).FirstOrDefault() is { ValueKind: JsonValueKind.Object } build && Str(build, "sourceVersion") is { Length: > 0 } commit)
        {
            var url = build.TryGetProperty("_links", out var links) && links.TryGetProperty("web", out var web) ? Str(web, "href") : "";
            return (commit, (Str(build, "buildNumber"), url));
        }
        return (AzureDevOpsRepo.CommitInVersion(version), null);
    }

    private static string BuildsUrl(AzureDevOpsRepo repo, string repoId, string version) =>
        $"{repo.BaseUrl}/_apis/build/builds?repositoryId={repoId}&repositoryType=TfsGit&buildNumber={Uri.EscapeDataString(version)}&$top=1&queryOrder=finishTimeDescending&{Api}";

    private static string CommitsUrl(AzureDevOpsRepo repo, string repoId, string item, string? compare, int top) =>
        $"{repo.BaseUrl}/_apis/git/repositories/{repoId}/commits?searchCriteria.itemVersion.version={item}&searchCriteria.itemVersion.versionType=commit"
        + (compare is null ? "" : $"&searchCriteria.compareVersion.version={compare}&searchCriteria.compareVersion.versionType=commit") + $"&$top={top}&{Api}";

    private static string Rest(string url) => $"az rest --method get --resource {Resource} --url '{url}'";

    /// <summary>Null when it doesn't exist or isn't yours to see: the rest is still worth showing.</summary>
    private async Task<JsonElement?> TryGetAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            return await GetAsync(url, cancellationToken);
        }
        catch (ExplainedException ex) when (ex.InnerException is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden })
        {
            return null;
        }
    }

    private async Task<JsonElement> GetAsync(string url, CancellationToken cancellationToken)
    {
        if (!AzureDevOpsRepo.IsAzureDevOps(url))
            throw new InvalidOperationException("Only Azure DevOps is called with your sign-in.");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(cancellationToken));
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        // Azure DevOps answers a sign-in it doesn't accept with its sign-in page (203 or a redirect) rather than a 401.
        if (response.StatusCode is HttpStatusCode.NonAuthoritativeInformation or HttpStatusCode.Unauthorized || (int)response.StatusCode is >= 300 and < 400)
        {
            await _forgetToken(cancellationToken);
            throw Failed("Azure DevOps didn't accept your Azure sign-in.", HttpStatusCode.Unauthorized, url);
        }
        if (!response.IsSuccessStatusCode)
            throw Failed($"{(int)response.StatusCode} from Azure DevOps: {Message(body)}", response.StatusCode, url);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static ExplainedException Failed(string message, HttpStatusCode status, string url) =>
        new(AzureDevOpsErrors.Explain(message, Rest(url)), new HttpRequestException(message, null, status));

    private static IReadOnlyList<JsonElement> Items(JsonElement list) =>
        list.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];

    /// <summary>Ids come as numbers or text depending on the API.</summary>
    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";

    private static string Message(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (Str(doc.RootElement, "message") is { Length: > 0 } m)
                return m;
        }
        catch (JsonException)
        {
        }
        return body[..Math.Min(200, body.Length)];
    }
}

/// <summary>What Azure DevOps errors mean: sign-in, access, repository and project, and versions with no commit. Pure, so it is unit tested.</summary>
public static class AzureDevOpsErrors
{
    // In order: the more exact first, as Azure DevOps words "doesn't exist" and "no permission" alike.
    private static readonly (Regex Pattern, KnownError Error)[] Rules =
    [
        (new(@"TF401019|Git repository with name or identifier .* does not exist", RegexOptions.IgnoreCase),
            new("Repository not found", "No repository with that name in that project, or you can't see it: check the catalogue's URL (organisation, project and repo; repos get renamed) and that you can open it in the browser.")),
        (new(@"TF200016|VS800075|project .* does not exist", RegexOptions.IgnoreCase),
            new("Project not found", "The project in the catalogue's URL doesn't exist or you can't see it: a renamed project, or the wrong organisation.")),
        (new(@"VS403463|Conditional Access", RegexOptions.IgnoreCase),
            new("Conditional Access", "Your organisation's Conditional Access policy blocked the call (e.g. device or location rules). Try from a compliant device or network.")),
        (new(@"didn't accept your Azure sign-in|TF400813|VS30063|not authorized to access this resource|\b401\b", RegexOptions.IgnoreCase),
            new("Azure DevOps sign-in", "Azure DevOps didn't accept your Entra sign-in, or you have no access: the organisation isn't connected to your tenant, you're signed in to Azure with a different account or tenant from the one you use in the browser, or your sign-in expired (az login again).")),
        (new(@"\b403\b|Forbidden|TF401027|need the Git '.*' permission", RegexOptions.IgnoreCase),
            new("No access in Azure DevOps", "Signed in, but not allowed: you need Basic access (Stakeholder can't read code) and Read on the repository, builds and work items in that project.")),
    ];

    private static readonly IReadOnlyList<string> Checks =
    [
        "You can open the repository in the browser with the account you're signed in to Azure with (az account show names it and the tenant).",
        "The Azure DevOps organisation is connected to that Entra tenant (Organisation settings, Microsoft Entra).",
        "You have Basic access (Stakeholder can't read code) and Read on the repository, builds and work items.",
        "The repository URL in the service catalogue has the current organisation, project and repo names.",
    ];

    public static IReadOnlyList<KnownError> Known(string? text) => [.. Rules.Where(r => r.Pattern.IsMatch(text ?? "")).Select(r => r.Error)];

    public static Explanation Explain(string message, string? command)
    {
        var known = Known(message).FirstOrDefault();
        return new Explanation("azure.devops", known?.Code ?? "Azure DevOps couldn't be read", known?.Meaning ?? message, [.. Checks, $"The message was: {message}"], command);
    }

    public static Explanation VersionNotMatched { get; } = new("azure.devops-version", "Version not matched to a commit",
        "A version is matched to a commit through a build in the repository whose build number is the version, or a commit SHA inside the version (e.g. 1.4.3+a1b2c3d).",
        [
            "The pipeline sets the app's version to its build number.",
            "The repository in the service catalogue is the one that builds this service.",
            "The build still exists: retention removes old ones.",
        ]);
}
