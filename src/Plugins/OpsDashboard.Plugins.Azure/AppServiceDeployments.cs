using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Releases;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// Deployment history of the Function Apps and Web Apps in an environment, from Azure Resource Manager (Reader is enough).
/// Catches deployments of apps that don't report a version to Application Insights, which Azure Functions usually don't.
/// </summary>
public sealed class AppServiceDeployments(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http, ErrorInsightService insights) : IDeploymentHistoryProvider
{
    private const int Parallel = 6;

    public string Provider => ProviderNames.Azure;

    public string SourceName => "App Service deployments";

    public async Task<ProviderResult<IReadOnlyList<AppDeployment>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<AppDeployment>>([], blindSpots);

        var (pages, _, _) = await graph.QueryAsync($"""
            Resources
            | where type =~ 'microsoft.web/sites'
            | where {ResourceGraph.ScopeFilter(reachable)}
            | project id, name, kind
            """, subscriptions, 1000, cancellationToken);
        var sites = ArmHttp.Rows(pages)
            .Select(r => (Id: AzureHealthGraph.Str(r, "id"), Name: AzureHealthGraph.Str(r, "name"),
                Kind: AzureHealthGraph.Str(r, "kind").Contains("functionapp", StringComparison.OrdinalIgnoreCase) ? "Function App" : "Web App"))
            .Where(s => s.Id.Length > 0)
            .ToList();

        var unread = new List<(string Site, string Reason)>();
        using var gate = new SemaphoreSlim(Parallel);
        var perSite = await Task.WhenAll(sites.Select(async site =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var history = await http.GetPagedAsync(DeploymentRules.HistoryUrl(site.Id), ArmHttp.ArmScope, cancellationToken, maxPages: 3);
                return AppDeployment.MarkRedeploys(history.Select(e => DeploymentRules.FromHistory(e, site.Id, site.Name, site.Kind)).OfType<AppDeployment>());
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return []; // an app that has never had a deployment recorded
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                lock (unread)
                    unread.Add((site.Name, ArmHttp.Reason(ex, "needs Reader on the app")));
                return [];
            }
            finally
            {
                gate.Release();
            }
        }));
        blindSpots.AddRange(unread.GroupBy(u => u.Reason).Select(g => new BlindSpot(SourceName,
            $"{string.Join(", ", g.Select(u => u.Site).Order().Take(5))}{(g.Count() > 5 ? $" and {g.Count() - 5} more" : "")}: deployment history", g.Key)));
        return new ProviderResult<IReadOnlyList<AppDeployment>>(perSite.SelectMany(d => d).Where(d => d.At >= since).ToList(), blindSpots)
        {
            Commands = sites.Take(2).Select(s => $"az rest --method get --url \"{DeploymentRules.HistoryUrl(s.Id)}\"").ToList(),
        };
    }

    public async Task<DeploymentFailure> ExplainAsync(AppDeployment deployment, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> log = [];
        string? command = null;
        if (deployment is { ResourceId: { Length: > 0 } site, Id: { Length: > 0 } id })
        {
            var url = $"https://management.azure.com{site}/deployments/{Uri.EscapeDataString(id)}/log?api-version={DeploymentRules.ApiVersion}";
            command = $"az rest --method get --url \"{url}\"";
            try
            {
                log = DeploymentRules.ParseLog(await http.GetPagedAsync(url, ArmHttp.ArmScope, cancellationToken));
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                // No log, or it can't be read: its message still explains what it can.
            }
        }
        var text = string.Join("\n", log.Prepend(deployment.FailureText));
        var why = ErrorInsightRule.Explain(deployment.IsSwap ? "The slot swap" : "The deployment",
            ReleaseErrorRules.With(insights.Diagnose(text), DeploymentRules.Known(text)), deployment.Message);
        return new DeploymentFailure(why with
        {
            WhatToCheck =
            [
                .. why.WhatToCheck,
                "The app's Deployment Center logs in the portal, and for a swap its Activity log, which records the swap's error.",
                .. deployment.IsSwap
                    ? new[] { "The source slot's log stream and Application Insights at the time: the app has to start and answer there first.", "Settings marked as slot settings: they stay behind when the code moves." }
                    : [],
            ],
            Command = command,
        }, log);
    }
}

/// <summary>Reads App Service's deployment history and what its failures mean. Pure, so it is unit tested.</summary>
public static class DeploymentRules
{
    public const string ApiVersion = "2023-12-01";

    public static string HistoryUrl(string siteId) => $"https://management.azure.com{siteId}/deployments?api-version={ApiVersion}";

