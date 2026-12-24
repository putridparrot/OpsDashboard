using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Signals;
using OpsDashboard.Core.Storage;
using OpsDashboard.Plugins.Health;
using static OpsDashboard.Core.Tests.Fixtures;

namespace OpsDashboard.Core.Tests;

public class SignalRulesTests
{
    private static SignalSeries Series(double? limit = null, params (double HoursAgo, double Value)[] points) => new()
    {
        Metric = "messaging.deadletter",
        Subject = "sb-prod/orders/billing",
        EnvironmentName = "prod",
        Limit = limit,
        Points = points.Select(p => new SignalPoint(T0.AddHours(-p.HoursAgo), p.Value)).ToList(),
    };

    [Fact]
    public void Any_rise_within_the_window_fires_and_a_flat_line_does_not()
    {
        var rule = new SignalRule { Condition = SignalCondition.IncreasedBy, Threshold = 0, WindowHours = 1 };

        Assert.Equal("up 3 since 1 h ago (2 → 5)", SignalRules.Evaluate(rule, Series(null, (2, 1), (1, 2), (0.5, 4), (0, 5)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (2, 5), (1, 5), (0, 5)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (0, 5)), T0));
    }

    [Fact]
    public void Forecasts_when_a_steady_rise_reaches_the_limit()
    {
        // 10 a day for 3 days, now at 60 of 100: 4 days left.
        var series = Series(100, (72, 30), (48, 40), (24, 50), (0, 60));

        var forecast = SignalRules.Forecast(series, T0, 72);

        Assert.Equal(4, forecast!.Until.TotalDays, 3);
        Assert.Equal(10, forecast.PerDay, 3);
        var rule = new SignalRule { Condition = SignalCondition.ReachesLimitWithin, Threshold = 7, WindowHours = 72 };
        Assert.StartsWith("at this rate reaches its limit in about 4 days", SignalRules.Evaluate(rule, series, T0));
        rule.Threshold = 3;
        Assert.Null(SignalRules.Evaluate(rule, series, T0));
    }

    [Fact]
    public void Does_not_forecast_flat_falling_short_or_unlimited_series()
    {
        Assert.Null(SignalRules.Forecast(Series(100, (72, 50), (24, 50), (0, 50)), T0, 72));
        Assert.Null(SignalRules.Forecast(Series(100, (72, 60), (24, 50), (0, 40)), T0, 72));
        Assert.Null(SignalRules.Forecast(Series(100, (0.2, 10), (0.1, 20), (0, 30)), T0, 72)); // minutes of history
        Assert.Null(SignalRules.Forecast(Series(null, (72, 30), (24, 50), (0, 60)), T0, 72));
        Assert.Equal(TimeSpan.Zero, SignalRules.Forecast(Series(100, (0, 100)), T0, 72)!.Until);
    }

    [Fact]
    public void Percent_rise_from_zero_counts()
    {
        var rule = new SignalRule { Condition = SignalCondition.IncreasedByPercent, Threshold = 50, WindowHours = 24 };

        Assert.StartsWith("up from zero", SignalRules.Evaluate(rule, Series(null, (24, 0), (0, 3)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (24, 10), (0, 12)), T0));
    }

