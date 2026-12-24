using System.Globalization;
using System.Text;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Investigation;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

/// <summary>
/// Rule-based analysis of one operation's calls: where the failure started, what was unusually slow,
/// how widespread it is and what changed beforehand. Pure, so it is unit tested.
/// </summary>
public static class CallAnalyzer
{
    // Durations this close to a common client timeout usually mean the call timed out.
    private static readonly double[] TimeoutSeconds = [5, 10, 15, 20, 30, 60, 100, 120, 180, 230, 240, 300];

    public static string BaselineKey(string itemType, string role, string name, string target) =>
        $"{itemType}|{role}|{name}|{target}".ToLowerInvariant();

    /// <summary>
    /// Where the failure most likely started: a failed dependency, exception or request that isn't just
    /// passing on a failure from one of its children. Dependencies win over exceptions (the exception is
    /// usually the app reacting to the failed call), then the earliest.
    /// </summary>
    public static CallRecord? FindRootCause(IReadOnlyList<CallRecord> calls)
    {
        var failed = calls.Where(c => c.Failed).ToList();
        if (failed.Count == 0)
            return calls.FirstOrDefault(c => c.IsErrorLog);
        var parentsOfFailures = failed.Select(c => c.ParentId).Where(p => p.Length > 0).ToHashSet();
        var origins = failed.Where(c => c.Id.Length == 0 || !parentsOfFailures.Contains(c.Id)).ToList();
        if (origins.Count == 0)
            origins = failed;
        return origins
            .OrderBy(c => c.ItemType switch { "dependency" => 0, "exception" => 1, "request" => 2, _ => 3 })
            .ThenBy(c => c.Timestamp)
            .First();
    }

    public static (IReadOnlyList<Clue> Clues, CallRecord? RootCause, string Summary) Analyze(
        IReadOnlyList<CallRecord> calls,
        IReadOnlyDictionary<string, CallBaseline> baselines,
        BlastRadius? spread,
        IReadOnlyList<ChangeEvent> changes,
        IReadOnlyList<InvestigationEvidence>? evidence = null)
    {
        evidence ??= [];
        var clues = new List<Clue>();
        var root = FindRootCause(calls);
        var request = calls.FirstOrDefault(c => c.ItemType == "request" && c.ParentId.Length == 0) ?? calls.FirstOrDefault(c => c.ItemType == "request");

        if (root is not null)
        {
            var detail = new List<string>();
            if (root.Detail.Length > 0)
                detail.Add(Truncate(root.Detail, 600));
            if (baselines.GetValueOrDefault(KeyOf(root)) is { Count: >= 20 } normal)
            {
                detail.Add(normal.FailurePct >= 20
                    ? $"This call fails often ({normal.FailurePct:0.#}% over 7 days), so it may be a known or harmless failure."
                    : $"Normally fails {normal.FailurePct:0.##}% of the time ({normal.Count:N0} calls over 7 days).");
            }
            if (LooksLikeTimeout(root.Duration) is { } timeout)
                detail.Add($"It took {FormatDuration(root.Duration)}, which matches a {timeout:0} s timeout.");
            clues.Add(new Clue(ClueKind.RootCause, root.Failed ? Severity.Error : Severity.Warning, $"Likely origin: {DescribeFailure(root)}")
            {
                Detail = string.Join("\n", detail),
                Call = root,
            });
        }

        foreach (var group in calls.Where(c => c.ItemType == "exception" && c != root).GroupBy(c => c.ProblemId.Length > 0 ? c.ProblemId : c.Name))
        {
            var first = group.First();
            clues.Add(new Clue(ClueKind.Exception, Severity.Warning, $"{(group.Count() > 1 ? $"{group.Count()} × " : "")}{first.Name} in {OrUnknown(first.Role)}")
            {
                Detail = Truncate(first.Detail, 400),
                Call = first,
            });
        }

        var errorLogs = calls.Where(c => c.IsErrorLog && c != root).ToList();
        if (errorLogs.Count > 0)
        {
            clues.Add(new Clue(ClueKind.ErrorLog, Severity.Warning, $"{errorLogs.Count} error log{(errorLogs.Count == 1 ? "" : "s")}")
            {
                Detail = string.Join("\n", errorLogs.Take(3).Select(t => Truncate(t.Detail, 200))),
                Call = errorLogs[0],
            });
        }

        foreach (var (call, normal) in SlowCalls(calls, baselines).Take(5))
        {
            var timeout = LooksLikeTimeout(call.Duration) is { } t ? $" That matches a {t:0} s timeout." : "";
            clues.Add(new Clue(ClueKind.Slow, Severity.Warning, $"Slow: {Describe(call)} took {FormatDuration(call.Duration)}")
            {
                Detail = $"Normally {FormatMs(normal.P50Ms)} (95% of calls under {FormatMs(normal.P95Ms)}, {normal.Count:N0} calls over 7 days).{timeout}",
                Call = call,
            });
        }

        if (spread is not null)
        {
            if (spread.AroundOperations > 1)
            {
                clues.Add(new Clue(ClueKind.Spread, spread.AroundUsers > 5 || spread.AroundOperations > 20 ? Severity.Error : Severity.Warning,
                    $"Not just this request: {spread.AroundOperations:N0} operations{Users(spread.AroundUsers)} hit the same failure around then")
                {
                    Detail = $"{spread.Total7d:N0} occurrences of {spread.Signature} in the last 7 days.",
                });
            }
            else
            {
                clues.Add(new Clue(ClueKind.Spread, Severity.Info, "Only this request failed this way around then")
                {
                    Detail = "Likely specific to this user, their data or this request, rather than an outage.",
                });
            }
            if (spread.FirstSeen is { } firstSeen && request is not null && firstSeen > request.Timestamp.AddDays(-1))
            {
                clues.Add(new Clue(ClueKind.New, Severity.Error, $"New failure: first seen {firstSeen.ToLocalTime():dd MMM HH:mm}")
                {
                    Detail = $"No occurrences of {spread.Signature} in the 7 days before. Look at what was deployed or changed around then.",
                });
            }
        }

        if (changes.Count > 0)
        {
            clues.Add(new Clue(ClueKind.Change, Severity.Warning, $"{changes.Count} change{(changes.Count == 1 ? "" : "s")} in the 6 hours before")
            {
                Detail = string.Join("\n", changes.Take(5).Select(c => $"{c.At.ToLocalTime():HH:mm} {c.Title}{(c.Actor is { Length: > 0 } a ? $" ({a})" : "")}")),
            });
        }

        // Evidence from other plugins (e.g. the pod that served the request was OOMKilled), most serious first.
        foreach (var item in evidence.OrderByDescending(e => e.Severity))
            clues.Add(new Clue(ClueKind.Infrastructure, item.Severity, item.Title) { Detail = item.Detail, Href = item.Href });

        var summary = Summarise(calls, request, root, clues, spread, changes);
        if (evidence.Where(e => e.Severity >= Severity.Warning).MaxBy(e => e.Severity) is { } worst)
            summary += $" Infrastructure: {worst.Title}.";
        return (clues, root, summary);
    }