    /// <summary>One entry of App Service's deployment history; null if it has no time or is still running.</summary>
    public static AppDeployment? FromHistory(JsonElement entry, string siteId, string site, string kind)
    {
        if (!entry.TryGetProperty("properties", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        if (Time(Text(p, "end_time") ?? Text(p, "start_time")) is not { Year: >= 2000 } at)
            return null;
        // Kudu status: 3 failed, 4 succeeded; anything else is still in progress.
        var status = p.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var code) ? code : -1;
        if (status is not (3 or 4))
            return null;
        var message = Text(p, "message");
        var deployment = new AppDeployment(site, kind, at, status == 4)
        {
            Provider = ProviderNames.Azure,
            ResourceId = siteId,
            Id = Text(p, "id") ?? (Text(entry, "name") is { } name ? name[(name.LastIndexOf('/') + 1)..] : null),
            Author = Text(p, "author") is { } a && a != "N/A" ? a : null,
            Deployer = Text(p, "deployer") is { } d && d != "N/A" ? d : null,
            Url = $"https://portal.azure.com/#@/resource{siteId}/vstscd",
            Message = message,
        };

        // Azure DevOps (and other tools) put JSON in the message: the build, commit, branch and slot.
        if (message is null || !message.StartsWith('{'))
            return deployment;
        try
        {
            using var doc = JsonDocument.Parse(message);
            var m = doc.RootElement;
            var swap = string.Equals(Text(m, "type"), "SlotSwap", StringComparison.OrdinalIgnoreCase);
            var build = Text(m, "buildId") is { } buildId && Text(m, "collectionUrl") is { } collection && Text(m, "teamProject") is { } project
                ? new BuildReference(collection.TrimEnd('/'), project, buildId)
                : null;
            return deployment with
            {
                IsSwap = swap,
                Slot = swap ? $"{Text(m, "sourceSlot")} → {Text(m, "targetSlot")}".Trim(' ', '→') : Text(m, "slotName"),
                BuildNumber = Text(m, "buildNumber"),
                Build = build,
                // Anyone who can deploy writes this message, so only a real Azure DevOps address becomes a link.
                BuildUrl = build is not null && AzureDevOpsRepo.IsAzureDevOps(build.CollectionUrl)
                    ? $"{build.CollectionUrl}/{Uri.EscapeDataString(build.Project)}/_build/results?buildId={Uri.EscapeDataString(build.BuildId)}"
                    : null,
                CommitId = Text(m, "commitId"),
                Branch = Text(m, "branch"),
                Message = Text(m, "message"),
            };
        }
        catch (JsonException)
        {
            return deployment;
        }
    }

    /// <summary>
    /// A deployment's log entries as lines, oldest first: "time [error] message". Entry type 2 is an error and 1 a warning.
    /// </summary>
    public static IReadOnlyList<string> ParseLog(IEnumerable<JsonElement> entries) =>
        entries
            .Select(e => e.TryGetProperty("properties", out var p) ? p : e)
            .Select(p => (Time: Time(Text(p, "log_time")), Type: p.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n) ? n : 0,
                Message: (Text(p, "message") ?? "").Trim()))
            .Where(e => e.Message.Length > 0)
            .OrderBy(e => e.Time ?? DateTimeOffset.MinValue)
            .Select(e => $"{e.Time?.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {(e.Type == 2 ? "[error] " : e.Type == 1 ? "[warning] " : "")}{e.Message}".Trim())
            .ToList();

    private static readonly (Regex Pattern, KnownError Error)[] Rules =
    [
        (new(@"didn't respond to HTTP pings|container .* (?:exited|failed)|WEBSITES_PORT", RegexOptions.IgnoreCase),
            new("Container didn't start", "The container didn't answer on its port in time: WEBSITES_PORT not matching the port it listens on, the app crashing on start, or a start slower than WEBSITES_CONTAINER_START_TIME_LIMIT.")),
        (new(@"warm.?up|did not respond|didn't respond|failed to respond|health ?check|applicationInitialization|not healthy|failed to start|did not start", RegexOptions.IgnoreCase),
            new("Warm-up failed", "Before swapping, App Service waits for the source slot to answer HTTP requests (at its warm-up path, or applicationInitialization / WEBSITE_SWAP_WARMUP_PING_PATH if set). It didn't answer successfully in time: the app crashed or hung while starting in that slot, often from a missing slot setting or a dependency it can't reach. The slot's log stream and Application Insights show the start-up error.")),
        (new(@"slot.?setting|sticky|settings? (?:differ|conflict)|configuration .*conflict", RegexOptions.IgnoreCase),
            new("Slot settings", "Slot (sticky) settings stay with their slot, so a swap restarts the app with the target slot's values. A setting marked as a slot setting on one side only, or one the new code needs that exists only in the staging slot, breaks it during or after the swap.")),
        (new(@"\b409\b|Conflict\b|(?:deployment|operation|swap) (?:is )?(?:already )?in progress|another (?:deployment|operation)", RegexOptions.IgnoreCase),
            new("Conflicting operation", "Another deployment, swap, restart or scale operation was already running on the app, so this one was refused. Run it again when that's finished, and avoid pipelines deploying to the same app at once.")),
        (new(@"timed out|timeout", RegexOptions.IgnoreCase),
            new("Timed out", "The deployment or swap didn't finish in time: a large package, a slow start (warm-up can take minutes), or the app stuck restarting. Try again; if it repeats, look at the app's start-up time and its deployment (Kudu) logs.")),
        (new(@"ERROR_FILE_IN_USE|file in use|being used by another process|\blocked\b", RegexOptions.IgnoreCase),
            new("Files in use", "Files the running app had open couldn't be replaced. Run from package (WEBSITE_RUN_FROM_PACKAGE), take the app offline while deploying, or deploy to a slot and swap.")),
        (new(@"ERROR_DESTINATION_NOT_REACHABLE|Ip Forbidden|scm.*(?:403|forbidden|unreachable)|basic auth", RegexOptions.IgnoreCase),
            new("Deployment endpoint unreachable", "The deployment couldn't reach the app's SCM (Kudu) site: an access restriction or private endpoint on it, or basic publishing credentials turned off for a tool that needs them.")),
        (new(@"not enough space|disk (?:is )?full|out of disk|No space left", RegexOptions.IgnoreCase),
            new("Disk full", "The app's storage is full: old logs, deployment backups or temp files. Clean up, or move to a plan with more storage.")),
    ];

    /// <summary>What a failed deployment's or slot swap's message and log say.</summary>
    public static IReadOnlyList<KnownError> Known(string? text) =>
        [.. Rules.Where(r => r.Pattern.IsMatch(text ?? "")).Select(r => r.Error).DistinctBy(k => k.Code)];

    private static string? Text(JsonElement e, string name) => AzureHealthGraph.Str(e, name) is { Length: > 0 } s ? s : null;

    private static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
}
