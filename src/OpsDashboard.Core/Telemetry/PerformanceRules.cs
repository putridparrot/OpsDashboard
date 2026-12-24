using System.Globalization;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

public enum PerfKind
{
    Dependency,
    Request,
}

/// <summary>Calls in one window: how many, how long (ms) and how many failed.</summary>
public sealed record PerfStats(long Count, double P50, double P95, long Failed)
{
    public double FailureRate => Count == 0 ? 0 : (double)Failed / Count;
}

/// <summary>
/// One row of the KQL result: a group's stats for one window ("recent" or "base"). <see cref="Type"/> is the
/// dependency type ("" for requests); <see cref="Target"/> is the dependency target or the request's operation name.
/// </summary>
public sealed record PerfRow(string Period, PerfKind Kind, string Role, string Type, string Target, long Count, double P50, double P95, long Failed, string? ResourceId = null);

/// <summary>A group of calls (dependencies by role, type and target; requests by role and operation) in both windows.</summary>
public sealed record PerfGroup
{
    public required PerfKind Kind { get; init; }
    public required string Role { get; init; }
    public string Type { get; init; } = "";
    public required string Target { get; init; }
    public PerfStats? Recent { get; init; }
    public PerfStats? Baseline { get; init; }

    /// <summary>The App Insights resource it came from, to drill into.</summary>
    public string? ResourceId { get; init; }

    public string Key => $"{Kind}|{Role}|{Type}|{Target}";
}

/// <summary>Thresholds for a slowdown. The defaults match the monitor task's.</summary>
public sealed record PerformanceOptions
{
    /// <summary>Calls in the last 24 hours before a group is judged at all.</summary>
    public long MinRecentCalls { get; init; } = 50;

    /// <summary>Calls in the 7 days before that, so the baseline means something.</summary>
    public long MinBaselineCalls { get; init; } = 100;

    /// <summary>Now at least this many times the baseline...</summary>
    public double Ratio { get; init; } = 1.5;

    /// <summary>...and at least this many ms slower, so 4 ms → 8 ms doesn't count.</summary>
    public double MinIncreaseMs { get; init; } = 100;

    public double ErrorRatio { get; init; } = 3;

    public double ErrorIncreaseMs { get; init; } = 500;
}

/// <summary>A group that got slower: which percentile, by how much, and a plain-English line about it.</summary>
public sealed record Slowdown
{
    public required PerfGroup Group { get; init; }
    public required Severity Severity { get; init; }

    /// <summary>"P95" or "P50": the one that got worse by more.</summary>
    public required string Metric { get; init; }
    public required double Ratio { get; init; }
    public required double IncreaseMs { get; init; }
    public required string Explanation { get; init; }

    public PerfStats Recent => Group.Recent!;
    public PerfStats Baseline => Group.Baseline!;

    /// <summary>Change in failure rate, in percentage points (positive is worse).</summary>
    public double FailureRateChange => (Recent.FailureRate - Baseline.FailureRate) * 100;
}

/// <summary>
/// The app's own version of App Insights' "degradation in dependency duration / server response time" detections:
/// the last 24 hours against the 7 days before, per group, by rules.
/// </summary>
public static class PerformanceRules
{
    public const string RecentPeriod = "recent";
    public const string BasePeriod = "base";

    /// <summary>Recent and base rows of the same group put side by side. A group seen in several resources keeps the busiest.</summary>
    public static List<PerfGroup> Pivot(IEnumerable<PerfRow> rows) =>
        rows.GroupBy(r => (r.Kind, r.Role, r.Type, r.Target, r.ResourceId))
            .Select(g =>
            {
                var recent = g.FirstOrDefault(r => string.Equals(r.Period, RecentPeriod, StringComparison.OrdinalIgnoreCase));
                var base_ = g.FirstOrDefault(r => string.Equals(r.Period, BasePeriod, StringComparison.OrdinalIgnoreCase));
                return new PerfGroup
                {
                    Kind = g.Key.Kind,
                    Role = g.Key.Role,
                    Type = g.Key.Type,
                    Target = g.Key.Target,
                    ResourceId = g.Key.ResourceId,
                    Recent = recent is null ? null : new PerfStats(recent.Count, recent.P50, recent.P95, recent.Failed),
                    Baseline = base_ is null ? null : new PerfStats(base_.Count, base_.P50, base_.P95, base_.Failed),
                };
            })
            .GroupBy(g => g.Key)
            .Select(g => g.MaxBy(x => (x.Recent?.Count ?? 0) + (x.Baseline?.Count ?? 0))!)
            .ToList();

