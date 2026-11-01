namespace OpsDashboard.Core.Services;

public sealed record Verdict(ServiceHealth Health, IReadOnlyList<string> Reasons);

/// <summary>Healthy / degraded / failing / silent for services and calls, with the reasons. Pure, so it's unit tested.</summary>
public static class ServiceRules
{
    public const double FailingRate = 0.10;
    public const double DegradedRate = 0.02;
    public const long MinimumFailures = 5;
    public const double SlowP95Ms = 2000;
    public const double SlowdownFactor = 2;
    public const double SlowdownFloorMs = 300;

    public static Verdict Judge(TrafficStats now, TrafficStats before)
    {
        if (now.Count == 0)
        {
            return before.Count > 0
                ? new Verdict(ServiceHealth.Silent, [$"no traffic now (had {before.Count:N0} before)"])
                : new Verdict(ServiceHealth.Idle, []);
        }

        var reasons = new List<string>();
        var health = ServiceHealth.Healthy;
        void Worse(ServiceHealth h) => health = h > health && h != ServiceHealth.Silent ? h : health;

        if (now.Failures >= MinimumFailures && now.FailureRate >= FailingRate)
        {
            Worse(ServiceHealth.Failing);
            reasons.Add($"{Percent(now.FailureRate)} failing{Was(before.Count > 0 ? Percent(before.FailureRate) : null)}");
        }
        else if (now.Failures >= MinimumFailures && now.FailureRate >= DegradedRate)
        {
            Worse(ServiceHealth.Degraded);
            reasons.Add($"{Percent(now.FailureRate)} failing{Was(before.Count > 0 ? Percent(before.FailureRate) : null)}");
        }

        if (now.P95Ms is { } p95)
        {
            var slowedDown = before.P95Ms is { } previous && previous > 0 && p95 >= SlowdownFloorMs && p95 >= previous * SlowdownFactor;
            if (p95 >= SlowP95Ms || slowedDown)
            {
                Worse(ServiceHealth.Degraded);
                reasons.Add($"p95 {Duration(p95)}{Was(before.P95Ms is { } b ? Duration(b) : null)}");
            }
        }

        return new Verdict(health, reasons);
    }

    public static Verdict Judge(ServiceNode node) => Judge(node.Now, node.Before);

    public static Verdict Judge(ServiceEdge edge) => Judge(edge.Now, edge.Before);

    public static string Percent(double rate) => rate >= 0.1 ? $"{rate:P0}" : $"{rate:P1}";

    public static string Duration(double ms) => ms >= 1000 ? $"{ms / 1000:0.#} s" : $"{ms:0} ms";

    public static string PerMinute(long count, TimeSpan window) =>
        window.TotalMinutes <= 0 ? $"{count}" : (count / window.TotalMinutes) switch
        {
            < 1 and > 0 => $"{count / window.TotalHours:0.#}/h",
            var rate => $"{rate:0.#}/min",
        };

    private static string Was(string? before) => before is null ? "" : $" (was {before})";
}

/// <summary>Combines maps from several telemetry sources or clouds: same id means the same service. Pure.</summary>
public static class ServiceMapMerge
{
    public static ServiceMap Merge(IReadOnlyList<ServiceMap> maps, TimeSpan window)
    {
        var nodes = maps.SelectMany(m => m.Nodes)
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Aggregate((a, b) => a with
            {
                Now = Add(a.Now, b.Now),
                Before = Add(a.Before, b.Before),
                Host = a.Host ?? b.Host,
                ResourceId = a.ResourceId ?? b.ResourceId,
                Instances = Math.Max(a.Instances, b.Instances),
                Kind = a.Kind == ServiceKind.External ? b.Kind : a.Kind,
                Origins = a.Origins.Concat(b.Origins).Distinct().ToList(),
                EnvironmentName = string.Join(", ", new[] { a.EnvironmentName, b.EnvironmentName }.Where(e => !string.IsNullOrEmpty(e)).Distinct()),
            }))
            .ToList();

        var edges = maps.SelectMany(m => m.Edges)
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Aggregate((a, b) => a with
            {
                Now = Add(a.Now, b.Now),
                Before = Add(a.Before, b.Before),
                FailureCodes = a.FailureCodes.Concat(b.FailureCodes).Distinct().Take(8).ToList(),
                SampleFailure = a.SampleFailure ?? b.SampleFailure,
                TraceCommand = a.TraceCommand ?? b.TraceCommand,
                Origins = a.Origins.Concat(b.Origins).Distinct().ToList(),
            }))
            .ToList();

        return new ServiceMap(nodes, edges, window)
        {
            Sources = maps.SelectMany(m => m.Sources).GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList(),
            Commands = maps.SelectMany(m => m.Commands).Distinct().ToList(),
        };
    }

    /// <summary>Counts add up; the merged p95 is the larger one (a safe over-estimate).</summary>
    public static TrafficStats Add(TrafficStats a, TrafficStats b) =>
        new(a.Count + b.Count, a.Failures + b.Failures,
            a.P95Ms is null ? b.P95Ms : b.P95Ms is null ? a.P95Ms : Math.Max(a.P95Ms.Value, b.P95Ms.Value));
}