    /// <summary>Calls that took much longer than usual: over 1.5 × their 7-day P95 and at least 200 ms, slowest first.</summary>
    public static IEnumerable<(CallRecord Call, CallBaseline Baseline)> SlowCalls(IReadOnlyList<CallRecord> calls, IReadOnlyDictionary<string, CallBaseline> baselines) =>
        calls.Where(c => c.ItemType is "dependency" or "request" && c.Duration.TotalMilliseconds >= 200)
            .Select(c => (Call: c, Baseline: baselines.GetValueOrDefault(KeyOf(c))))
            .Where(x => x.Baseline is { Count: >= 20 } b && x.Call.Duration.TotalMilliseconds > b.P95Ms * 1.5)
            .Select(x => (x.Call, x.Baseline!))
            .OrderByDescending(x => x.Call.Duration.TotalMilliseconds / Math.Max(1, x.Item2.P95Ms));

    public static string KeyOf(CallRecord call) => BaselineKey(call.ItemType, call.Role, call.Name, call.ItemType == "dependency" ? call.Target : "");

    public static string Describe(CallRecord call) => call.ItemType == "dependency" && call.Target.Length > 0 && !call.Name.Contains(call.Target, StringComparison.OrdinalIgnoreCase)
        ? $"{call.Name} → {call.Target}"
        : call.Name;

    public static string DescribeFailure(CallRecord call) => call.ItemType switch
    {
        "dependency" => $"call {Describe(call)} failed{(call.ResultCode.Length > 0 ? $" ({call.ResultCode})" : "")} in {OrUnknown(call.Role)}",
        "exception" => $"{call.Name} thrown in {OrUnknown(call.Role)}",
        "request" => $"{call.Name} returned {call.ResultCode}",
        _ => $"error logged in {OrUnknown(call.Role)}: {Truncate(call.Detail, 120)}",
    };

