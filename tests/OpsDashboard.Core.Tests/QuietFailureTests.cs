using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Health;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public class ExpiryRulesTests
{
    private static ExpiringItem Item(double? days, string? problem = null) =>
        new("Key Vault secret", "db-password", "kv-prod", days is { } d ? T0.AddDays(d) : null) { Problem = problem };

    [Theory]
    [InlineData(-2, Severity.Critical)]
    [InlineData(3, Severity.Error)]
    [InlineData(20, Severity.Warning)]
    [InlineData(90, null)]
    public void Grades_by_days_left(int days, Severity? expected) =>
        Assert.Equal(expected, ExpiryRules.SeverityOf(Item(days), T0));

    [Fact]
    public void No_expiry_date_is_fine_but_an_untrusted_certificate_is_not()
    {
        Assert.Null(ExpiryRules.SeverityOf(Item(null), T0));
        Assert.Equal(Severity.Error, ExpiryRules.SeverityOf(Item(200, "certificate isn't valid for api.example.com"), T0));
    }

    [Fact]
    public void Describes_time_left_and_the_finding_escalates_under_one_key()
    {
        Assert.StartsWith("expires in 3 days", ExpiryRules.Describe(Item(3.5), T0));
        Assert.StartsWith("expired 2 days ago", ExpiryRules.Describe(Item(-1.5), T0));
        Assert.Equal(ExpiryRules.Finding(Item(20), Severity.Warning, T0).Key, ExpiryRules.Finding(Item(3), Severity.Error, T0).Key);
    }

    [Fact]
    public void Due_lists_worst_and_soonest_first_by_the_settings_days()
    {
        var options = new HealthSettings { WarnDays = 30, ErrorDays = 7 };
        var due = ExpiryService.Due([Item(20) with { Name = "a" }, Item(90) with { Name = "b" }, Item(-1) with { Name = "c" }, Item(5) with { Name = "d" }, Item(2) with { Name = "e" }], T0, options);

        Assert.Equal(["c", "e", "d", "a"], due.Select(d => d.Item.Name));
    }
}

public class TlsTargetTests
{
    [Theory]
    [InlineData("api.example.com", "api.example.com", 443, "api.example.com")]
    [InlineData("https://api.example.com/health", "api.example.com", 443, "api.example.com")]
    [InlineData("api.example.com:8443", "api.example.com", 8443, "api.example.com:8443")]
    public void Parses_hosts_and_urls(string entry, string host, int port, string display) =>
        Assert.Equal((host, port, display), TlsCertificates.Parse(entry));

    [Theory]
    [InlineData("")]
    [InlineData("http://plain.example.com")]
    [InlineData("not a host")]
    public void Ignores_what_isnt_an_https_host(string entry) =>
        Assert.Null(TlsCertificates.Parse(entry));

    [Fact]
    public void Health_check_hosts_are_added_once_each()
    {
        var targets = TlsCertificates.Targets(["api.example.com"], [("https://API.example.com/health", "prod"), ("https://orders.example.com/health", "prod"), ("http://insecure/health", "dev")]);

        Assert.Equal(["api.example.com", "orders.example.com"], targets.Select(t => t.Display));
        Assert.Equal("prod", targets[1].EnvironmentName);
    }
}

public class MessagingRulesTests
{
    private static MessageEntity Entity(long active = 0, long deadLetter = 0, long size = 0, long maxMb = 1024, string status = "Active") => new()
    {
        Provider = "azure", Namespace = "sb-prod", NamespaceId = "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ServiceBus/namespaces/sb-prod",
        Kind = "Queue", Name = "orders", Active = active, DeadLetter = deadLetter, SizeBytes = size, MaxSizeBytes = maxMb * 1024 * 1024, Status = status,
        EnvironmentName = "prod", MaxDeliveryCount = 3, LockDuration = TimeSpan.FromSeconds(30),
    };

    private static List<MessageSample> History(params (long Active, long DeadLetter)[] samples) =>
        samples.Select((s, i) => new MessageSample(T0.AddMinutes(-15 * (samples.Length - i)), s.Active, s.DeadLetter)).ToList();