    /// <summary>A slowdown if there's enough traffic in both windows and P95 or P50 rose by the ratio and the minimum increase; otherwise null.</summary>
    public static Slowdown? Evaluate(PerfGroup group, PerformanceOptions? options = null)
    {
        var o = options ?? new PerformanceOptions();
        if (group.Recent is not { } now || group.Baseline is not { } before || now.Count < o.MinRecentCalls || before.Count < o.MinBaselineCalls)
        {
            return null;
        }
        var p95 = Change(now.P95, before.P95);
        var p50 = Change(now.P50, before.P50);
        bool Slower((double Ratio, double Increase) c) => c.Ratio >= o.Ratio && c.Increase >= o.MinIncreaseMs;
        bool Bad((double Ratio, double Increase) c) => c.Ratio >= o.ErrorRatio && c.Increase >= o.ErrorIncreaseMs;

        var p95Slower = Slower(p95);
        var p50Slower = Slower(p50);
        if (!p95Slower && !p50Slower)
        {
            return null;
        }
        // Lead with the one that qualifies and grew more; P95 on a tie, as that's what users feel.
        var leadP95 = p95Slower && (!p50Slower || p95.Ratio >= p50.Ratio);
        var lead = leadP95 ? p95 : p50;
        var severity = (p95Slower && Bad(p95)) || (p50Slower && Bad(p50)) ? Severity.Error : Severity.Warning;
        var slowdown = new Slowdown
        {
            Group = group,
            Severity = severity,
            Metric = leadP95 ? "P95" : "P50",
            Ratio = lead.Ratio,
            IncreaseMs = lead.Increase,
            Explanation = "",
        };
        return slowdown with { Explanation = Explain(slowdown, alsoOther: leadP95 ? p50Slower : p95Slower) };
    }

    /// <summary>Every slowdown, worst first (severity, then how many times slower, then busiest).</summary>
    public static List<Slowdown> Find(IEnumerable<PerfGroup> groups, PerformanceOptions? options = null) =>
        groups.Select(g => Evaluate(g, options)).OfType<Slowdown>()
            .OrderByDescending(s => s.Severity).ThenByDescending(s => s.Ratio).ThenByDescending(s => s.Recent.Count)
            .ToList();

    // A zero-ms baseline (cached or in-process calls) would make any ratio infinite, so treat it as 1 ms.
    private static (double Ratio, double Increase) Change(double now, double before) => (now / Math.Max(before, 1), now - before);

    /// <summary>
    /// "Calls from orders-api to SQL sql-x.database.windows.net: P95 1.9 s, up from 420 ms over the last 7 days (4.5×),
    /// 12,400 calls in the last 24 hours."
    /// </summary>
    public static string Explain(Slowdown s, bool alsoOther = false)
    {
        var g = s.Group;
        var role = g.Role.Length > 0 ? g.Role : "an unnamed service";
        var subject = g.Kind == PerfKind.Dependency
            ? $"Calls from {role} to {(g.Type.Length > 0 ? g.Type + " " : "")}{g.Target}"
            : $"Requests to {role} {g.Target}";
        var (now, before) = s.Metric == "P95" ? (s.Recent.P95, s.Baseline.P95) : (s.Recent.P50, s.Baseline.P50);
        var text = $"{subject}: {s.Metric} {Ms(now)}, up from {Ms(before)} over the last 7 days ({Times(s.Ratio)}), {s.Recent.Count.ToString("N0", CultureInfo.InvariantCulture)} calls in the last 24 hours.";
        if (alsoOther)
        {
            var other = s.Metric == "P95" ? "P50" : "P95";
            var (n2, b2) = other == "P95" ? (s.Recent.P95, s.Baseline.P95) : (s.Recent.P50, s.Baseline.P50);
            text += $" {other} is up too: {Ms(b2)} → {Ms(n2)}.";
        }
        if (FailureNote(s.Baseline, s.Recent) is { } failures)
        {
            text += " " + failures;
        }
        return text;
    }

    /// <summary>A sentence when the failure rate moved noticeably (at least 1 point and half as much again), else null.</summary>
    public static string? FailureNote(PerfStats before, PerfStats now)
    {
        var change = (now.FailureRate - before.FailureRate) * 100;
        if (Math.Abs(change) < 1 || (change > 0 ? now.FailureRate < before.FailureRate * 1.5 : before.FailureRate < now.FailureRate * 1.5))
        {
            return null;
        }
        return change > 0
            ? $"Failures are up too: {Percent(now.FailureRate)}, from {Percent(before.FailureRate)}."
            : $"Failures are down: {Percent(now.FailureRate)}, from {Percent(before.FailureRate)}.";
    }