    private static string Summarise(IReadOnlyList<CallRecord> calls, CallRecord? request, CallRecord? root, List<Clue> clues, BlastRadius? spread, IReadOnlyList<ChangeEvent> changes)
    {
        if (calls.Count == 0)
            return "No telemetry was found for this operation. It may have been sampled out or be outside the retention period.";
        var parts = new List<string>();
        var what = request is null ? "The operation" : request.Name;
        if (root is null)
        {
            parts.Add($"{what} logged no failures.");
            if (clues.FirstOrDefault(c => c.Kind == ClueKind.Slow) is { } slow)
                parts.Add($"The most unusual call was {slow.Title[6..]}.");
        }
        else
        {
            parts.Add(request is not null && request.Failed
                ? $"{what} failed ({request.ResultCode}) and the failure most likely started with {DescribeFailure(root)}."
                : $"{what} hit a problem: {DescribeFailure(root)}.");
        }
        if (spread is not null && root is not null)
        {
            parts.Add(spread.AroundOperations > 1
                ? $"{spread.AroundOperations:N0} operations{Users(spread.AroundUsers)} failed the same way around then, so it isn't specific to this request."
                : "No other operations failed this way around then.");
            if (clues.Any(c => c.Kind == ClueKind.New))
                parts.Add("The failure is new in the last day.");
        }
        if (changes.Count > 0)
            parts.Add($"{changes.Count} change{(changes.Count == 1 ? " was" : "s were")} made in the 6 hours before.");
        return string.Join(" ", parts);
    }

    private static double? LooksLikeTimeout(TimeSpan duration)
    {
        var seconds = duration.TotalSeconds;
        return TimeoutSeconds.Where(t => seconds >= t * 0.98 && seconds <= t * 1.05).Select(t => (double?)t).FirstOrDefault();
    }

    private static string Users(long users) => users > 0 ? $" and {users:N0} user{(users == 1 ? "" : "s")}" : "";

    private static string OrUnknown(string role) => role.Length > 0 ? role : "an unnamed service";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string FormatMs(double ms) => FormatDuration(TimeSpan.FromMilliseconds(ms));

    public static string FormatDuration(TimeSpan d) => d.TotalSeconds >= 1
        ? d.TotalSeconds.ToString(d.TotalSeconds >= 10 ? "0" : "0.0", CultureInfo.InvariantCulture) + " s"
        : d.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
}

/// <summary>Writes an investigation as Markdown to paste into a ticket or incident.</summary>
public static class InvestigationMarkdown
{
    public static string Build(InvestigationReport report, string? reported, string? notes)
    {
        var md = new StringBuilder();
        md.AppendLine($"# Investigation: {report.Calls.FirstOrDefault(c => c.ItemType == "request")?.Name ?? report.OperationId}");
        md.AppendLine();
        md.AppendLine($"- **Environment:** {report.Environment}");
        md.AppendLine($"- **Operation id:** `{report.OperationId}`");
        if (report.Calls.Count > 0)
            md.AppendLine($"- **When:** {report.Start.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC, took {CallAnalyzer.FormatDuration(report.Duration)}");
        if (!string.IsNullOrWhiteSpace(reported))
            md.AppendLine($"- **Reported:** {reported}");
        md.AppendLine();
        md.AppendLine("## Summary");
        md.AppendLine();
        md.AppendLine(report.Summary);

        if (!string.IsNullOrWhiteSpace(notes))
        {
            md.AppendLine();
            md.AppendLine("## Notes");
            md.AppendLine();
            md.AppendLine(notes.Trim());
        }

        if (report.Clues.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Findings");
            md.AppendLine();
            foreach (var clue in report.Clues)
            {
                md.AppendLine($"- **{clue.Severity}: {clue.Title}**");
                foreach (var line in (clue.Detail ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    md.AppendLine($"  {line}");
            }
        }

        if (report.Calls.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Calls");
            md.AppendLine();
            md.AppendLine("| +ms | Type | Name | Service | Result | Duration |");
            md.AppendLine("| ---: | --- | --- | --- | --- | ---: |");
            foreach (var call in report.Calls.Where(c => c.ItemType != "trace" || c.IsErrorLog).Take(200))
            {
                var flag = call == report.RootCause ? " ⚠ likely origin" : call.Failed ? " ✗" : "";
                md.AppendLine($"| {(call.Timestamp - report.Start).TotalMilliseconds:N0} | {call.ItemType} | {Cell(CallAnalyzer.Describe(call))}{flag} | {Cell(call.Role)} | {Cell(call.ResultCode)} | {(call.Duration > TimeSpan.Zero ? CallAnalyzer.FormatDuration(call.Duration) : "")} |");
            }
        }

        if (report.Changes.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Changes in the 6 hours before");
            md.AppendLine();
            foreach (var change in report.Changes.Take(20))
                md.AppendLine($"- {change.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC: {change.Title}{(change.Actor is { Length: > 0 } a ? $" ({a})" : "")}");
        }
        return md.ToString();
    }

    private static string Cell(string s) => s.Replace("|", "\\|").Replace("\n", " ");
}