    [Fact]
    public void Healthy_queue_has_no_problems() =>
        Assert.Empty(MessagingRules.Evaluate(Entity(active: 12), History((8, 0), (15, 0)), new MessagingThresholds()));

    [Fact]
    public void Dead_letters_are_flagged_with_how_many_are_new()
    {
        var problem = Assert.Single(MessagingRules.Evaluate(Entity(deadLetter: 30), History((0, 10)), new MessagingThresholds()));

        Assert.Equal((Severity.Warning, "dead-letter"), (problem.Severity, problem.Kind));
        Assert.StartsWith("20 new since the last check", problem.Detail);
    }

    [Fact]
    public void A_burst_of_new_dead_letters_is_an_error() =>
        Assert.Equal(Severity.Error, MessagingRules.Evaluate(Entity(deadLetter: 70), History((0, 10)), new MessagingThresholds()).Single().Severity);

    [Fact]
    public void Backlog_must_grow_for_several_checks_in_a_row()
    {
        var thresholds = new MessagingThresholds { BacklogThreshold = 1000, GrowingChecks = 3 };

        Assert.Contains(MessagingRules.Evaluate(Entity(active: 4000), History((1500, 0), (2500, 0)), thresholds), p => p.Kind == "backlog");
        Assert.DoesNotContain(MessagingRules.Evaluate(Entity(active: 4000), History((5000, 0), (2500, 0)), thresholds), p => p.Kind == "backlog");
        Assert.DoesNotContain(MessagingRules.Evaluate(Entity(active: 4000), History((2500, 0)), thresholds), p => p.Kind == "backlog");
    }

    [Fact]
    public void Nearly_full_queues_and_disabled_entities_are_flagged()
    {
        var problems = MessagingRules.Evaluate(Entity(size: 900L * 1024 * 1024, status: "SendDisabled"), [], new MessagingThresholds());

        Assert.Contains(problems, p => p is { Kind: "size", Severity: Severity.Error });
        Assert.Contains(problems, p => p.Kind == "status");
    }

    [Fact]
    public void Dead_letters_are_explained_from_the_settings_and_history()
    {
        var entity = Entity(deadLetter: 25);
        var history = History((0, 10));
        var problem = MessagingRules.Evaluate(entity, history, new MessagingThresholds()).Single();

        var causes = MessagingRules.Causes(entity, problem, history, T0);

        Assert.Contains("only 3", causes.First(c => c.Code == "Max delivery count").Meaning);
        Assert.Contains("30 s", causes.First(c => c.Code == "Lock lost").Meaning);
        Assert.Contains(causes, c => c.Code == "Not expiry");
        Assert.Contains("15", causes.First(c => c.Code == "Happening now").Meaning);
    }

    [Fact]
    public void A_backlog_nobody_has_touched_for_hours_points_at_the_consumer_being_down()
    {
        var entity = Entity(active: 5000) with { LastAccessed = T0.AddHours(-6) };
        var codes = MessagingRules.Causes(entity, new MessagingProblem(Severity.Warning, "backlog", "x"), [], T0).Select(c => c.Code).ToList();

        Assert.Contains("No consumer", codes);
        Assert.DoesNotContain("Consumer too slow", codes);
    }

    [Fact]
    public void Findings_link_back_to_the_page_and_carry_the_command()
    {
        var entity = Entity(deadLetter: 5) with { Command = "az servicebus queue show" };
        var finding = MessagingRules.Finding(entity, MessagingRules.Evaluate(entity, [], new MessagingThresholds()).Single());

        Assert.Equal($"messaging|{entity.Key}|dead-letter", finding.Key);
        Assert.Contains(finding.Evidence, e => e.Url == "messaging?env=prod&q=orders");
        Assert.Contains(finding.Evidence, e => e.Command == "az servicebus queue show");
    }
}