    [Fact]
    public void Percent_of_limit_needs_a_limit()
    {
        var rule = new SignalRule { Condition = SignalCondition.PercentOfLimitAbove, Threshold = 80 };

        Assert.NotNull(SignalRules.Evaluate(rule, Series(100, (0, 85)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(100, (0, 50)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (0, 85)), T0));
    }

    [Fact]
    public void Drop_by_percent_catches_an_index_losing_documents()
    {
        var rule = new SignalRule { Condition = SignalCondition.DecreasedByPercent, Threshold = 10, WindowHours = 24 };

        Assert.StartsWith("down 60% since 24 h ago", SignalRules.Evaluate(rule, Series(null, (24, 1000), (0, 400)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (24, 1000), (0, 950)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (24, 0), (0, 0)), T0));
    }

    [Fact]
    public void Unchanged_waits_for_enough_history_then_fires()
    {
        var rule = new SignalRule { Condition = SignalCondition.Unchanged, WindowHours = 6 };

        Assert.Null(SignalRules.Evaluate(rule, Series(null, (3, 7), (0, 7)), T0));
        Assert.Equal("stuck at 7 for 6 h", SignalRules.Evaluate(rule, Series(null, (8, 1), (6, 7), (3, 7), (0, 7)), T0));
        Assert.Null(SignalRules.Evaluate(rule, Series(null, (8, 1), (2, 7), (0, 7)), T0));
    }

    [Fact]
    public void Above_below_and_changed_compare_the_latest_values()
    {
        Assert.Equal("5, above 4", SignalRules.Evaluate(new SignalRule { Condition = SignalCondition.Above, Threshold = 4 }, Series(null, (0, 5)), T0));
        Assert.Null(SignalRules.Evaluate(new SignalRule { Condition = SignalCondition.Above, Threshold = 5 }, Series(null, (0, 5)), T0));
        Assert.NotNull(SignalRules.Evaluate(new SignalRule { Condition = SignalCondition.Below, Threshold = 6 }, Series(null, (0, 5)), T0));
        Assert.Equal("changed from 3 to 5", SignalRules.Evaluate(new SignalRule { Condition = SignalCondition.Changed }, Series(null, (1, 3), (0, 5)), T0));
        Assert.Null(SignalRules.Evaluate(new SignalRule { Condition = SignalCondition.Changed }, Series(null, (1, 5), (0, 5)), T0));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("orders", true)]
    [InlineData("sb-prod/orders/*", true)]
    [InlineData("*/payments/*", false)]
    public void Subject_filter_matches_text_or_wildcards(string? subject, bool matches) =>
        Assert.Equal(matches, SignalRules.Matches(new SignalRule { Metric = "messaging.deadletter", Subject = subject }, Series()));

    [Fact]
    public void Environment_and_metric_must_match()
    {
        Assert.False(SignalRules.Matches(new SignalRule { Metric = "messaging.deadletter", Environments = ["dev"] }, Series()));
        Assert.True(SignalRules.Matches(new SignalRule { Metric = "messaging.deadletter", Environments = ["PROD"] }, Series()));
        Assert.False(SignalRules.Matches(new SignalRule { Metric = "messaging.active" }, Series()));
    }

    [Fact]
    public void Validates_what_was_typed()
    {
        Assert.Empty(SignalRules.Validate(new SignalRule { Name = "x", Metric = "m" }));
        Assert.Equal(2, SignalRules.Validate(new SignalRule()).Count);
        Assert.Single(SignalRules.Validate(new SignalRule { Name = "x", Metric = "m", WindowHours = 1000 }));
        Assert.Empty(SignalRules.Validate(new SignalRule { Name = "x", Metric = "m", WindowHours = 1000, Condition = SignalCondition.Above }));
    }
}

public sealed class SignalServiceTests : IDisposable
{
    private readonly LocalDatabase _db = LocalDatabase.InMemory();
    private readonly ManualTime _time = new(T0);
    private readonly FakeSource _source = new();
    private readonly SettingsService _settings;
    private readonly SignalStore _store;
    private readonly SignalService _signals;

    public SignalServiceTests()
    {
        _settings = new SettingsService(new SettingsStore(_db));
        _store = new SignalStore(_db);
        _signals = new SignalService([_source, new BrokenSource()], _store, _settings, new ExplanationEngine([]), _time);
    }

    public void Dispose() => _db.Dispose();

    private Task<MonitorResult> RunCheck() =>
        new SignalCheck(_signals).RunAsync(new MonitorContext([Env("prod")], _time.Now), TestContext.Current.CancellationToken);

    private void AddRule() => Assert.Empty(_signals.SaveRule(new SignalRule
    {
        Name = "Dead letters rising", Description = "Something fails.", Metric = "messaging.deadletter", Condition = SignalCondition.IncreasedBy, WindowHours = 1, Severity = Severity.Error,
    }));

    [Fact]
    public async Task Collecting_builds_history_and_a_rule_raises_a_finding_on_the_change()
    {
        AddRule();
        _source.Values["sb/orders"] = 2;
        var first = await RunCheck();
        _time.Advance(TimeSpan.FromMinutes(15));
        _source.Values["sb/orders"] = 6.5;
        var second = await RunCheck();

        Assert.Empty(first.Findings);
        Assert.Equal("Broken", Assert.Single(first.BlindSpots).Source);
        var series = Assert.Single(_signals.Series());
        Assert.Equal([2.0, 6.5], series.Points.Select(p => p.Value));
        Assert.Equal(("/sb", 100.0, "Fake"), (series.ResourceId, series.Limit, series.Source));
        var finding = Assert.Single(second.Findings);
        Assert.Equal("Dead letters rising: sb/orders", finding.Title);
        Assert.Contains("(2 → 6", finding.Detail);
        Assert.Equal((Severity.Error, "prod"), (finding.Severity, finding.EnvironmentName));
        Assert.StartsWith("Something fails.", finding.Explanation!.LikelyCause);
        Assert.Contains("signals?metric=messaging.deadletter&q=sb%2Forders", finding.Evidence.Select(e => e.Url));
    }

