using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Health;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Plugins.Health;

/// <summary>Whether any provider of a capability reads an environment.</summary>
internal static class Coverage
{
    public static bool Covers<T>(IEnumerable<T> providers, Func<T, string> provider, EnvironmentDefinition env) =>
        providers.Any(p => env.ScopesFor(provider(p)).Count > 0);
}

/// <summary>Everything with an expiry date: the providers' vaults and credentials, and the TLS certificates of listed hosts and health checks.</summary>
public sealed class ExpiryService(IEnumerable<IExpiryProvider> providers, HttpHealthCheckService healthChecks, SettingsService settings, ExplanationEngine explanations)
{
    private readonly IReadOnlyList<IExpiryProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    public bool Covers(EnvironmentDefinition env) => Coverage.Covers(_providers, p => p.Provider, env);

    public HealthSettings Options => settings.Plugin<HealthSettings>(HealthPlugin.PluginId);

    public async Task<Gathered<ExpiringItem>> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, bool includeAccountWide, CancellationToken cancellationToken)
    {
        var options = Options;
        var inEnvironments = ProviderFanOut.ListAsync(environments, _providers, p => p.Provider, p => p.SourceName, "expiry dates",
            (p, scopes, ct) => p.ListAsync(scopes, ct), (item, env) => item with { EnvironmentName = env.Name }, explanations, cancellationToken);

        var accountWide = includeAccountWide && options.IncludeAccountWide
            ? Task.WhenAll(_providers.Select(async p =>
            {
                try
                {
                    return await p.ListAccountWideAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    var why = explanations.Explain(ex, "Reading your account's expiring credentials", p.Provider);
                    return new ProviderResult<IReadOnlyList<ExpiringItem>>([], [new BlindSpot(p.SourceName, "your account's credentials", why.Summary, why)]);
                }
            }))
            : Task.FromResult(Array.Empty<ProviderResult<IReadOnlyList<ExpiringItem>>>());

        var names = environments.Select(e => e.Name).ToList();
        var targets = TlsCertificates.Targets(options.TlsHosts, healthChecks.Targets(names).Select(t => (t.Target.Url, (string?)t.Target.EnvironmentName)));
        var tls = TlsCertificates.CheckAsync(targets, cancellationToken);

        var (gathered, account, certificates) = (await inEnvironments, await accountWide, await tls);
        return new Gathered<ExpiringItem>(
            [.. gathered.Items, .. account.SelectMany(a => a.Value), .. certificates.Items],
            [.. gathered.BlindSpots, .. account.SelectMany(a => a.BlindSpots), .. certificates.BlindSpots],
            [.. gathered.Commands, .. account.SelectMany(a => a.Commands).Distinct(), .. targets.Take(3).Select(t => $"openssl s_client -connect {t.Host}:{t.Port} -servername {t.Host} </dev/null 2>/dev/null | openssl x509 -noout -subject -enddate")])
        {
            Truncated = gathered.Truncated,
        };
    }

    /// <summary>Items past the warning line, worst first.</summary>
    public static IReadOnlyList<(ExpiringItem Item, Severity Severity)> Due(IEnumerable<ExpiringItem> items, DateTimeOffset now, HealthSettings options) =>
        items.Select(i => (Item: i, Severity: ExpiryRules.SeverityOf(i, now, options.WarnDays, options.ErrorDays)))
            .Where(x => x.Severity is not null)
            .Select(x => (x.Item, Severity: x.Severity!.Value))
            .OrderByDescending(x => x.Severity)
            .ThenBy(x => x.Item.ExpiresAt ?? DateTimeOffset.MinValue)
            .ToList();
}

/// <summary>Message queues and subscriptions, with a short history of their counts kept on this machine.</summary>
public sealed class MessagingService(IEnumerable<IMessagingProvider> providers, DocumentStore store, SettingsService settings, ExplanationEngine explanations)
{
    private const string HistoryCollection = "messaging-history";
    public const int HistoryLength = 96;
    private readonly IReadOnlyList<IMessagingProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    public bool Covers(EnvironmentDefinition env) => Coverage.Covers(_providers, p => p.Provider, env);