public class BackgroundJobRulesTests
{
    private static JobHealth Job(params (double HoursAgo, string Status)[] runs) =>
        BackgroundJobRules.Group(runs.Select(r => new JobRun("Data Factory", "adf-prod", "LoadOrders", r.Status, T0.AddHours(-r.HoursAgo), "prod") { Message = r.Status == "Failed" ? "Timeout" : null })).Single();

    [Fact]
    public void Latest_run_failing_is_an_error_with_the_streak()
    {
        var problem = BackgroundJobRules.Judge(Job((1, "Failed"), (2, "Failed"), (3, "Succeeded")), T0)!;

        Assert.Equal(Severity.Error, problem.Severity);
        Assert.StartsWith("The last 2 runs failed.", problem.Detail);
    }

    [Fact]
    public void Flaky_jobs_warn_even_when_the_latest_succeeded() =>
        Assert.Equal(Severity.Warning, BackgroundJobRules.Judge(Job((1, "Succeeded"), (2, "Failed"), (3, "Failed"), (4, "Failed"), (5, "Succeeded")), T0)!.Severity);

    [Fact]
    public void A_job_that_ran_hourly_and_went_quiet_has_stopped()
    {
        var stopped = BackgroundJobRules.Judge(Job((5, "Succeeded"), (6, "Succeeded"), (7, "Succeeded"), (8, "Succeeded")), T0)!;

        Assert.Equal("stopped", stopped.Kind);
        Assert.Null(BackgroundJobRules.Judge(Job((0.5, "Succeeded"), (1.5, "Succeeded"), (2.5, "Succeeded"), (3.5, "Succeeded")), T0));
    }

    [Theory]
    [InlineData("Failed", true)]
    [InlineData("TimedOut", true)]
    [InlineData("Cancelled", false)]
    [InlineData("Succeeded", false)]
    public void Only_real_failures_count(string status, bool failed) =>
        Assert.Equal(failed, new JobRun("k", "r", "n", status, T0, "prod").Failed);
}

public class AlertRulesTests
{
    private static CloudAlert Alert(double hoursAgo, string condition = "Fired", string state = "New", Severity severity = Severity.Warning, string target = "/t/a", string rule = "/rules/r1") =>
        new("azure", Guid.NewGuid().ToString(), "API timeout", severity, "Sev3", "Log Alerts V2", condition, state, T0.AddHours(-hoursAgo))
        {
            TargetId = target, Rule = rule, EnvironmentName = "prod",
        };

    [Theory]
    [InlineData("Fired", "New", true)]
    [InlineData("Fired", "Acknowledged", true)]
    [InlineData("Fired", "Closed", false)]
    [InlineData("Resolved", "New", false)]
    public void Still_firing_means_fired_and_not_closed(string condition, string state, bool expected) =>
        Assert.Equal(expected, Alert(0, condition, state).IsFiring);

    [Fact]
    public void Repeat_firings_of_a_rule_on_a_target_are_one_group_still_firing_first()
    {
        var groups = AlertRules.Group([Alert(5, "Resolved"), Alert(1), Alert(3, "Resolved"), Alert(2, "Resolved", severity: Severity.Critical, target: "/t/b")]);

        Assert.Equal(2, groups.Count);
        Assert.Equal((3, true), (groups[0].Count, groups[0].StillFiring));
        Assert.Equal(T0.AddHours(-5), groups[0].First);
        Assert.StartsWith("Fired 3 times between", AlertRules.Describe(groups[0]));
        Assert.EndsWith("still firing", AlertRules.Describe(groups[0]));
    }

    [Fact]
    public void Groups_by_name_when_there_is_no_rule_id() =>
        Assert.Single(AlertRules.Group([Alert(0, rule: ""), Alert(1, rule: "")]));

    [Fact]
    public void A_firing_group_is_one_finding_at_the_worst_firing_severity()
    {
        var group = AlertRules.Group([Alert(1, severity: Severity.Error), Alert(2, "Resolved", severity: Severity.Critical)]).Single();
        var finding = AlertRules.Finding(group);

        Assert.Equal(Severity.Error, finding.Severity);
        Assert.Equal($"alert|{group.Key}", finding.Key);
        Assert.Equal("prod", finding.EnvironmentName);
    }
}

