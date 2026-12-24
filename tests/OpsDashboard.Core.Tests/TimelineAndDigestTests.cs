using System.Text.Json;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Digest;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Planning;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public sealed class BlindSpotHistoryTests
{
    private static CheckRun Run(DateTimeOffset at, bool succeeded = true, params BlindSpot[] spots) =>
        new("check", "My check", at, TimeSpan.FromSeconds(1), succeeded, 0, spots) { Error = succeeded ? null : "boom" };

    private static readonly BlindSpot Gap = new("Telemetry", "prod's issues", "No access.");

    [Fact]
    public void A_gap_keeps_the_time_it_was_first_seen()
    {
        var first = BlindSpotRules.Record(null, Run(T0, true, Gap));
        var later = BlindSpotRules.Record(first, Run(T0.AddHours(3), true, Gap with { Reason = "Reworded." }));

        var gap = Assert.Single(later.Gaps);
        Assert.Equal(T0, gap.FirstSeen);
        Assert.Equal(T0.AddHours(3), gap.LastSeen);
        Assert.Equal("Reworded.", gap.Reason);
    }

    [Fact]
    public void A_gap_that_goes_away_is_dropped()
    {
        var first = BlindSpotRules.Record(null, Run(T0, true, Gap));

        Assert.Empty(BlindSpotRules.Record(first, Run(T0.AddHours(1))).Gaps);
    }

    [Fact]
    public void A_failed_run_keeps_the_gaps_and_remembers_since_when_it_fails()
    {
        var first = BlindSpotRules.Record(null, Run(T0, true, Gap));
        var failed = BlindSpotRules.Record(first, Run(T0.AddHours(1), false));
        var stillFailing = BlindSpotRules.Record(failed, Run(T0.AddHours(2), false));
        var working = BlindSpotRules.Record(stillFailing, Run(T0.AddHours(3)));

        Assert.Single(stillFailing.Gaps);
        Assert.Equal(T0.AddHours(1), stillFailing.FailingSince);
        Assert.Equal("boom", stillFailing.LastError);
        Assert.Null(working.FailingSince);
    }

    [Fact]
    public void Gaps_and_failures_lasting_a_day_become_findings()
    {
        var gaps = BlindSpotRules.Record(null, Run(T0, true, Gap));
        var failing = BlindSpotRules.Record(null, Run(T0, false)) with { CheckId = "other", Name = "Other check" };

        Assert.Empty(BlindSpotRules.LongLasting([gaps, failing], T0.AddHours(23), "core.blind-spots"));

        var findings = BlindSpotRules.LongLasting([gaps, failing], T0.AddDays(3), "core.blind-spots");
        Assert.Contains(findings, f => f.Severity == Severity.Warning && f.Title.Contains("prod's issues") && f.Title.Contains("3 days"));
        Assert.Contains(findings, f => f.Severity == Severity.Error && f.Title.Contains("Other check") && f.Detail.Contains("boom"));
    }

    [Fact]
    public void The_blind_spot_check_ignores_its_own_gaps()
    {
        var own = BlindSpotRules.Record(null, Run(T0, true, Gap)) with { CheckId = "core.blind-spots" };

        Assert.Empty(BlindSpotRules.LongLasting([own], T0.AddDays(3), "core.blind-spots"));
    }
}

public sealed class TimelineRulesTests
{
    private static TimelineEntry Change(int minutes, string title, string? actor = null) =>
        new(T0.AddMinutes(minutes), TimelineKind.Change, "Azure resource changes", title) { Actor = actor, ChangeKind = ChangeKind.Infrastructure };

    private static TimelineEntry Problem(int minutes, string title, Severity severity = Severity.Error) =>
        new(T0.AddMinutes(minutes), TimelineKind.Finding, "Findings", title) { Severity = severity };

    [Fact]
    public void Filter_needs_every_word_and_none_of_the_excluded()
    {
        var entries = new[] { Change(0, "orders api updated"), Change(1, "orders nightly job updated"), Change(2, "payments updated") };

        var shown = TimelineRules.Filter(entries, "orders -nightly").ToList();

        Assert.Equal("orders api updated", Assert.Single(shown).Title);
        Assert.Equal(3, TimelineRules.Filter(entries, "  ").Count());
    }

    [Fact]
    public void First_trouble_is_the_earliest_warning_or_worse_finding()
    {
        var entries = new[] { Problem(5, "info", Severity.Info), Problem(10, "first"), Problem(20, "second") };

        Assert.Equal("first", TimelineRules.FirstTrouble(entries)!.Title);
    }

