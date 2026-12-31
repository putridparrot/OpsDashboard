using System.Diagnostics;
using System.Net.Sockets;
using OpsDashboard.Core.Catalog;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Monitoring;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Health;

public enum HealthState
{
    Healthy,
    Degraded,
    Unhealthy,
    Unreachable,
}

/// <summary>One call to a service's health endpoint.</summary>
public sealed record HealthCheckResult(string ServiceName, string EnvironmentName, string Url, HealthState State, DateTimeOffset CheckedAt)
{
    public int? StatusCode { get; init; }
    public double Milliseconds { get; init; }
    public string? Detail { get; init; }

    /// <summary>What a CDN or proxy in front of the service says about this answer; null when there was none, or no plugin knows it.</summary>
    public EdgeAnswer? Edge { get; init; }

    /// <summary>Failures in a row, including this one (0 when healthy).</summary>
    public int Streak { get; init; }

    /// <summary>When the current failing streak began.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    public string Key => $"{EnvironmentName}|{Url}".ToLowerInvariant();
}

public static class HealthCheckRules
{
    /// <summary>Failures in a row before it's a finding, so one dropped request doesn't alert anyone.</summary>
    public const int FailuresBeforeFinding = 2;

    /// <summary>
    /// Judges a response. 2xx is healthy unless the body says "Degraded" (ASP.NET Core health checks answer 200 for
    /// degraded); 3xx usually means a sign-in redirect, so degraded; anything else unhealthy.
    /// </summary>
    public static (HealthState State, string? Detail) Judge(int statusCode, string body)
    {
        var snippet = body.Length > 160 ? body[..160] + "…" : body;
        return statusCode switch
        {
            >= 200 and < 300 when body.Contains("Degraded", StringComparison.OrdinalIgnoreCase) => (HealthState.Degraded, snippet),
            >= 200 and < 300 => (HealthState.Healthy, null),
            >= 300 and < 400 => (HealthState.Degraded, "Redirects (often to a sign-in page): point the check at an endpoint that answers directly."),
            _ => (HealthState.Unhealthy, $"{statusCode}{(snippet.Length > 0 ? $": {snippet}" : "")}"),
        };
    }

    /// <summary>
    /// Every check failed to connect: almost certainly this machine's network (VPN off), not every service down at once.
    /// Then it's a blind spot, not a pile of findings.
    /// </summary>
    public static bool AllUnreachable(IReadOnlyList<HealthCheckResult> results) =>
        results.Count > 1 && results.All(r => r.State == HealthState.Unreachable);

    /// <summary>Carries the failing streak on from the previous result; a network outage on this machine neither adds to nor clears it.</summary>
    public static HealthCheckResult WithStreak(HealthCheckResult result, HealthCheckResult? previous, bool networkDown)
    {
        if (networkDown)
            return result with { Streak = previous?.Streak ?? 0, FailingSince = previous?.FailingSince };
        if (result.State == HealthState.Healthy)
            return result with { Streak = 0, FailingSince = null };
        var streak = (previous?.Streak ?? 0) + 1;
        return result with { Streak = streak, FailingSince = streak == 1 ? result.CheckedAt : previous?.FailingSince ?? result.CheckedAt };
    }

    /// <summary>"environment | URL" per line, as typed on a service's panel. Only http(s) URLs without credentials, and environments that exist.</summary>
    public static (List<HealthCheckTarget> Targets, List<string> Errors) ParseTargets(string? text, IReadOnlyList<string> environments)
    {
        var targets = new List<HealthCheckTarget>();
        var errors = new List<string>();
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
            {
                errors.Add($"\"{line}\": write it as environment | URL.");
                continue;
            }
            var environment = environments.FirstOrDefault(e => e.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
            if (environment is null)
                errors.Add($"\"{parts[0]}\" isn't one of your environments.");
            else if (!Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                errors.Add($"\"{parts[1]}\" isn't an http or https URL.");
            else if (!string.IsNullOrEmpty(uri.UserInfo))
                errors.Add($"\"{parts[1]}\": leave credentials out of the URL; health checks are called without them.");
            else
                targets.Add(new HealthCheckTarget(environment, uri.ToString()));
        }
        return (targets.DistinctBy(t => $"{t.EnvironmentName}|{t.Url}".ToLowerInvariant()).ToList(), errors);
    }

    public static FindingReport? Finding(HealthCheckResult r)
    {
        if (r.State == HealthState.Healthy || r.Streak < FailuresBeforeFinding)
            return null;
        var what = r.State switch
        {
            HealthState.Degraded => "reports degraded",
            HealthState.Unreachable => "can't be reached",
            _ => "is failing",
        };
        return new FindingReport($"health-check|{r.Key}", r.State == HealthState.Degraded ? Severity.Warning : Severity.Error,
            $"{r.ServiceName} ({r.EnvironmentName}) health check {what}",
            $"{r.Url}: {r.Detail ?? r.State.ToString()}. Failing {r.Streak} checks in a row, since {r.FailingSince?.ToLocalTime():dd MMM HH:mm}.{(r.Edge is { } edge ? $" {edge.Summary}" : "")}")
        {
            EnvironmentName = r.EnvironmentName,
            Evidence = [new EvidenceLink("The service on the services map", $"services?select={Uri.EscapeDataString(r.ServiceName)}"), new EvidenceLink("Call it yourself", Command: $"curl -i --max-time 10 \"{r.Url}\"")],
        };
    }
}

/// <summary>
/// Calls the health endpoints listed in the service catalogue (GET, no credentials, cookies or redirects) and keeps each
/// one's latest result and failing streak on this machine.
/// </summary>
public sealed class HttpHealthCheckService(ServiceCatalogService catalog, DocumentStore store, TimeProvider time, IEnumerable<IEdgeDetector>? edges = null)
{
    private const string Collection = "health-checks";
    private const int Parallel = 8;
    private readonly IReadOnlyList<IEdgeDetector> _edges = edges?.ToList() ?? [];

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public event Action? Changed;

