using System.Net;
using System.Text.Json;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Releases;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Plugins.Azure.Tests;

public class AzureDevOpsTests
{
    [Theory]
    [InlineData("https://dev.azure.com/contoso/Shop/_git/payments-api", "contoso", "Shop", "payments-api")]
    [InlineData("https://contoso@dev.azure.com/contoso/My%20Project/_git/payments-api?path=/src", "contoso", "My Project", "payments-api")]
    [InlineData("https://contoso.visualstudio.com/Shop/_git/payments-api", "contoso", "Shop", "payments-api")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/Shop/_git/payments-api", "contoso", "Shop", "payments-api")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/Shop/payments-api", "contoso", "Shop", "payments-api")]
    public void Parses_azure_repos_urls(string url, string org, string project, string repo) =>
        Assert.Equal(new AzureDevOpsRepo(org, project, repo), AzureDevOpsRepo.TryParse(url));

    [Theory]
    [InlineData("https://github.com/contoso/payments-api")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_other_urls(string? url) => Assert.Null(AzureDevOpsRepo.TryParse(url));

    [Theory]
    [InlineData("1.4.3+a1b2c3d", "a1b2c3d")]
    [InlineData("20261029.3-9f8e7d6c5b4a", "9f8e7d6c5b4a")]
    [InlineData("1.4.3", null)]
    [InlineData("20261029.3", null)]
    public void Finds_a_commit_sha_in_a_version(string version, string? expected) => Assert.Equal(expected, AzureDevOpsRepo.CommitInVersion(version));

    [Fact]
    public void Reads_merged_pull_requests_from_commit_messages()
    {
        Assert.Equal((123, "Fix checkout timeout"), AzureDevOpsRepo.MergedPullRequest("Merged PR 123: Fix checkout timeout"));
        Assert.Null(AzureDevOpsRepo.MergedPullRequest("Tidy up logging"));
    }

    [Theory]
    [InlineData("https://dev.azure.com/org", true)]
    [InlineData("https://org.visualstudio.com", true)]
    [InlineData("http://dev.azure.com/org", false)]
    [InlineData("https://dev.azure.com.evil.example/org", false)]
    [InlineData("https://evil.example/dev.azure.com", false)]
    [InlineData("https://evilvisualstudio.com", false)]
    [InlineData("https://dev.azure.com@evil.example/", false)]
    [InlineData("https://dev.azure.com:8443/org", false)]
    [InlineData(null, false)]
    public void Only_azure_devops_itself_is_ever_sent_the_sign_in(string? url, bool ok) => Assert.Equal(ok, AzureDevOpsRepo.IsAzureDevOps(url));

    private const string Repo = "https://dev.azure.com/contoso/Shop/_git/api";
    private const string New = "aaaaaaa1";
    private const string Old = "bbbbbbb2";

    private sealed class Handler(Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal((HttpMethod.Get, "token"), (request.Method, request.Headers.Authorization?.Parameter));
            var url = request.RequestUri!.ToString();
            lock (Urls)
                Urls.Add(url);
            var (status, body) = answer(url);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static AzureDevOps Client(Handler handler, Action? forgotten = null) => new(_ => Task.FromResult("token"), _ =>
    {
        forgotten?.Invoke();
        return Task.CompletedTask;
    }, handler);

    /// <summary>A repo where build "2" is the new commit and "1" the old one; <paramref name="commits"/> answers comparisons as (item, compare).</summary>
    private static Handler Server(Func<string, string?, string[]> commits) => new(url =>
    {
        string? Param(string name) => url.Split('?', '&').FirstOrDefault(p => p.StartsWith(name + "="))?[(name.Length + 1)..];
        if (url.Contains("/build/builds"))
            return (HttpStatusCode.OK, Param("buildNumber") switch
            {
                "2" => """{"value":[{"buildNumber":"2","sourceVersion":"NEW","_links":{"web":{"href":"https://dev.azure.com/b/2"}}}]}""".Replace("NEW", New),
                "1" => """{"value":[{"buildNumber":"1","sourceVersion":"OLD"}]}""".Replace("OLD", Old),
                _ => """{"value":[]}""",
            });
        if (url.Contains("/commits?"))
            return (HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                value = commits(Param("searchCriteria.itemVersion.version")!, Param("searchCriteria.compareVersion.version"))
                    .Select(c => new { commitId = c, comment = "Merged PR 7: Faster checkout\nbody", author = new { name = "A", date = "2026-11-01T09:00:00Z" } }),
            }));
        if (url.Contains("/pullRequests/7/workitems"))
            return (HttpStatusCode.OK, """{"value":[{"id":"42"}]}""");
        if (url.Contains("/wit/workitems"))
            return (HttpStatusCode.OK, """{"value":[{"id":42,"fields":{"System.Title":"Slow","System.WorkItemType":"Bug","System.State":"Done"}},null]}""");
        return (HttpStatusCode.OK, """{"id":"repo-id"}""");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lists_what_went_in_whichever_way_round_the_comparison_answers(bool itemSideIsReturned)
    {
        var server = Server((item, compare) => (itemSideIsReturned ? item : compare) == New ? [New, "ccccccc3"] : []);

        var changes = await Client(server).GetChangesAsync(Repo, "2", "1", TestContext.Current.CancellationToken);

        Assert.Equal((New, Old, "2", false), (changes.Commit, changes.PreviousCommit, changes.BuildNumber, changes.Removed));
        Assert.Equal([New, "ccccccc3"], changes.Commits.Select(c => c.Id));
        Assert.Equal((7, "Faster checkout"), (Assert.Single(changes.PullRequests).Id, changes.PullRequests[0].Title));
        Assert.Equal((42, "Bug", "Done"), (Assert.Single(changes.WorkItems).Id, changes.WorkItems[0].Type, changes.WorkItems[0].State));
        Assert.Equal($"https://dev.azure.com/contoso/Shop/_git/api/branchCompare?baseVersion=GC{Old}&targetVersion=GC{New}", changes.CompareUrl);
        Assert.All(changes.Commands, c => Assert.StartsWith("az rest --method get", c));
    }

    [Fact]
    public async Task A_rollback_lists_the_commits_taken_out()
    {
        var changes = await Client(Server((item, _) => item == Old ? [Old] : [])).GetChangesAsync(Repo, "2", "1", TestContext.Current.CancellationToken);

        Assert.True(changes.Removed);
        Assert.Equal(Old, Assert.Single(changes.Commits).Id);
    }

    [Fact]
    public async Task Versions_that_match_nothing_say_so()
    {
        var none = await Client(Server((_, _) => [New])).GetChangesAsync(Repo, "9.9", "1", TestContext.Current.CancellationToken);
        var noPrevious = await Client(Server((_, compare) => compare is null ? [New] : throw new InvalidOperationException())).GetChangesAsync(Repo, "2", "9.9", TestContext.Current.CancellationToken);

        Assert.Null(none.Commit);
        Assert.Equal(AzureDevOpsErrors.VersionNotMatched, Assert.Single(none.Notes).Why);
        Assert.Contains("latest 20", Assert.Single(noPrevious.Notes).Text);
        Assert.Single(noPrevious.Commits);
    }

    [Fact]
    public async Task A_sign_in_page_is_a_refused_sign_in_and_the_token_is_forgotten()
    {
        var forgotten = false;
        var client = Client(new Handler(_ => (HttpStatusCode.Found, "<html>")), () => forgotten = true);

        var ex = await Assert.ThrowsAsync<ExplainedException>(() => client.GetChangesAsync(Repo, "2", "1", TestContext.Current.CancellationToken));

        Assert.True(forgotten);
        Assert.Equal("Azure DevOps sign-in", ex.Explanation.Summary);
    }

    [Fact]
    public async Task What_started_a_build_is_read_but_never_from_another_host()
    {
        var handler = new Handler(_ => (HttpStatusCode.OK, """{"reason":"schedule","requestedFor":{"displayName":"Jo"}}"""));

        Assert.Equal(new BuildTrigger("schedule", "Jo"), await Client(handler).GetTriggerAsync(new("https://dev.azure.com/org", "p", "1"), TestContext.Current.CancellationToken));
        handler.Urls.Clear();
        var elsewhere = new BuildReference("https://evil.example/org", "p", "1");
        Assert.False(Client(handler).Reads(elsewhere));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).GetTriggerAsync(elsewhere, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Urls);
    }

    [Theory]
    [InlineData("404 from Azure DevOps: TF401019: The Git repository with name or identifier payments does not exist or you do not have permissions for the operation you are attempting.", "Repository not found")]
    [InlineData("Azure DevOps didn't accept your Azure sign-in.", "Azure DevOps sign-in")]
    [InlineData("403 from Azure DevOps: Forbidden", "No access in Azure DevOps")]
    public void Errors_say_what_to_fix(string message, string expected) => Assert.Equal(expected, AzureDevOpsErrors.Explain(message, null).Summary);

    [Fact]
    public void Repository_not_found_is_not_mistaken_for_a_sign_in_problem() =>
        Assert.DoesNotContain("Azure DevOps sign-in", AzureDevOpsErrors.Known("404: TF401019: The Git repository with name or identifier x does not exist or you do not have permissions").Select(k => k.Code));
}