    [Fact]
    public void Suspects_are_changes_in_the_two_hours_before_closest_first()
    {
        var entries = new[] { Change(-200, "too early"), Change(-90, "earlier"), Change(-5, "just before"), Problem(0, "outage"), Change(10, "after") };

        var suspects = TimelineRules.Suspects(entries);

        Assert.Equal(["just before", "earlier"], suspects.Select(s => s.Title));
    }

    [Fact]
    public void Hidden_services_are_matched_as_whole_words()
    {
        var hidden = new HashSet<string>(["dev-box"], StringComparer.OrdinalIgnoreCase);

        Assert.True(TimelineRules.MentionsHidden(Change(0, "dev-box rolled out"), hidden));
        Assert.False(TimelineRules.MentionsHidden(Change(0, "my-dev-box-2 rolled out"), hidden));
    }

    [Fact]
    public void Markdown_has_the_first_trouble_likely_causes_and_events()
    {
        var entries = new[] { Change(-5, "orders updated", "alice@example.com"), Problem(0, "Orders failing") };

        var md = TimelineRules.ToMarkdown(entries, T0.AddHours(-1), T0.AddHours(1), "prod", TimeZoneInfo.Utc);

        Assert.Contains("### Timeline (prod)", md);
        Assert.Contains("**First sign of trouble:** 09:00 Orders failing", md);
        Assert.Contains("5 min before: orders updated (Azure resource changes, alice@example.com)", md);
        Assert.Contains("- **08:55** orders updated", md);
        Assert.Contains("🔴 Orders failing", md);
    }