public class HttpHealthCheckRulesTests
{
    private static HealthCheckResult Result(HealthState state, int minutes = 0) =>
        new("orders", "prod", "https://orders.example.com/health", state, T0.AddMinutes(minutes)) { Detail = state == HealthState.Healthy ? null : "503" };

    [Theory]
    [InlineData(200, "Healthy", HealthState.Healthy)]
    [InlineData(200, "Degraded", HealthState.Degraded)]
    [InlineData(302, "", HealthState.Degraded)]
    [InlineData(503, "Unhealthy", HealthState.Unhealthy)]
    [InlineData(404, "", HealthState.Unhealthy)]
    public void Judges_responses(int status, string body, HealthState expected) =>
        Assert.Equal(expected, HealthCheckRules.Judge(status, body).State);

    [Fact]
    public void Failures_build_a_streak_a_recovery_clears_it_and_the_second_failure_is_a_finding()
    {
        var first = HealthCheckRules.WithStreak(Result(HealthState.Unhealthy), null, networkDown: false);
        var second = HealthCheckRules.WithStreak(Result(HealthState.Unhealthy, 5), first, networkDown: false);
        var recovered = HealthCheckRules.WithStreak(Result(HealthState.Healthy, 10), second, networkDown: false);

        Assert.Equal((1, T0), (first.Streak, first.FailingSince));
        Assert.Equal((2, T0), (second.Streak, second.FailingSince));
        Assert.Null(HealthCheckRules.Finding(first));
        Assert.Equal(Severity.Error, HealthCheckRules.Finding(second)!.Severity);
        Assert.Equal((0, (DateTimeOffset?)null), (recovered.Streak, recovered.FailingSince));
    }

    [Fact]
    public void When_this_machine_reaches_nothing_the_streaks_stand_still()
    {
        var results = new[] { Result(HealthState.Unreachable), Result(HealthState.Unreachable) with { Url = "https://b" } };
        var previous = Result(HealthState.Unhealthy) with { Streak = 1, FailingSince = T0 };

        Assert.True(HealthCheckRules.AllUnreachable(results));
        Assert.False(HealthCheckRules.AllUnreachable([results[0]]));
        Assert.Equal(1, HealthCheckRules.WithStreak(results[0], previous, networkDown: true).Streak);
    }

    [Fact]
    public void Degraded_is_a_warning()
    {
        var degraded = Result(HealthState.Degraded) with { Streak = 2, FailingSince = T0 };

        Assert.Equal(Severity.Warning, HealthCheckRules.Finding(degraded)!.Severity);
    }

    [Fact]
    public void Typed_targets_need_a_known_environment_and_an_http_url_without_credentials()
    {
        var (targets, errors) = HealthCheckRules.ParseTargets(
            "prod | https://orders.example.com/health\nPROD | https://orders.example.com/health\nqa | https://x\ndev | ftp://x\ndev | https://user:pw@x/health\nnonsense", ["prod", "dev"]);

        var target = Assert.Single(targets);
        Assert.Equal(("prod", "https://orders.example.com/health"), (target.EnvironmentName, target.Url));
        Assert.Equal(4, errors.Count);
        Assert.Contains(errors, e => e.Contains("credentials"));
    }
}