public class AppDeploymentTests
{
    private const string Site = "/subscriptions/s/resourceGroups/g/providers/Microsoft.Web/sites/emailer-func";

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static AppDeployment? Read(string json, string site = "orders-func") => DeploymentRules.FromHistory(Json(json), Site, site, "Function App");

    [Fact]
    public void Reads_a_finished_deployment_with_who_and_how()
    {
        var d = Read("""
            {"properties":{"status":4,"author":"Jo Bloggs","deployer":"OneDeploy","message":"{\"type\":\"deployment\",\"message\":\"Build 2026.11.3\"}",
                           "start_time":"2026-10-30T10:00:00Z","end_time":"2026-10-30T10:02:00Z","active":true}}
            """)!;

        Assert.Equal(("orders-func deployed", new DateTimeOffset(2026, 10, 30, 10, 2, 0, TimeSpan.Zero)), (d.Title, d.At));
        Assert.Equal("via OneDeploy · recorded as Jo Bloggs · Build 2026.11.3", d.Detail);
    }

    private static AppDeployment FromPipeline(string type, string commit, string time, string slotJson, string collection = "https://dev.azure.com/org/")
    {
        var message = $$"""{"type":"{{type}}","commitId":"{{commit}}","buildId":"860090","buildNumber":"20261030.1","collectionUrl":"{{collection}}","teamProject":"proj","branch":"main",{{slotJson}}}""";
        return Read(JsonSerializer.Serialize(new { properties = new { status = 4, author = "Pipeline Identity", deployer = "VSTS", end_time = time, message } }), "emailer-func")!;
    }