    [Fact]
    public async Task Things_missing_from_the_latest_collection_are_not_judged()
    {
        Assert.Empty(_signals.SaveRule(new SignalRule { Name = "Any", Metric = "messaging.deadletter", Condition = SignalCondition.Above }));
        (_source.Values["sb/orders"], _source.Values["sb/deleted"]) = (5, 9);
        Assert.Equal(2, (await RunCheck()).Findings.Count);

        _time.Advance(TimeSpan.FromMinutes(15));
        _source.Values.Remove("sb/deleted");

        Assert.Equal("Any: sb/orders", Assert.Single((await RunCheck()).Findings).Title);
        Assert.Equal(2, _signals.Series().Count);
        Assert.Equal("sb/orders", Assert.Single(SignalService.Current(_signals.Series())).Subject);
    }

    [Fact]
    public async Task A_source_turned_off_is_not_read()
    {
        _settings.UpdatePlugin<SignalSettings>(SignalSettings.PluginId, s => s.DisabledSources.Add("Broken"));

        Assert.Empty((await RunCheck()).BlindSpots);
    }

    [Fact]
    public void Editing_replaces_a_rule_and_rules_are_in_the_settings_export()
    {
        AddRule();
        var rule = _signals.Rules[0].Copy();
        rule.Name = "Renamed";
        Assert.Empty(_signals.SaveRule(rule));

        Assert.Equal("Renamed", Assert.Single(_signals.Rules).Name);
        Assert.Contains("Renamed", SettingsTransfer.Export(_settings.Current));
        _signals.DeleteRule(rule.Id);
        Assert.Empty(_signals.Rules);
    }

    [Fact]
    public void Loading_keeps_the_last_point_before_the_window_and_pruning_forgets_old_series()
    {
        var series = new SignalSeries { Metric = "m", Subject = "s", EnvironmentName = "prod" };
        foreach (var (days, value) in new[] { (10, 1.0), (5, 2.0), (4, 3.0), (1, 4.0) })
            _store.Append([(series, value)], T0.AddDays(-days));
        _store.Append([(series with { Subject = "old" }, 1)], T0.AddDays(-40));

        Assert.Equal([3.0, 4.0], _store.Load(T0.AddDays(-3)).Single(s => s.Subject == "s").Points.Select(p => p.Value));

        _store.Prune(T0.AddDays(-7));

        var left = Assert.Single(_store.Load(T0.AddDays(-30)));
        Assert.Equal([2.0, 3.0, 4.0], left.Points.Select(p => p.Value));
    }

    private sealed class FakeSource : ISignalSource
    {
        public Dictionary<string, double> Values { get; } = [];

        public string Name => "Fake";

        public IReadOnlyList<SignalMetric> Metrics { get; } = [new("messaging.deadletter", "Dead letters", "messages")];

        public Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderResult<IReadOnlyList<SignalSample>>(
                Values.Select(v => new SignalSample("messaging.deadletter", v.Key, v.Value) { EnvironmentName = environments[0].Name, ResourceId = "/sb", Limit = 100 }).ToList(), []));
    }

    private sealed class BrokenSource : ISignalSource
    {
        public string Name => "Broken";

        public IReadOnlyList<SignalMetric> Metrics => [];

        public Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
            throw new HttpRequestException("403 Forbidden");
    }
}

public class SignalSourceTests
{
    [Fact]
    public void Queues_have_a_size_with_their_maximum_as_the_limit_and_subscriptions_do_not()
    {
        var queue = new MessageEntity
        {
            Provider = "azure", Namespace = "sb", NamespaceId = "/sb", Kind = "Queue", Name = "orders", EnvironmentName = "prod",
            Active = 7, DeadLetter = 2, SizeBytes = 512 * 1024 * 1024, MaxSizeBytes = 1024L * 1024 * 1024,
        };

        var samples = MessagingSignals.Samples(queue).ToDictionary(s => s.Metric);

        Assert.Equal((2, 7), (samples[MessagingSignals.DeadLetter].Value, samples[MessagingSignals.Active].Value));
        Assert.Equal((512, 1024), (samples[MessagingSignals.Size].Value, samples[MessagingSignals.Size].Limit));
        Assert.All(samples.Values, s => Assert.Equal(("sb/orders", "prod"), (s.Subject, s.EnvironmentName)));
        Assert.DoesNotContain(MessagingSignals.Samples(queue with { Kind = "Subscription", Name = "t/s" }), s => s.Metric == MessagingSignals.Size);
    }

    [Fact]
    public void Response_times_leave_out_unreachable_old_and_other_environments()
    {
        HealthCheckResult Result(string env, HealthState state, int minutesAgo) =>
            new("Orders", env, "https://orders.example.com/health?x=1", state, T0.AddMinutes(-minutesAgo)) { Milliseconds = 120 };

        var samples = HealthCheckSignals.Samples(
            [Result("prod", HealthState.Healthy, 5), Result("prod", HealthState.Unreachable, 5), Result("prod", HealthState.Healthy, 60), Result("dev", HealthState.Healthy, 5)],
            ["prod"], T0);

        var sample = Assert.Single(samples);
        Assert.Equal(("Orders orders.example.com/health", 120), (sample.Subject, sample.Value));
    }
}