    [Fact]
    public void Markdown_says_when_nothing_happened()
    {
        Assert.Contains("Nothing recorded in this range.", TimelineRules.ToMarkdown([], T0, T0.AddHours(1), null, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Planned_work_shows_its_start_and_end()
    {
        var work = new PlannedWork { Title = "Release", Start = T0, End = T0.AddHours(1), Environments = ["prod"] };

        var entries = TimelineRules.FromPlannedWork(work).ToList();

        Assert.Equal(["Planned work started: Release", "Planned work ended: Release"], entries.Select(e => e.Title));
        Assert.All(entries, e => Assert.Equal(TimelineKind.PlannedWork, e.Kind));
    }

    [Fact]
    public void A_finding_links_to_itself()
    {
        var finding = FindingReconciler.Reconcile("c", [], [new FindingReport("k 1", Severity.Error, "t", "d")], T0).Single();

        Assert.Equal("findings?key=c%2Fk%201", TimelineRules.FromFinding(finding).Href);
    }
}

public sealed class ServiceHealthChangesTests
{
    private static HealthEvent Event(HealthEventKind kind, bool active, DateTimeOffset? start, DateTimeOffset? end) =>
        new("Azure", "id", kind, "Storage problems", active, "Azure Service Health") { Start = start, End = end, Services = ["Storage"], Regions = ["UK South"] };

    [Fact]
    public void Outages_starting_and_ending_in_the_range_are_changes()
    {
        var changes = ServiceHealthChanges.ToChanges(
            [Event(HealthEventKind.ServiceIssue, false, T0.AddHours(-2), T0.AddHours(-1))], [], T0.AddHours(-3), T0, "prod", "Azure");

        Assert.Equal(["Azure outage began: Storage problems", "Azure outage ended: Storage problems"], changes.Select(c => c.Title));
        Assert.All(changes, c => Assert.Equal(ChangeKind.ProviderEvent, c.Kind));
        Assert.Contains("UK South", changes[0].Detail);
    }

    [Fact]
    public void An_active_event_has_no_end_and_advisories_are_left_out()
    {
        var changes = ServiceHealthChanges.ToChanges(
            [
                Event(HealthEventKind.PlannedMaintenance, true, T0.AddHours(-1), T0.AddHours(1)),
                Event(HealthEventKind.HealthAdvisory, false, T0.AddHours(-1), T0),
            ], [], T0.AddHours(-3), T0.AddHours(2), "prod", "Azure");

        Assert.Equal("Azure maintenance began: Storage problems", Assert.Single(changes).Title);
    }

    [Fact]
    public void Resources_becoming_unavailable_in_the_range_are_changes()
    {
        var resource = new ResourceHealthStatus("Azure", "/subscriptions/1/resourceGroups/rg/providers/x/y/orders-db", "Unavailable", "Resource Health") { Since = T0.AddMinutes(-30) };
        var old = resource with { ResourceId = "/x/old", Since = T0.AddDays(-2) };

        var change = Assert.Single(ServiceHealthChanges.ToChanges([], [resource, old], T0.AddHours(-1), T0, "prod", "Azure"));

        Assert.Equal("orders-db became unavailable", change.Title);
        Assert.Equal("prod", change.EnvironmentName);
    }
}

public sealed class DigestTests
{
    private static Finding Found(string key, Severity severity, DateTimeOffset firstSeen, string? env = "prod", FindingStatus status = FindingStatus.Open) =>
        FindingReconciler.Reconcile("c", [], [new FindingReport(key, severity, key, "d") { EnvironmentName = env }], firstSeen).Single() with { Status = status };

    private static DigestScope Scope(params string[] envs) => new(envs.Select(e => Env(e)).ToList(), T0.AddDays(-1));

    [Fact]
    public void Findings_section_counts_new_and_open_in_the_scopes_environments()
    {
        var all = new[]
        {
            Found("new error", Severity.Error, T0.AddHours(-2)),
            Found("old warning", Severity.Warning, T0.AddDays(-5)),
            Found("other env", Severity.Error, T0.AddHours(-2), "test"),
            Found("resolved", Severity.Error, T0.AddHours(-2), status: FindingStatus.Resolved),
        };

        var section = DigestService.FindingsSection(all, Scope("prod"));

        Assert.Equal("1 new or back, 2 open in total", section.Summary);
        Assert.True(section.NeedsAttention);
        Assert.Equal("new error", Assert.Single(section.Items).Title);
    }

    [Fact]
    public void A_finding_that_came_back_in_the_period_counts()
    {
        var back = Found("back", Severity.Warning, T0.AddDays(-5)) with { Reopened = true, StatusChangedAt = T0.AddHours(-1) };

        var section = DigestService.FindingsSection([back], Scope("prod"));

        Assert.Equal("came back", Assert.Single(section.Items).Detail);
        Assert.False(section.NeedsAttention);
    }

    [Fact]
    public void Markdown_lists_sections_items_and_whats_missing()
    {
        var digest = new DigestReport(Scope("prod"),
            [
                new DigestSection("Findings", "Alert") { Summary = "1 new", NeedsAttention = true, Items = [new DigestItem(Severity.Error, "Orders failing") { EnvironmentName = "prod" }] },
                new DigestSection("Changes", "History") { Summary = "nothing recorded" },
            ],
            [new BlindSpot("Issues", "digest section", "No access.")],
            T0);

        var md = DigestService.ToMarkdown(digest, TimeZoneInfo.Utc);

        Assert.Contains("**Daily digest**: Sat 31 Oct 09:00 to now (prod)", md);
        Assert.Contains("**⚠ Findings**: 1 new", md);
        Assert.Contains("- 🔴 Orders failing [prod]", md);
        Assert.Contains("**Changes**: nothing recorded", md);
        Assert.Contains("_Missing: Issues: No access._", md);
    }

    [Fact]
    public void Default_period_is_a_day_or_the_weekend_on_a_monday()
    {
        var monday = new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.Zero);

        Assert.Equal(monday.AddHours(-72), DigestService.DefaultSince(monday, TimeZoneInfo.Utc));
        Assert.Equal(monday.AddDays(1).AddHours(-24), DigestService.DefaultSince(monday.AddDays(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Contributor_names_drop_the_suffix()
    {
        Assert.Equal("Changes", DigestService.NameOf(new ChangesDigest(new ChangeService([], new Explanations.ExplanationEngine([])), TimeProvider.System)));
    }

    [Fact]
    public void Changes_section_counts_by_kind_and_puts_releases_first()
    {
        var changes = new[]
        {
            new ChangeEvent(T0.AddHours(-1), "vm updated", ChangeKind.Infrastructure, "s"),
            new ChangeEvent(T0.AddHours(-3), "orders rolled out", ChangeKind.Rollout, "s"),
            new ChangeEvent(T0.AddHours(-2), "Feature flag x turned on", ChangeKind.Configuration, "s"),
        };

        var section = ChangesDigest.Section(changes);

        Assert.Equal("1 rollout, 1 resource change, 1 configuration change", section.Summary);
        Assert.Equal(["orders rolled out", "Feature flag x turned on", "vm updated"], section.Items.Select(i => i.Title));
    }
}

public sealed class DigestScheduleTests
{
    // T0 is Sunday 1 November 2026 09:00 UTC.
    private static readonly DateTimeOffset Monday9 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly DigestPostState Never = new(null, null, null);

    private static DigestSettings Settings(bool skipWeekends = true) => new() { PostToTeams = true, Hour = 8, SkipWeekends = skipWeekends };

    [Fact]
    public void Due_after_the_hour_on_a_day_not_yet_posted()
    {
        Assert.True(DigestSchedule.IsDue(Monday9, TimeZoneInfo.Utc, Settings(), Never));
        Assert.False(DigestSchedule.IsDue(Monday9.AddHours(-2), TimeZoneInfo.Utc, Settings(), Never));
        Assert.False(DigestSchedule.IsDue(Monday9, TimeZoneInfo.Utc, Settings(), new DigestPostState(Monday9.AddMinutes(-30), Monday9.AddMinutes(-30), null)));
    }

    [Fact]
    public void Weekends_are_skipped_when_asked()
    {
        Assert.False(DigestSchedule.IsDue(T0, TimeZoneInfo.Utc, Settings(), Never));
        Assert.True(DigestSchedule.IsDue(T0, TimeZoneInfo.Utc, Settings(skipWeekends: false), Never));
    }

    [Fact]
    public void A_failed_post_is_retried_after_an_hour()
    {
        var failed = new DigestPostState(null, Monday9, "Teams answered 404.");

        Assert.False(DigestSchedule.IsDue(Monday9.AddMinutes(30), TimeZoneInfo.Utc, Settings(), failed));
        Assert.True(DigestSchedule.IsDue(Monday9.AddHours(1), TimeZoneInfo.Utc, Settings(), failed));
    }

    [Fact]
    public void A_digest_covers_everything_since_the_last_one_but_not_too_far_back()
    {
        var friday = Monday9.AddDays(-3);

        Assert.Equal(friday, DigestSchedule.Since(Monday9, TimeZoneInfo.Utc, friday));
        Assert.Equal(Monday9.AddHours(-72), DigestSchedule.Since(Monday9, TimeZoneInfo.Utc, Monday9.AddDays(-10)));
        Assert.Equal(Monday9.AddHours(-72), DigestSchedule.Since(Monday9, TimeZoneInfo.Utc, null));
    }

    [Fact]
    public void Only_the_chosen_environments_are_covered()
    {
        var all = new[] { Env("prod"), Env("test") };

        Assert.Equal(2, DigestSchedule.Environments(all, new DigestSettings()).Count);
        Assert.Equal("prod", DigestSchedule.Environments(all, new DigestSettings { Environments = ["PROD"] }).Single().Name);
    }
}

public sealed class TeamsWebhookTests
{
    [Theory]
    [InlineData("not a url", "isn't a web address")]
    [InlineData("http://example.com/hook", "https://")]
    public void Bad_addresses_are_refused(string url, string expected)
    {
        Assert.Contains(expected, TeamsWebhook.Validate(url));
    }

    [Fact]
    public void An_https_address_is_accepted()
    {
        Assert.Null(TeamsWebhook.Validate("https://example.webhook.office.com/webhookb2/abc"));
    }

    [Fact]
    public void The_address_is_kept_locally_and_shown_masked()
    {
        using var db = Storage.LocalDatabase.InMemory();
        var teams = new TeamsWebhook(new Storage.DocumentStore(db));

        Assert.False(teams.HasAddress);
        Assert.Null(teams.SetAddress("https://example.webhook.office.com/webhookb2/secret-part"));

        Assert.True(teams.HasAddress);
        Assert.Equal("https://example.webhook.office.com/…", teams.Masked);
        teams.Forget();
        Assert.False(teams.HasAddress);
    }

    [Fact]
    public void The_address_is_never_in_exported_settings()
    {
        Assert.DoesNotContain("webhook", JsonSerializer.Serialize(new AppSettings()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_payload_is_an_adaptive_card_with_one_text_block_per_paragraph()
    {
        var payload = TeamsWebhook.Payload("**Daily digest**\n\n- one\n- two");

        Assert.Equal("message", payload["type"]!.GetValue<string>());
        var content = payload["attachments"]![0]!["content"]!;
        Assert.Equal("AdaptiveCard", content["type"]!.GetValue<string>());
        var body = content["body"]!.AsArray();
        Assert.Equal(2, body.Count);
        Assert.Equal("- one\n- two", body[1]!["text"]!.GetValue<string>());
    }
}