    [Fact]
    public void Pipeline_deployments_show_build_commit_and_slot_and_spot_redeploys()
    {
        const string slots = "\"sourceSlot\":\"slot1\",\"targetSlot\":\"production\"";
        var marked = AppDeployment.MarkRedeploys([FromPipeline("SlotSwap", "f8774954627d", "2026-10-30T17:06:49Z", slots), FromPipeline("SlotSwap", "f8774954627d", "2026-08-07T15:20:37Z", slots)]);

        var latest = marked[^1];
        Assert.Equal("emailer-func: slot1 → production swapped in", latest.Title);
        Assert.Equal("https://dev.azure.com/org/proj/_build/results?buildId=860090", latest.BuildUrl);
        Assert.StartsWith("redeploy of the same commit (no code change) · build 20261030.1 · commit f877495 (main) · via VSTS · recorded as Pipeline Identity", latest.Detail);
        Assert.False(marked[0].SameCodeAsBefore);
    }

    [Fact]
    public void A_link_to_anywhere_but_azure_devops_is_not_kept() =>
        Assert.Null(FromPipeline("deployment", "abc1234def", "2026-10-30T17:04:56Z", "\"slotName\":\"slot1\"", "https://evil.example/").BuildUrl);

    [Fact]
    public void What_started_the_build_replaces_the_recorded_author()
    {
        var d = FromPipeline("deployment", "abc1234def", "2026-10-30T17:04:56Z", "\"slotName\":\"slot1\"") with { StartedBy = new BuildTrigger("manual", "Jo Bloggs").Describe() };

        Assert.Equal("emailer-func deployed to slot1", d.Title);
        Assert.StartsWith("started manually by Jo Bloggs · build 20261030.1", d.Detail);
        Assert.DoesNotContain("Pipeline Identity", d.Detail);
    }