    public bool HasTargets => Targets(null).Count > 0;

    public IReadOnlyList<HealthCheckResult> Latest() => store.All<HealthCheckResult>(Collection);

    public IReadOnlyList<HealthCheckResult> ForService(ServiceInfo service) =>
        Latest().Where(r => service.Matches(r.ServiceName)).OrderBy(r => r.EnvironmentName).ToList();

    /// <summary>The catalogue's health endpoints (hidden services left out), in these environments, or all.</summary>
    public IReadOnlyList<(string Service, HealthCheckTarget Target)> Targets(IReadOnlyCollection<string>? environmentNames) =>
        catalog.All()
            .Where(s => !catalog.IsHidden(s.Name))
            .SelectMany(s => s.HealthChecks.Select(h => (Service: s.Name, Target: h)))
            .Where(x => Uri.TryCreate(x.Target.Url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
            .Where(x => environmentNames is null || environmentNames.Contains(x.Target.EnvironmentName, StringComparer.OrdinalIgnoreCase))
            .ToList();

    public Task<IReadOnlyList<HealthCheckResult>> CheckAsync(IReadOnlyCollection<string>? environmentNames, CancellationToken cancellationToken) =>
        CheckAsync(Targets(environmentNames), cancellationToken);

    /// <summary>Calls one service's endpoints now (the "Check now" on its panel).</summary>
    public Task<IReadOnlyList<HealthCheckResult>> CheckServiceAsync(ServiceInfo service, CancellationToken cancellationToken) =>
        CheckAsync(service.HealthChecks.Select(h => (service.Name, h)).Where(x => Uri.TryCreate(x.h.Url, UriKind.Absolute, out _)).ToList(), cancellationToken);

    private async Task<IReadOnlyList<HealthCheckResult>> CheckAsync(IReadOnlyList<(string Service, HealthCheckTarget Target)> targets, CancellationToken cancellationToken)
    {
        var previous = Latest().ToDictionary(r => r.Key);
        using var gate = new SemaphoreSlim(Parallel);
        var results = await Task.WhenAll(targets.Select(async t =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await CallAsync(t.Service, t.Target, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }));

        var networkDown = HealthCheckRules.AllUnreachable(results);
        var withStreaks = results.Select(r => HealthCheckRules.WithStreak(r, previous.GetValueOrDefault(r.Key), networkDown)).ToList();
        foreach (var r in withStreaks)
            store.Set(Collection, r.Key, r);
        // Forget endpoints no longer in the catalogue.
        var current = Targets(null).Select(t => new HealthCheckResult(t.Service, t.Target.EnvironmentName, t.Target.Url, HealthState.Healthy, default).Key).ToHashSet();
        foreach (var gone in previous.Keys.Where(k => !current.Contains(k)))
            store.Delete(Collection, gone);
        Changed?.Invoke();
        return withStreaks;
    }

    private async Task<HealthCheckResult> CallAsync(string service, HealthCheckTarget target, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target.Url);
            using var response = await Http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var (state, detail) = HealthCheckRules.Judge((int)response.StatusCode, body.Trim());
            var headers = response.Headers.Concat(response.Content.Headers)
                .GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.SelectMany(h => h.Value)), StringComparer.OrdinalIgnoreCase);
            return new HealthCheckResult(service, target.EnvironmentName, target.Url, state, now)
            {
                StatusCode = (int)response.StatusCode, Milliseconds = Math.Round(stopwatch.Elapsed.TotalMilliseconds), Detail = detail,
                Edge = _edges.Select(e => e.Read((int)response.StatusCode, headers, body)).FirstOrDefault(e => e is not null),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var reason = ex switch
            {
                TaskCanceledException => "timed out after 10 s",
                HttpRequestException { InnerException: SocketException s } => s.SocketErrorCode == SocketError.HostNotFound ? "host not found (private DNS? VPN?)" : $"can't connect ({s.SocketErrorCode})",
                _ => ex.InnerException?.Message.Split('\n')[0] ?? ex.Message.Split('\n')[0],
            };
            return new HealthCheckResult(service, target.EnvironmentName, target.Url, HealthState.Unreachable, now)
            {
                Milliseconds = Math.Round(stopwatch.Elapsed.TotalMilliseconds), Detail = reason,
            };
        }
    }
}

/// <summary>Calls every health endpoint in the service catalogue and raises a finding for each failing twice in a row.</summary>
public sealed class HttpHealthCheck(HttpHealthCheckService checks) : IMonitorTask
{
    public string Id => "health.endpoints";

    public string Name => "Health endpoints";

    public string Description =>
        "Calls each health URL in the service catalogue (GET, no credentials) and raises a finding when one fails twice in a row. Catches " +
        "services that are down but sending no telemetry. If nothing can be reached at all, that's a blind spot (probably the VPN).";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var names = context.Environments.Select(e => e.Name).ToList();
        var results = await checks.CheckAsync(names, cancellationToken);
        if (HealthCheckRules.AllUnreachable(results))
        {
            return new MonitorResult([], [new BlindSpot("Health endpoints", "every health endpoint",
                $"None of the {results.Count} endpoints could be reached from this machine ({results[0].Detail}). Connected to the VPN?")]);
        }
        return new MonitorResult(results.Select(HealthCheckRules.Finding).OfType<FindingReport>().ToList(), []);
    }
}
