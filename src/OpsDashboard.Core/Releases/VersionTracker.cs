namespace OpsDashboard.Core.Releases;

/// <summary>What was known about a service at the last check.</summary>
/// <param name="Current">The version it was running.</param>
/// <param name="Versions">Versions seen so far, oldest first: one that keeps running next to the current one isn't new again.</param>
public sealed record ServiceState(string Current, IReadOnlyList<string> Versions);

/// <summary>Turns "which versions of each service sent telemetry, and when" into releases. Pure, so it is unit tested.</summary>
public static class VersionTracker
{
    private const int VersionsKept = 50;

    /// <summary>
    /// A version already running when the lookback window opens shows its first request soon after the start: when it
    /// shipped is unknown, so it isn't a release.
    /// </summary>
    private static readonly TimeSpan WindowEdge = TimeSpan.FromHours(1);

    /// <summary>The version a service is running now: the one serving most recent traffic, or failing that the one seen last.</summary>
    public static string Current(IReadOnlyCollection<VersionObservation> versions) =>
        versions.Any(v => v.RecentRequests > 0)
            ? versions.MaxBy(v => v.RecentRequests)!.Version
            : versions.MaxBy(v => v.LastSeen)!.Version;

    /// <param name="observed">Versions seen per service in the lookback window.</param>
    /// <param name="known">Each service's state at the last check; empty on the first check.</param>
    /// <param name="windowStart">Where the lookback window starts.</param>
    /// <returns>Releases since the last check, oldest first, and each service's new state.</returns>
    public static (IReadOnlyList<DetectedRelease> Releases, Dictionary<string, ServiceState> State) Detect(
        IReadOnlyList<VersionObservation> observed, IReadOnlyDictionary<string, ServiceState> known, DateTimeOffset now, DateTimeOffset windowStart)
    {
        var releases = new List<DetectedRelease>();
        var state = new Dictionary<string, ServiceState>(known, StringComparer.OrdinalIgnoreCase);
        bool AppearedInside(VersionObservation v) => v.FirstSeen > windowStart + WindowEdge;

        foreach (var service in observed.GroupBy(o => o.Service, StringComparer.OrdinalIgnoreCase))
        {
            var versions = service.OrderBy(v => v.FirstSeen).ToList();
            var serving = Current(versions);

            if (!state.TryGetValue(service.Key, out var was))
            {
                // First look at this service: every version that appeared after the oldest one in the window is a
                // release we can still compare. The oldest predates the window, so when it shipped is unknown.
                for (var i = 1; i < versions.Count; i++)
                {
                    if (AppearedInside(versions[i]))
                        releases.Add(new DetectedRelease(service.Key, versions[i].Version, versions[i - 1].Version, versions[i].FirstSeen, false));
                }
                state[service.Key] = new ServiceState(serving, versions.Select(v => v.Version).TakeLast(VersionsKept).ToList());
                continue;
            }

            // Versions that first appeared since the last check, in order. Usually one, but two deploys between
            // checks, or a canary next to the current version, show up here too.
            var previous = was.Current;
            var unseen = versions.Where(v => !was.Versions.Contains(v.Version)).ToList();
            foreach (var version in unseen.Where(AppearedInside))
            {
                releases.Add(new DetectedRelease(service.Key, version.Version, previous, version.FirstSeen, false));
                previous = version.Version;
            }

            // Now running an older version than at the last check: a rollback (or a slot swap back). A newer version
            // taking over (a canary promoted) was already recorded when it first appeared. While both still serve much
            // the same traffic (a canary, a slow rollout) nothing is decided yet, so the current version stays as it was.
            var current = serving;
            var versionsSeen = was.Versions.ToList();
            var isOlder = versionsSeen.IndexOf(serving) is var index and >= 0 && index < versionsSeen.IndexOf(was.Current);
            if (isOlder && versions.FirstOrDefault(v => v.Version == was.Current) is { } replaced)
            {
                if (replaced.RecentRequests * 4 <= versions.First(v => v.Version == serving).RecentRequests)
                    releases.Add(new DetectedRelease(service.Key, serving, previous, now, true));
                else
                    current = was.Current;
            }
            state[service.Key] = new ServiceState(current, versionsSeen.Concat(unseen.Select(v => v.Version)).TakeLast(VersionsKept).ToList());
        }
        return (releases.OrderBy(r => r.DetectedAt).ToList(), state);
    }
}

/// <summary>One service's version in one environment.</summary>
/// <param name="Differs">It isn't the version most of the row runs.</param>
public sealed record VersionCell(string Version, Release? Release, bool Differs);

public sealed record VersionRow(string Service, IReadOnlyDictionary<Guid, VersionCell> Cells);

/// <summary>What runs where: services down, environments across.</summary>
public static class VersionMatrix
{
    public static IReadOnlyList<VersionRow> Build(IReadOnlyList<(Guid EnvironmentId, IReadOnlyDictionary<string, ServiceState> Services)> environments, IReadOnlyList<Release> releases) =>
        environments
            .SelectMany(e => e.Services.Select(s => (e.EnvironmentId, Service: s.Key, Version: s.Value.Current)))
            .GroupBy(x => x.Service, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(row =>
            {
                // A version most environments share is the usual one; with no majority, every differing cell is marked.
                var usual = row.GroupBy(x => x.Version).FirstOrDefault(g => g.Count() * 2 > row.Count())?.Key;
                return new VersionRow(row.Key, row.ToDictionary(x => x.EnvironmentId, x => new VersionCell(x.Version,
                    releases.Where(r => r.EnvironmentId == x.EnvironmentId && r.Version == x.Version && r.Service.Equals(row.Key, StringComparison.OrdinalIgnoreCase))
                        .MaxBy(r => r.DetectedAt),
                    x.Version != usual)));
            })
            .ToList();
}