public sealed class HttpHealthCheckServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Nothing_reachable_is_this_machines_network_and_does_not_count_against_services()
    {
        var settings = new SettingsService(new SettingsStore(_db));
        var catalog = new ServiceCatalogService(settings);
        // Port 9 (discard) on this machine: refused at once, no network needed.
        catalog.Save(new ServiceInfo { Name = "orders", HealthChecks = [new("prod", "http://127.0.0.1:9/health"), new("dev", "http://127.0.0.1:9/ready")] });
        catalog.Save(new ServiceInfo { Name = "noise", Hidden = true, HealthChecks = [new("prod", "http://127.0.0.1:9/hidden")] });
        var checks = new HttpHealthCheckService(catalog, new DocumentStore(_db), TimeProvider.System);
        var task = new HttpHealthCheck(checks);

        var result = await task.RunAsync(new MonitorContext([Env("prod"), Env("dev")], T0), CancellationToken.None);
        var again = await checks.CheckAsync(null, CancellationToken.None);

        Assert.Empty(result.Findings);
        Assert.Contains("VPN", Assert.Single(result.BlindSpots).Reason);
        Assert.Equal(2, again.Count);
        Assert.All(again, r => Assert.Equal((HealthState.Unreachable, 0), (r.State, r.Streak)));
        Assert.Equal(2, checks.Latest().Count);
    }
}

public class ProviderFanOutTests
{
    private sealed class FakeAlerts(Func<IReadOnlyList<CloudScope>, IReadOnlyList<CloudAlert>> list) : IAlertProvider
    {
        public string Provider => "fake";

        public string SourceName => "Fake alerts";

        public Task<ProviderResult<IReadOnlyList<CloudAlert>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<CloudAlert>>(list(scopes), []) { Commands = ["fake alerts list"] });
    }

    private static CloudAlert Alert(string id, string condition = "Fired") => new("fake", id, "CPU high", Severity.Error, "Sev1", "Platform", condition, "New", T0) { TargetId = "/vm" };

    private static Task<Gathered<CloudAlert>> Gather(IReadOnlyList<EnvironmentDefinition> environments, params IAlertProvider[] providers) =>
        ProviderFanOut.ListAsync(environments, providers, p => p.Provider, p => p.SourceName, "monitoring alerts",
            (p, scopes, ct) => p.ListAsync(scopes, T0, ct), (a, env) => a with { EnvironmentName = env.Name }, new ExplanationEngine([]), CancellationToken.None);

    [Fact]
    public async Task Items_are_tagged_with_their_environment_and_commands_kept_once()
    {
        var result = await Gather([Env("prod", Scope("s1")), Env("dev", Scope("s2"))], new FakeAlerts(scopes => [Alert(scopes[0].Id)]));

        Assert.Equal(["prod", "dev"], result.Items.Select(a => a.EnvironmentName));
        Assert.Equal(["fake alerts list"], result.Commands);
        Assert.Empty(result.BlindSpots);
    }

    [Fact]
    public async Task An_environment_no_provider_reads_and_a_provider_that_fails_are_blind_spots_not_failures()
    {
        var result = await Gather(
            [Env("prod", Scope("s1")), Env("onprem", Scope("x", provider: "other")), Env("broken", Scope("boom"))],
            new FakeAlerts(scopes => scopes[0].Id == "boom" ? throw new InvalidOperationException("nope") : [Alert("a")]));

        Assert.Single(result.Items);
        Assert.Equal(2, result.BlindSpots.Count);
        Assert.Contains(result.BlindSpots, b => b.What == "onprem");
        Assert.Contains(result.BlindSpots, b => b.What == "monitoring alerts in broken" && b.Explanation is not null);
    }

    [Fact]
    public async Task The_alert_check_raises_only_rules_still_firing()
    {
        var db = LocalDatabase.InMemory();
        try
        {
            var settings = new SettingsService(new SettingsStore(db));
            var service = new AlertService([new FakeAlerts(_ => [Alert("1"), Alert("2", "Resolved") with { TargetId = "/other" }])], settings, new ExplanationEngine([]), new ManualTime(T0));
            var check = new AlertCheck(service);

            var result = await check.RunAsync(new MonitorContext([Env("prod", Scope("s1")), Env("onprem")], T0), CancellationToken.None);

            Assert.Equal("Alert firing: CPU high on vm", Assert.Single(result.Findings).Title);
            Assert.Empty(result.BlindSpots); // the environment no provider reads isn't checked, so it isn't a lasting blind spot
        }
        finally
        {
            db.Dispose();
        }
    }
}