    public MessagingThresholds Thresholds => settings.Plugin<HealthSettings>(HealthPlugin.PluginId).Thresholds();

    public Task<Gathered<MessageEntity>> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        ProviderFanOut.ListAsync(environments, _providers, p => p.Provider, p => p.SourceName, "message queues",
            (p, scopes, ct) => p.ListAsync(scopes, ct), (e, env) => e with { EnvironmentName = env.Name }, explanations, cancellationToken);

    public IReadOnlyList<MessageSample> History(MessageEntity entity) =>
        store.Get<List<MessageSample>>(HistoryCollection, entity.Key) ?? [];

    /// <summary>Adds the current counts to the history (done by the scheduled check, so samples are evenly spaced).</summary>
    public void Record(MessageEntity entity, DateTimeOffset now) =>
        store.Set(HistoryCollection, entity.Key, History(entity).Append(new MessageSample(now, entity.Active, entity.DeadLetter)).TakeLast(HistoryLength).ToList());

    /// <summary>
    /// Judges against the history before the latest sample when the latest one already holds these counts (the check
    /// recorded them), so the page and the check agree.
    /// </summary>
    public IReadOnlyList<MessagingProblem> Evaluate(MessageEntity entity)
    {
        var history = History(entity);
        if (history.Count > 0 && history[^1].Active == entity.Active && history[^1].DeadLetter == entity.DeadLetter)
            history = history.Take(history.Count - 1).ToList();
        return MessagingRules.Evaluate(entity, history, Thresholds);
    }
}

/// <summary>Background job runs (pipelines, workflows) from every provider.</summary>
public sealed class PipelineService(IEnumerable<IPipelineProvider> providers, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IPipelineProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    public bool Covers(EnvironmentDefinition env) => Coverage.Covers(_providers, p => p.Provider, env);

    public int LookbackHours => Math.Clamp(settings.Plugin<HealthSettings>(HealthPlugin.PluginId).JobLookbackHours, 1, 24 * 14);

    public Task<Gathered<JobRun>> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow().AddHours(-LookbackHours);
        return ProviderFanOut.ListAsync(environments, _providers, p => p.Provider, p => p.SourceName, "background jobs",
            (p, scopes, ct) => p.ListRunsAsync(scopes, since, ct), (r, env) => r with { EnvironmentName = env.Name }, explanations, cancellationToken);
    }

    public async Task<ProviderResult<IReadOnlyList<JobFailureStep>>?> GetFailureAsync(JobRun run, CancellationToken cancellationToken) =>
        _providers.FirstOrDefault(p => p.Provider == run.Provider) is { } provider ? await provider.GetFailureAsync(run, cancellationToken) : null;

    public IReadOnlyList<KnownError> StoppedCauses(JobHealth job) =>
        _providers.FirstOrDefault(p => p.Provider == job.Latest.Provider)?.StoppedCauses(job) ?? [];
}

/// <summary>Alerts the clouds' own monitoring raised, from every provider.</summary>
public sealed class AlertService(IEnumerable<IAlertProvider> providers, SettingsService settings, ExplanationEngine explanations, TimeProvider time)
{
    private readonly IReadOnlyList<IAlertProvider> _providers = providers.ToList();

    public bool HasProviders => _providers.Count > 0;

    public bool Covers(EnvironmentDefinition env) => Coverage.Covers(_providers, p => p.Provider, env);

    public int Days => Math.Clamp(settings.Plugin<HealthSettings>(HealthPlugin.PluginId).AlertDays, 1, 30);

    public async Task<Gathered<CloudAlert>> GetAsync(IReadOnlyList<EnvironmentDefinition> environments, int? days, CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow().AddDays(-(days ?? Days));
        var gathered = await ProviderFanOut.ListAsync(environments, _providers, p => p.Provider, p => p.SourceName, "monitoring alerts",
            (p, scopes, ct) => p.ListAsync(scopes, since, ct), (a, env) => a with { EnvironmentName = env.Name }, explanations, cancellationToken);
        // An alert two environments share (overlapping scopes) is listed once.
        return gathered with { Items = gathered.Items.DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList() };
    }
}
