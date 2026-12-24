using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Core.Signals;

/// <summary>Kept with the app's settings, so it's exported and imported with them. The collected history isn't.</summary>
public sealed class SignalSettings
{
    public const string PluginId = "signals";

    public List<SignalRule> Rules { get; set; } = [];

    /// <summary>Sources that aren't collected, by <see cref="ISignalSource.Name"/>.</summary>
    public List<string> DisabledSources { get; set; } = [];

    public int IntervalMinutes { get; set; } = 15;
}

/// <param name="Keys">The series that got a new value.</param>
public sealed record SignalCollection(IReadOnlySet<string> Keys, IReadOnlyList<BlindSpot> BlindSpots);

public sealed record SignalHit(SignalRule Rule, SignalSeries Series, string Message);

/// <summary>
/// Numbers the plugins measure (dead letters, database storage, quota used…) kept over time on this machine, and the
/// user's rules about them ("dead letters on orders went up", "over 80% of a quota").
/// </summary>
public sealed class SignalService(IEnumerable<ISignalSource> sources, SignalStore store, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Values this much older than the newest collection are of things that weren't seen in it, so aren't judged.</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(5);

    public IReadOnlyList<ISignalSource> Sources { get; } = sources.OrderBy(s => s.Name).ToList();

    public SignalSettings Options => settings.Plugin<SignalSettings>(SignalSettings.PluginId);

    public IReadOnlyList<SignalRule> Rules => Options.Rules;

    public IReadOnlyList<SignalMetric> Metrics => Sources.SelectMany(s => s.Metrics).OrderBy(m => m.Title).ToList();

    public SignalMetric Metric(string id) =>
        Sources.SelectMany(s => s.Metrics).FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? new SignalMetric(id, id);

    /// <summary>The history as far back as the forecasts and every rule's window need.</summary>
    public IReadOnlyList<SignalSeries> Series()
    {
        var hours = Rules.Where(r => SignalRules.UsesWindow(r.Condition)).Select(r => r.WindowHours).Append(SignalRules.DefaultForecastHours).Max();
        return store.Load(time.GetUtcNow() - TimeSpan.FromHours(Math.Min(hours, SignalRules.MaxWindowHours)));
    }

    /// <summary>Reads every enabled source and adds the values to their history. A failing source is a blind spot; the others still count.</summary>
    public async Task<SignalCollection> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var disabled = Options.DisabledSources;
        var results = await Task.WhenAll(Sources.Where(s => !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).Select(async source =>
        {
            try
            {
                return (Source: source, Result: await source.CollectAsync(environments, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var why = explanations.Explain(ex, $"Collecting signals from {source.Name}");
                return (Source: source, Result: new ProviderResult<IReadOnlyList<SignalSample>>([], [new BlindSpot(source.Name, "all its signals", why.Summary, why)]));
            }
        }));

        var values = results
            .SelectMany(r => r.Result.Value.Where(s => double.IsFinite(s.Value)).Select(s => (Series: new SignalSeries
            {
                Metric = s.Metric, Subject = s.Subject, EnvironmentName = s.EnvironmentName ?? "", Source = r.Source.Name,
                Provider = s.Provider, ResourceId = s.ResourceId, Limit = s.Limit, Href = s.Href,
            }, s.Value)))
            .DistinctBy(v => v.Series.Key)
            .ToList();
        var now = time.GetUtcNow();
        store.Append(values, now);
        store.Prune(now - Retention);
        return new SignalCollection(values.Select(v => v.Series.Key).ToHashSet(), results.SelectMany(r => r.Result.BlindSpots).ToList());
    }

    /// <summary>The series seen in the newest collection. The rest are history of things that are gone or couldn't be read.</summary>
    public static IReadOnlyList<SignalSeries> Current(IReadOnlyList<SignalSeries> series)
    {
        var newest = series.Max(s => s.Latest?.At);
        return series.Where(s => s.Latest is { } l && l.At >= newest - Stale).ToList();
    }

    /// <summary>Every value each rule fires for.</summary>
    public IReadOnlyList<SignalHit> Evaluate(IEnumerable<SignalRule> rules, IReadOnlyList<SignalSeries> series)
    {
        var now = time.GetUtcNow();
        return (from rule in rules
                let unit = Metric(rule.Metric).Unit
                from s in series
                where SignalRules.Matches(rule, s)
                let message = SignalRules.Evaluate(rule, s, now, unit)
                where message is not null
                select new SignalHit(rule, s, message)).ToList();
    }

    public IReadOnlyList<string> SaveRule(SignalRule rule)
    {
        var errors = SignalRules.Validate(rule);
        if (errors.Count > 0)
            return errors;
        settings.UpdatePlugin<SignalSettings>(SignalSettings.PluginId, s =>
        {
            var index = s.Rules.FindIndex(r => r.Id == rule.Id);
            if (index >= 0)
                s.Rules[index] = rule.Copy();
            else
                s.Rules.Add(rule.Copy());
        });
        return [];
    }

    public void DeleteRule(Guid id) => settings.UpdatePlugin<SignalSettings>(SignalSettings.PluginId, s => s.Rules.RemoveAll(r => r.Id == id));

    /// <summary>A rule firing for one value, as a finding.</summary>
    public static FindingReport Finding(SignalHit hit, SignalMetric metric)
    {
        var (rule, series) = (hit.Rule, hit.Series);
        var described = SignalRules.Describe(rule, metric.Title, metric.Unit);
        var recent = string.Join(" → ", series.Points.TakeLast(8).Select(p => SignalRules.Value(p.Value)));
        var evidence = new List<EvidenceLink>
        {
            new("Its history and the rule on the Signals page",
                $"signals?metric={Uri.EscapeDataString(series.Metric)}&q={Uri.EscapeDataString(series.Subject)}"),
        };
        if (series.Href is { } href)
            evidence.Add(new EvidenceLink("Look closer", href));
        return new FindingReport($"{rule.Id:N}|{series.Key}", rule.Severity, $"{rule.Name}: {series.Subject}",
            $"{metric.Title} on {series.Subject}: {hit.Message}. Recent values: {recent}.")
        {
            Provider = series.Provider,
            ResourceId = series.ResourceId,
            EnvironmentName = series.EnvironmentName.Length > 0 ? series.EnvironmentName : null,
            Evidence = evidence,
            Explanation = new Explanation("signals.rule", $"Your signal rule \"{rule.Name}\" fired",
                string.IsNullOrWhiteSpace(rule.Description) ? $"The rule flags: {described}." : $"{rule.Description} The rule flags: {described}.",
                [.. new[] { metric.Description }.OfType<string>(), "If this is normal for it, change the rule's number, or limit which ones it applies to, on the Signals page."]),
        };
    }
}

/// <summary>Collects signals from every source, then raises a finding for each value a rule fires for.</summary>
public sealed class SignalCheck(SignalService signals) : IMonitorTask
{
    public const string CheckId = "signals.collect";

    public string Id => CheckId;

    public string Name => "Signals";

    public string Description =>
        "Reads the numbers every plugin measures (queue counts, database and cache metrics, quotas, cluster capacity…), keeps 30 days of " +
        "history on this machine and raises a finding for each value one of your signal rules fires for.";

    public TimeSpan Interval => TimeSpan.FromMinutes(Math.Clamp(signals.Options.IntervalMinutes, 5, 24 * 60));

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        if (context.Environments.Count == 0)
            return MonitorResult.Empty;
        var collected = await signals.CollectAsync(context.Environments, cancellationToken);
        if (signals.Rules.Count == 0)
            return new MonitorResult([], collected.BlindSpots);
        var series = signals.Series().Where(s => collected.Keys.Contains(s.Key)).ToList();
        var hits = signals.Evaluate(signals.Rules, series);
        return new MonitorResult(hits.Select(h => SignalService.Finding(h, signals.Metric(h.Rule.Metric))).ToList(), collected.BlindSpots);
    }
}