public sealed class MessagingServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();

    public void Dispose() => _db.Dispose();

    private sealed class FakeQueues(Func<long> active) : IMessagingProvider
    {
        public string Provider => "fake";

        public string SourceName => "Fake queues";

        public Task<ProviderResult<IReadOnlyList<MessageEntity>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<MessageEntity>>(
                [new MessageEntity { Provider = "fake", Namespace = "ns", NamespaceId = "/ns", Kind = "Queue", Name = "orders", Active = active() }], []));
    }

    [Fact]
    public async Task The_check_records_history_and_a_backlog_that_keeps_growing_becomes_a_finding()
    {
        var active = 500L;
        var settings = new SettingsService(new SettingsStore(_db));
        var service = new MessagingService([new FakeQueues(() => active)], new DocumentStore(_db), settings, new ExplanationEngine([]));
        var check = new MessagingCheck(service);
        var context = new MonitorContext([Env("prod", Scope("s1"))], T0);

        Assert.Empty((await check.RunAsync(context, CancellationToken.None)).Findings);
        active = 1500;
        Assert.Empty((await check.RunAsync(context, CancellationToken.None)).Findings);
        active = 2500;
        var finding = Assert.Single((await check.RunAsync(context, CancellationToken.None)).Findings);

        Assert.Contains("backlog growing (500 → 1,500 → 2,500)", finding.Title);
        Assert.Equal("prod", finding.EnvironmentName);
        var entity = (await service.GetAsync([Env("prod", Scope("s1"))], CancellationToken.None)).Items.Single();
        Assert.Equal(3, service.History(entity).Count);
        // The page judges against the history before the sample the check just took, so it agrees with the check.
        Assert.Contains(service.Evaluate(entity), p => p.Kind == "backlog");
    }
}

public class HealthDigestTests
{
    [Fact]
    public void Jobs_section_counts_failures_in_the_period_and_flags_those_still_failing()
    {
        JobRun Run(string name, double hoursAgo, string status) => new("Logic App", "la", name, status, T0.AddHours(-hoursAgo), "prod");
        var section = JobsDigest.Section([Run("a", 1, "Failed"), Run("a", 2, "Succeeded"), Run("b", 1, "Succeeded"), Run("b", 3, "Failed"), Run("c", 30, "Failed")], T0.AddDays(-1));

        Assert.Equal("4 runs of 2 jobs, 2 with failures", section.Summary);
        Assert.True(section.NeedsAttention);
        Assert.Equal(["a", "b"], section.Items.Select(i => i.Title.Split(' ')[0]));
        Assert.Contains("recovered", section.Items[1].Detail);
    }

    [Fact]
    public void Alerts_section_includes_resolved_firings_but_only_firing_ones_need_attention()
    {
        CloudAlert Alert(string target, string condition, Severity severity) =>
            new("azure", Guid.NewGuid().ToString(), "Disk full", severity, "Sev1", "Platform", condition, "New", T0.AddHours(-2)) { TargetId = target, EnvironmentName = "prod" };

        var quiet = AlertsDigest.Section([Alert("/a", "Resolved", Severity.Critical)], T0.AddDays(-1));
        var loud = AlertsDigest.Section([Alert("/a", "Resolved", Severity.Critical), Alert("/b", "Fired", Severity.Error)], T0.AddDays(-1));

        Assert.False(quiet.NeedsAttention);
        Assert.Equal(Severity.Info, quiet.Items.Single().Severity);
        Assert.True(loud.NeedsAttention);
        Assert.Equal("2 alert rules fired, 1 still firing", loud.Summary);
    }

    [Fact]
    public void Expiry_section_says_when_nothing_is_due()
    {
        Assert.Equal("Nothing expires in the next 30 days", ExpiryDigest.Section([], T0, 30).Summary);
        var item = new ExpiringItem("TLS certificate", "api", "api.example.com", T0.AddDays(-1));
        Assert.True(ExpiryDigest.Section([(item, Severity.Critical)], T0, 30).NeedsAttention);
    }
}