    /// <summary>What a slowdown of this kind usually comes from: a starting point, not a diagnosis.</summary>
    public static string Hint(Slowdown s)
    {
        if (s.Group.Kind == PerfKind.Request)
        {
            return "A slower operation is usually slower calls underneath it: look at its slowest requests to see which dependency takes the time, and check the Slowdowns list for that dependency too. Otherwise a deployment, more load, or CPU or memory pressure on the service.";
        }
        var type = s.Group.Type.ToLowerInvariant();
        var target = s.Group.Target.ToLowerInvariant();
        if (type.Contains("sql") || target.Contains("database.windows.net"))
        {
            return "Slower SQL is usually the database being busy (DTU or CPU near its limit), blocking or locks, a query plan that changed, or a new query without an index. Check the database's CPU and DTU, and Query Performance Insight or Query Store for the queries that got slower.";
        }
        if (type.Contains("redis") || target.Contains("redis.cache.windows.net"))
        {
            return "Slower Redis is usually high server load, big values, or the client's thread pool running short (timeouts mention busy worker threads).";
        }
        if (type.Contains("service bus") || type.Contains("servicebus") || target.Contains("servicebus.windows.net"))
        {
            return "Slower Service Bus calls usually mean throttling on the namespace, or large messages or batches.";
        }
        if (type.Contains("azure blob") || type.Contains("azure table") || type.Contains("azure queue") || target.Contains(".core.windows.net"))
        {
            return "Slower storage calls usually mean throttling (account or partition limits), larger blobs, or calls from further away.";
        }
        if (type.Contains("cosmos") || target.Contains("documents.azure.com"))
        {
            return "Slower Cosmos DB calls usually mean throttling (429s, RU limit) or cross-partition queries.";
        }
        if (type.Contains("http"))
        {
            return "A slower HTTP call is usually the service at the other end getting slower: if it's one of yours, check its own requests here. Otherwise more load, or network (DNS, private endpoint) delays.";
        }
        return "Check whether the thing being called got busier or slower itself, and whether a deployment went out around when it started.";
    }

    /// <summary>"perf|{env}|{role}|{kind}|{target-or-operation}", so a slowdown that carries on stays one open issue.</summary>
    public static string Fingerprint(string environment, Slowdown s) =>
        $"perf|{environment}|{s.Group.Role}|{s.Group.Kind.ToString().ToLowerInvariant()}|{s.Group.Target}";

    /// <summary>The Slowdowns page, opened on this one.</summary>
    public static string Href(string environment, PerfGroup g) =>
        $"/performance?env={Uri.EscapeDataString(environment)}&kind={g.Kind.ToString().ToLowerInvariant()}&role={Uri.EscapeDataString(g.Role)}" +
        (g.Type.Length > 0 ? $"&type={Uri.EscapeDataString(g.Type)}" : "") + $"&target={Uri.EscapeDataString(g.Target)}";

    /// <summary>Short title, e.g. "orders-api → SQL sql-x.database.windows.net".</summary>
    public static string Title(PerfGroup g) => g.Kind == PerfKind.Dependency
        ? $"{(g.Role.Length > 0 ? g.Role : "?")} → {(g.Type.Length > 0 ? g.Type + " " : "")}{g.Target}"
        : $"{(g.Role.Length > 0 ? g.Role : "?")} {g.Target}";

    /// <summary>420 → "420 ms", 1900 → "1.9 s", 12000 → "12 s", 150000 → "2.5 min".</summary>
    public static string Ms(double ms) => ms switch
    {
        < 1000 => $"{Math.Round(ms).ToString("0", CultureInfo.InvariantCulture)} ms",
        < 10_000 => $"{(ms / 1000).ToString("0.0", CultureInfo.InvariantCulture)} s",
        < 60_000 => $"{(ms / 1000).ToString("0", CultureInfo.InvariantCulture)} s",
        _ => $"{(ms / 60_000).ToString("0.0", CultureInfo.InvariantCulture)} min",
    };

    /// <summary>4.52 → "4.5×", 12.3 → "12×".</summary>
    public static string Times(double ratio) => ratio < 10
        ? $"{ratio.ToString("0.0", CultureInfo.InvariantCulture)}×"
        : $"{ratio.ToString("0", CultureInfo.InvariantCulture)}×";

    /// <summary>0.0312 → "3.1%", 0.0004 → "0.04%".</summary>
    public static string Percent(double rate) => rate switch
    {
        0 => "0%",
        < 0.001 => $"{(rate * 100).ToString("0.00", CultureInfo.InvariantCulture)}%",
        _ => $"{(rate * 100).ToString("0.#", CultureInfo.InvariantCulture)}%",
    };
}