    [Fact]
    public void Failed_deployments_are_kept_and_running_ones_skipped()
    {
        Assert.Equal("orders-func deployment failed", Read("""{"properties":{"status":3,"start_time":"2026-10-30T10:00:00Z"}}""")!.Title);
        Assert.Null(Read("""{"properties":{"status":2,"start_time":"2026-10-30T10:00:00Z"}}"""));
    }

    [Fact]
    public void A_failed_slot_swap_keeps_its_id_and_reads_as_a_warm_up_failure()
    {
        var d = Read("""
            { "name": "orders-api/abc123", "properties": { "status": 3, "end_time": "2026-10-30T10:00:00Z",
              "message": "{\"type\":\"SlotSwap\",\"sourceSlot\":\"staging\",\"targetSlot\":\"production\",\"message\":\"Cannot swap slots: the site did not respond to the warm-up request (timed out after 90 seconds).\"}" } }
            """)!;

        Assert.Equal((false, true, "abc123"), (d.Succeeded, d.IsSwap, d.Id));
        var known = DeploymentRules.Known(d.FailureText).Select(k => k.Code).ToList();
        Assert.Contains("Warm-up failed", known);
        Assert.Contains("Timed out", known);
    }

    [Theory]
    [InlineData("409 Conflict: There is a deployment in progress.", "Conflicting operation")]
    [InlineData("The swap failed because slot settings differ between the slots.", "Slot settings")]
    public void Other_failures_are_recognised(string text, string code) => Assert.Contains(code, DeploymentRules.Known(text).Select(k => k.Code));

    [Fact]
    public void A_deployment_log_reads_oldest_first_with_errors_marked()
    {
        var log = Json("""
            [ { "properties": { "log_time": "2026-10-30T10:00:05Z", "message": "Swap failed", "type": 2 } },
              { "properties": { "log_time": "2026-10-30T10:00:01Z", "message": "Starting swap", "type": 0 } },
              { "properties": { "log_time": "2026-10-30T10:00:03Z", "message": "", "type": 0 } } ]
            """);

        Assert.Equal(["10:00:01 Starting swap", "10:00:05 [error] Swap failed"], DeploymentRules.ParseLog(log.EnumerateArray()));
    }
}

public class ReleaseQueryTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private static LogRow Row(params (string Column, object? Value)[] values) => new(values.ToDictionary(v => v.Column, v => v.Value));

    [Fact]
    public void Queries_compare_the_two_versions_and_quote_their_names()
    {
        var window = new ReleaseWindow("o'brien", "2'", "1", At, At.AddMinutes(30));

        foreach (var query in new[] { AppInsightsTelemetry.ReleaseHealthQuery(window), AppInsightsTelemetry.ReleaseExceptionsQuery(window), AppInsightsTelemetry.ReleaseDependenciesQuery(window) })
        {
            Assert.Contains(AppInsightsTelemetry.Quote("o'brien"), query);
            Assert.Contains(AppInsightsTelemetry.Quote("2'"), query);
            Assert.DoesNotContain("'2''", query);
            Assert.Contains("itemCount", query);
        }
    }

    [Fact]
    public void Rows_read_into_the_comparison()
    {
        Assert.Equal(new PhaseRow(true, 10, 2, 99.5), AppInsightsTelemetry.ToPhase(Row(("phase", "after"), ("requests", 10L), ("failures", 2L), ("p95", 99.5))));
        var call = AppInsightsTelemetry.ToDependencyRow(Row(("target", "db"), ("phase", "before"), ("total", 5L), ("failed", 1L), ("depType", "SQL"), ("codes", "208,40613")));
        Assert.Equal(("db", false, 5L, "SQL"), (call.Target, call.After, call.Total, call.Type));
        Assert.Equal(["208", "40613"], call.Codes);
        var version = AppInsightsTelemetry.ToVersion(Row(("cloud_RoleName", "api"), ("application_Version", "2"), ("firstSeen", At), ("lastSeen", At.AddHours(1)), ("requests", 9L), ("recent", 3L)));
        Assert.Equal(new VersionObservation("api", "2", At, At.AddHours(1), 9, 3), version);
    }
}
