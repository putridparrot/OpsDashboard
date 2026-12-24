using OpsDashboard.Core.BlindSpots;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Timeline;

namespace OpsDashboard.Core.Tests;

public sealed class TimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    private static ChangeEvent Change(int minutes, string title, string? actor = null) =>
        new(T0.AddMinutes(minutes), ChangeKind.Change, title, "Azure resource changes") { Actor = actor };

    private static ChangeEvent Trouble(int minutes, string title, Severity severity = Severity.Error, ChangeKind kind = ChangeKind.Alert) =>
        new(T0.AddMinutes(minutes), kind, title, "Alerts fired") { Severity = severity };

    [Fact]
    public void The_first_alert_or_finding_of_warning_or_worse_is_the_first_sign_of_trouble()
    {
        var events = new[] { Trouble(10, "info alert", Severity.Info), Trouble(30, "orders failing"), Trouble(50, "later") };

        Assert.Equal("orders failing", TimelineRules.FirstTrouble(events)!.Title);
        Assert.Null(TimelineRules.FirstTrouble([Change(0, "Changed web")]));
    }

    [Fact]
    public void Changes_in_the_two_hours_before_it_are_the_likely_causes_closest_first()
    {
        IReadOnlyList<ChangeEvent> events =
        [
            Change(-200, "too early"),
            Change(-60, "Changed orders-api app settings", "dev@contoso.com"),
            Change(-5, "Deployed orders 1.4.1") with { Kind = ChangeKind.Deployment },
            Trouble(0, "orders failing"),
            Change(10, "after it"),
        ];

        Assert.Equal(["Deployed orders 1.4.1", "Changed orders-api app settings"], TimelineRules.Suspects(events).Select(e => e.Title));
    }

    [Fact]
    public void Filter_keeps_every_word_and_drops_minus_words()
    {
        var events = new[] { Change(0, "Changed orders-api", "dev@contoso.com"), Change(1, "Changed orders-prototype"), Change(2, "Changed web") };

        Assert.Equal(["Changed orders-api"], TimelineRules.Filter(events, "orders -prototype").Select(e => e.Title));
        Assert.Single(TimelineRules.Filter(events, "contoso"));
        Assert.Equal(3, TimelineRules.Filter(events, "  ").Count());
    }

    [Fact]
    public void The_same_event_from_two_environments_is_shown_once_naming_both()
    {
        var merged = TimelineRules.Merge([Change(5, "Changed web") with { EnvironmentName = "dev" }, Change(5, "Changed web") with { EnvironmentName = "test" }, Change(1, "earlier")]);

        Assert.Equal(["earlier", "Changed web"], merged.Select(e => e.Title));
        Assert.Equal("dev, test", merged[1].EnvironmentName);
    }

    [Fact]
    public void Findings_belong_to_their_environments_or_to_all_when_they_name_none()
    {
        var shown = new HashSet<string>(["dev"], StringComparer.OrdinalIgnoreCase);

        Assert.True(TimelineRules.InEnvironments("dev, test", shown));
        Assert.True(TimelineRules.InEnvironments(null, shown));
        Assert.False(TimelineRules.InEnvironments("prod", shown));
    }

    [Fact]
    public void Markdown_has_the_first_sign_of_trouble_its_likely_causes_and_every_event()
    {
        IReadOnlyList<ChangeEvent> events = [Change(-30, "Changed orders-api", "dev@contoso.com") with { Link = "https://portal/x" }, Trouble(0, "orders failing")];

        var md = TimelineRules.ToMarkdown(events, T0.AddHours(-1), T0.AddHours(1), "dev", TimeZoneInfo.Utc);

        Assert.StartsWith("### Timeline (dev): Mon 02 Nov 08:00 → Mon 02 Nov 10:00", md);
        Assert.Contains("**First sign of trouble:** 09:00 orders failing (Alerts fired)", md);
        Assert.Contains("- 30 min before: Changed orders-api (Azure resource changes, dev@contoso.com)", md);
        Assert.Contains("- **08:30** [Changed orders-api](https://portal/x) — _Azure resource changes · dev@contoso.com_", md);
        Assert.Contains("- **09:00** 🔴 orders failing", md);
        Assert.Contains("Nothing recorded", TimelineRules.ToMarkdown([], T0, T0, null, TimeZoneInfo.Utc));
    }

    // ---------- Blind spots ----------

    private static CheckRun Run(string id, DateTimeOffset at, bool ok = true, params BlindSpot[] gaps) =>
        new(id, id, at, TimeSpan.FromSeconds(2), ok, 0, gaps) { Error = ok ? null : "boom" };

    [Fact]
    public void Failing_overdue_and_partial_checks_are_blind_spots()
    {
        var now = T0;
        var checks = new[] { ("k8s", "Kubernetes", TimeSpan.FromMinutes(5)), ("health", "Provider health", TimeSpan.FromMinutes(10)), ("alerts", "Alerts", TimeSpan.FromMinutes(5)), ("new", "Never run", TimeSpan.FromMinutes(5)) };
        var runs = new[]
        {
            Run("k8s", now.AddMinutes(-1), gaps: [new BlindSpot("dev-aks", "pods in 3 namespaces", "No permission"), new BlindSpot("dev-aks", "pods in 3 namespaces", "No permission")]),
            Run("health", now.AddMinutes(-40)),
            Run("alerts", now.AddMinutes(-1), ok: false),
        };

        var spots = BlindSpotRules.From(checks, runs, now);

        Assert.Equal([BlindSpotKind.Failing, BlindSpotKind.Overdue, BlindSpotKind.Partial], spots.Select(s => s.Kind));
        Assert.Equal("boom", spots[0].Reason);
        Assert.Contains("should run every 10 minutes", spots[1].Reason);
        Assert.Equal("pods in 3 namespaces", spots[2].What);
        Assert.DoesNotContain(spots, s => s.CheckId == "new");
    }
}
