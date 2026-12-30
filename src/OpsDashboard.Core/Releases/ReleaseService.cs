using System.Collections.Concurrent;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Storage;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Core.Releases;

/// <summary>What the last check saw in one environment.</summary>
public sealed class EnvironmentVersions
{
    public Dictionary<string, ServiceState> Services { get; set; } = [];

    /// <summary>Services that send requests but don't report a version, so their releases can't be spotted.</summary>
    public List<string> Unversioned { get; set; } = [];

    public DateTimeOffset CheckedAt { get; set; }
}

public sealed record ReleaseCheck(IReadOnlyList<Release> New, IReadOnlyList<Release> Evaluated, IReadOnlyList<BlindSpot> BlindSpots, IReadOnlyList<string> Commands);

/// <param name="Problem">Why the changes couldn't be read.</param>
/// <param name="NeedsRepository">The catalogue has no repository for the service that a provider can read.</param>
public sealed record ChangesResult(Release Release, Explanation? Problem, string? NeedsRepository = null);

/// <summary>
/// Spots releases from the version each service reports in its telemetry, compares health in the hour before and after
/// each one, and finds what went into it. Also lists deployments the hosting platforms recorded. All read-only; releases
/// are kept on this machine for 90 days.
/// </summary>
public sealed class ReleaseService(
    TelemetryService telemetry,
    IEnumerable<ICiProvider> ciProviders,
    IEnumerable<IDeploymentHistoryProvider> histories,
    ServiceCatalogService catalog,
    DocumentStore documents,
    ExplanationEngine explanations,
    TimeProvider time)
{
    private const string Releases = "releases";
    private const string Versions = "releases.versions";
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(3);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    private static readonly TimeSpan DeploymentHistory = TimeSpan.FromDays(14);
    private const int Parallel = 6;

    private readonly IReadOnlyList<ICiProvider> _ci = ciProviders.ToList();
    private readonly IReadOnlyList<IDeploymentHistoryProvider> _histories = histories.ToList();
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Lock _saving = new();
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset At, string Scopes, Task<Gathered<AppDeployment>> Load)> _deployments = new();
    private readonly ConcurrentDictionary<BuildReference, BuildTrigger> _triggers = new();

    public event Action? Changed;

    public bool HasHistoryProviders => _histories.Count > 0;

    /// <summary>Releases in these environments, newest first, without services hidden in the catalogue.</summary>
    public IReadOnlyList<Release> List(IEnumerable<EnvironmentDefinition> environments)
    {
        var ids = environments.Select(e => e.Id).ToHashSet();
        var hidden = catalog.HiddenNames();
        return documents.All<Release>(Releases)
            .Where(r => ids.Contains(r.EnvironmentId) && !hidden.Contains(r.Service))
            .OrderByDescending(r => r.DetectedAt)
            .ToList();
    }

    public Release? Get(Guid id) => documents.Get<Release>(Releases, Key(id));

    /// <summary>The version each service runs in an environment as of the last check; null before the first.</summary>
    public EnvironmentVersions? GetVersions(EnvironmentDefinition environment) =>
        documents.Get<EnvironmentVersions>(Versions, environment.Id.ToString("N"));

    /// <summary>What runs where, without services hidden in the catalogue.</summary>
    public IReadOnlyList<VersionRow> Matrix(IReadOnlyList<EnvironmentDefinition> environments)
    {
        var hidden = catalog.HiddenNames();
        return VersionMatrix.Build(environments
            .Select(e => (e.Id, (IReadOnlyDictionary<string, ServiceState>)(GetVersions(e)?.Services ?? [])
                .Where(s => !hidden.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value)))
            .ToList(), List(environments));
    }

    /// <summary>Looks for new versions in each environment, then compares the releases that are still settling.</summary>
    public async Task<ReleaseCheck> CheckAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken);
        try
        {
            var covered = environments.Where(telemetry.Covers).ToList();
            var detected = await Task.WhenAll(covered.Select(e => DetectAsync(e, cancellationToken)));

            using var gate = new SemaphoreSlim(Parallel);
            var now = time.GetUtcNow();
            var evaluated = await Task.WhenAll(List(covered).Where(r => ReleaseAnalyzer.IsDue(r, now)).Select(async release =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    return await EvaluateAsync(release, covered.First(e => e.Id == release.EnvironmentId), cancellationToken);
                }
                finally
                {
                    gate.Release();
                }
            }));

            foreach (var old in documents.All<Release>(Releases).Where(r => now - r.DetectedAt > Retention))
                documents.Delete(Releases, Key(old.Id));
            return new ReleaseCheck(detected.SelectMany(d => d.New).ToList(), evaluated,
                detected.SelectMany(d => d.BlindSpots).ToList(), detected.SelectMany(d => d.Commands).Distinct().ToList());
        }
        finally
        {
            _checking.Release();
            Changed?.Invoke();
        }
    }

    private async Task<(IReadOnlyList<Release> New, IReadOnlyList<BlindSpot> BlindSpots, IReadOnlyList<string> Commands)> DetectAsync(
        EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        var result = await telemetry.GetVersionsAsync(environment, Lookback, cancellationToken);
        var hidden = catalog.HiddenNames();
        // The same service can report to more than one telemetry resource.
        var observed = result.Value
            .Where(o => o.Service.Length > 0 && !hidden.Contains(o.Service))
            .GroupBy(o => (Service: o.Service.ToLowerInvariant(), o.Version))
            .Select(g => new VersionObservation(g.First().Service, g.Key.Version, g.Min(o => o.FirstSeen), g.Max(o => o.LastSeen), g.Sum(o => o.Requests), g.Sum(o => o.RecentRequests)))
            .ToList();
        if (observed.Count == 0)
            return ([], result.BlindSpots, result.Commands);

        var now = time.GetUtcNow();
        var before = GetVersions(environment);
        var versioned = observed.Where(o => o.Version.Length > 0).ToList();
        var (found, state) = VersionTracker.Detect(versioned, before?.Services ?? [], now, now - Lookback);
        var existing = documents.All<Release>(Releases).Where(r => r.EnvironmentId == environment.Id).ToList();
        var added = new List<Release>();
        foreach (var d in found)
        {
            // Guard against seeing the same release twice (e.g. the state was lost).
            if (existing.Any(r => r.Service.Equals(d.Service, StringComparison.OrdinalIgnoreCase) && r.Version == d.Version && (r.DetectedAt - d.DetectedAt).Duration() < TimeSpan.FromMinutes(30)))
                continue;
            var release = new Release
            {
                EnvironmentId = environment.Id,
                EnvironmentName = environment.Name,
                Service = d.Service,
                Version = d.Version,
                PreviousVersion = d.PreviousVersion,
                DetectedAt = d.DetectedAt,
                IsRollback = d.IsRollback,
            };
            documents.Set(Releases, Key(release.Id), release);
            added.Add(release);
        }
        documents.Set(Versions, environment.Id.ToString("N"), new EnvironmentVersions
        {
            Services = state,
            Unversioned = observed.Select(o => o.Service).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(s => versioned.All(o => !o.Service.Equals(s, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            CheckedAt = now,
        });
        return (added, result.BlindSpots, result.Commands);
    }

    /// <summary>Compares the hour before the release (old version) with up to an hour after (new version) and saves the verdict.</summary>
    public async Task<Release> EvaluateAsync(Release release, EnvironmentDefinition environment, CancellationToken cancellationToken)
    {
        var window = ReleaseWindow.For(release, time.GetUtcNow());
        var result = await telemetry.GetReleaseMeasurementAsync(environment, window, cancellationToken);
        var metrics = ReleaseAnalyzer.Combine(result.Value, window);
        var now = time.GetUtcNow();
        return Update(release, r =>
        {
            r.EnvironmentName = environment.Name;
            r.LastChecked = now;
            r.Commands = [.. result.Commands];
            r.BlindSpots = [.. result.BlindSpots];
            // No requests seen and something unread: that's not "no traffic", so keep the last verdict.
            if (result.BlindSpots.Count > 0 && metrics.After.Requests == 0)
            {
                r.Problem = result.BlindSpots[0].Explanation ?? new Explanation("releases.telemetry-unread", "Telemetry couldn't be read",
                    $"{result.BlindSpots[0].What}: {result.BlindSpots[0].Reason}", ["Check you have Reader (or Monitoring Reader) on the environment's telemetry resources.", "Check they still exist."],
                    result.Commands.FirstOrDefault());
                return;
            }
            r.Problem = null;
            r.Metrics = metrics;
            (r.Status, r.Regressions) = ReleaseAnalyzer.Evaluate(metrics, now - r.DetectedAt);
        });
    }

    /// <summary>What went into the release, from its service's repository in the catalogue. Read once and kept.</summary>
    public async Task<ChangesResult> LoadChangesAsync(Release release, bool refresh, CancellationToken cancellationToken)
    {
        if (release.Changes is not null && !refresh)
            return new ChangesResult(release, null);
        var repository = catalog.Find(release.Service)?.Repository;
        if (_ci.FirstOrDefault(p => p.Reads(repository)) is not { } provider)
        {
            return new ChangesResult(release, null, _ci.Count == 0
                ? "No enabled plugin reads builds and commits."
                : string.IsNullOrWhiteSpace(repository)
                    ? $"Add {release.Service}'s repository to the service catalogue to see what went into this release, e.g. {_ci[0].ExampleUrl}."
                    : $"The repository for {release.Service} in the service catalogue isn't one the app can read ({string.Join(", ", _ci.Select(p => $"{p.Name}: {p.ExampleUrl}"))}).");
        }
        try
        {
            var changes = await provider.GetChangesAsync(repository!, release.Version, release.PreviousVersion, cancellationToken);
            return new ChangesResult(Update(release, r => r.Changes = changes), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ChangesResult(release, explanations.Explain(ex, $"Reading {provider.Name}"));
        }
    }

    // ---- Deployments the hosting platform recorded ----

    /// <summary>
    /// Deployments since the time (14 days at most), newest first. Kept for five minutes, as several pages ask at once.
    /// </summary>
    public async Task<Gathered<AppDeployment>> DeploymentsAsync(IReadOnlyList<EnvironmentDefinition> environments, DateTimeOffset since, bool refresh, CancellationToken cancellationToken)
    {
        var covered = environments.Where(e => _histories.Any(h => e.ScopesFor(h.Provider).Count > 0)).ToList();
        var all = await Task.WhenAll(covered.Select(e => CachedAsync(e, refresh))).WaitAsync(cancellationToken);
        return new Gathered<AppDeployment>(all.SelectMany(a => a.Items).Where(d => d.At >= since).OrderByDescending(d => d.At).ToList(),
            all.SelectMany(a => a.BlindSpots).ToList(), all.SelectMany(a => a.Commands).Distinct().ToList());
    }

    public Task<DeploymentFailure>? ExplainAsync(AppDeployment deployment, CancellationToken cancellationToken) =>
        _histories.FirstOrDefault(h => h.Provider == deployment.Provider)?.ExplainAsync(deployment, cancellationToken);

    private Task<Gathered<AppDeployment>> CachedAsync(EnvironmentDefinition environment, bool refresh)
    {
        var now = time.GetUtcNow();
        var scopes = $"{environment.Name}|{string.Join('|', environment.Scopes.Select(s => s.Id))}";
        // Shared between callers, so one page leaving doesn't cancel it for the others.
        bool Fresh((DateTimeOffset At, string Scopes, Task<Gathered<AppDeployment>> Load) e) =>
            e.Scopes == scopes && (!e.Load.IsCompleted
                || !refresh && e.Load.IsCompletedSuccessfully && now - e.At < TimeSpan.FromMinutes(e.Load.Result.BlindSpots.Count == 0 ? 5 : 1));
        lock (_deployments)
        {
            if (_deployments.TryGetValue(environment.Id, out var entry) && Fresh(entry))
                return entry.Load;
            var load = ReadDeploymentsAsync(environment, now - DeploymentHistory);
            _deployments[environment.Id] = (now, scopes, load);
            return load;
        }
    }

    private async Task<Gathered<AppDeployment>> ReadDeploymentsAsync(EnvironmentDefinition environment, DateTimeOffset since)
    {
        await Task.Yield();
        var read = await ProviderFanOut.ListAsync<IDeploymentHistoryProvider, AppDeployment>([environment], _histories, h => h.Provider, h => h.SourceName, "deployment history",
            (h, scopes, ct) => h.ListAsync(scopes, since, ct), (d, e) => d with { EnvironmentName = e.Name }, explanations, CancellationToken.None);

        // What started each build: the platform's own "author" is often just the pipeline's identity. Looked up once each.
        var builds = read.Items.Select(d => d.Build).OfType<BuildReference>().Distinct().Where(b => !_triggers.ContainsKey(b)).ToList();
        var problems = new ConcurrentBag<BlindSpot>();
        using var gate = new SemaphoreSlim(Parallel);
        await Task.WhenAll(builds.Select(async build =>
        {
            if (_ci.FirstOrDefault(p => p.Reads(build)) is not { } provider)
                return;
            await gate.WaitAsync();
            try
            {
                if (problems.IsEmpty && await provider.GetTriggerAsync(build, CancellationToken.None) is { } trigger)
                    _triggers[build] = trigger;
            }
            catch (Exception ex)
            {
                var why = explanations.Explain(ex, $"Reading builds from {provider.Name}");
                problems.Add(new BlindSpot(provider.Name, $"{environment.Name}: what started its builds", why.Summary, why));
            }
            finally
            {
                gate.Release();
            }
        }));
        return read with
        {
            Items = read.Items.Select(d => d.Build is { } b && _triggers.TryGetValue(b, out var t) ? d with { StartedBy = t.Describe() } : d).ToList(),
            BlindSpots = [.. read.BlindSpots, .. problems.Take(1)],
        };
    }

    /// <summary>Applies a change to the stored release, so a comparison and a page loading its commits don't undo each other.</summary>
    private Release Update(Release release, Action<Release> change)
    {
        lock (_saving)
        {
            var current = Get(release.Id) ?? release;
            change(current);
            documents.Set(Releases, Key(current.Id), current);
            return current;
        }
    }

    private static string Key(Guid id) => id.ToString("N");
}
