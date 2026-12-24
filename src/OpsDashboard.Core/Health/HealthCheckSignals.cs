using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Core.Health;

/// <summary>How long each health endpoint took to answer, from the "Health endpoints" check's latest calls (it makes none itself).</summary>
public sealed class HealthCheckSignals(HttpHealthCheckService checks, TimeProvider time) : ISignalSource
{
    public const string Latency = "health.latency";

    /// <summary>Older results are from before the app was last closed.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(20);

    public string Name => "Health endpoints";

    public IReadOnlyList<SignalMetric> Metrics { get; } =
    [
        new(Latency, "Health endpoint response time", "ms")
        {
            Description = "How long each health endpoint in the service catalogue took to answer, from this machine. Endpoints that don't answer have no value: the Health endpoints check raises those.",
            Suggestions =
            [
                new("Health endpoint slow", SignalCondition.Above, 2000) { Description = "Took over 2 seconds to answer: the service, or something its health check calls, is struggling." },
                new("Health endpoint got much slower", SignalCondition.IncreasedByPercent, 300)
                {
                    Description = "At least four times slower than a day ago.", WindowHours = 24,
                },
            ],
        },
    ];

    public Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderResult<IReadOnlyList<SignalSample>>(
            Samples(checks.Latest(), environments.Select(e => e.Name).ToList(), time.GetUtcNow()), []));

    public static IReadOnlyList<SignalSample> Samples(IEnumerable<HealthCheckResult> results, IReadOnlyCollection<string> environments, DateTimeOffset now) =>
        results
            .Where(r => r.State != HealthState.Unreachable && now - r.CheckedAt <= Fresh && environments.Contains(r.EnvironmentName, StringComparer.OrdinalIgnoreCase))
            .Select(r => new SignalSample(Latency, $"{r.ServiceName} {Short(r.Url)}", r.Milliseconds)
            {
                EnvironmentName = r.EnvironmentName,
                Href = $"services?select={Uri.EscapeDataString(r.ServiceName)}",
            })
            .ToList();

    private static string Short(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority + u.AbsolutePath : url;
}
