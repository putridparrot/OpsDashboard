using OpsDashboard.Core.Model;
using OpsDashboard.Core.Planning;

namespace OpsDashboard.Core.Findings;

/// <summary>How a check run is merged into the stored findings.</summary>
public sealed record ReconcileOptions
{
    public static ReconcileOptions Default { get; } = new();

    /// <summary>Mark findings Cleared when their check stops reporting them (on by default).</summary>
    public bool AutoClear { get; init; } = true;

    /// <summary>A finding is only cleared once it hasn't been reported for this long, so one quiet run doesn't clear it.</summary>
    public TimeSpan ClearAfter { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// What the run couldn't see: not seeing a problem there proves nothing, so it isn't cleared. A blind spot that names
    /// one of <see cref="EnvironmentNames"/> protects that environment's findings; one that names none protects them all.
    /// </summary>
    public IReadOnlyList<BlindSpot> BlindSpots { get; init; } = [];

    public IReadOnlyList<string> EnvironmentNames { get; init; } = [];

    /// <summary>A blind spot in this run covers the finding, so it mustn't be cleared.</summary>
    public bool Protects(Finding finding)
    {
        foreach (var spot in BlindSpots)
        {
            var text = $"{spot.Source} {spot.What} {spot.Reason}";
            var named = EnvironmentNames.Where(n => Mentions(text, n)).ToList();
            if (named.Count == 0 || finding.EnvironmentName is null || named.Contains(finding.EnvironmentName, StringComparer.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool Mentions(string text, string name) =>
        !string.IsNullOrWhiteSpace(name) && System.Text.RegularExpressions.Regex.IsMatch(text,
            $@"(?<![\w-]){System.Text.RegularExpressions.Regex.Escape(name)}(?![\w-])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Planned work that holds back findings raised during it.</summary>
    public IReadOnlyList<PlannedWork> PlannedWork { get; init; } = [];
}

/// <summary>
/// Merges one successful check run into the stored findings for that check:
/// <list type="bullet">
///   <item>new report → new Open finding (held back if planned work covers it)</item>
///   <item>report for an existing finding → last seen and count updated; Muted stays Muted</item>
///   <item>report for a Resolved or Cleared finding → Open again, marked Reopened</item>
///   <item>Open or Muted finding not reported for <see cref="ReconcileOptions.ClearAfter"/> → Cleared (it went away by itself),
///     unless auto-clear is off or a blind spot in the run covers it</item>
/// </list>
/// Returns only the findings that changed.
/// </summary>
public static class FindingReconciler
{
    public static string KeyFor(string checkId, string reportKey) => $"{checkId}/{reportKey}";

    public static IReadOnlyList<Finding> Reconcile(
        string checkId, IReadOnlyList<Finding> existing, IReadOnlyList<FindingReport> reported, DateTimeOffset now) =>
        Reconcile(checkId, existing, reported, now, ReconcileOptions.Default);

    public static IReadOnlyList<Finding> Reconcile(
        string checkId, IReadOnlyList<Finding> existing, IReadOnlyList<FindingReport> reported, DateTimeOffset now, ReconcileOptions options)
    {
        var byKey = existing.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changed = new List<Finding>();

        foreach (var report in reported)
        {
            var key = KeyFor(checkId, report.Key);
            if (!seen.Add(key))
                continue;

            var holding = PlannedWorkRules.Holding(options.PlannedWork, report.EnvironmentName, report.Severity, now);
            if (!byKey.TryGetValue(key, out var current))
            {
                changed.Add(new Finding
                {
                    Key = key,
                    CheckId = checkId,
                    Severity = report.Severity,
                    Title = report.Title,
                    Detail = report.Detail,
                    Provider = report.Provider,
                    ResourceId = report.ResourceId,
                    EnvironmentName = report.EnvironmentName,
                    Explanation = report.Explanation,
                    Evidence = report.Evidence,
                    FirstSeen = now,
                    LastSeen = now,
                    Occurrences = 1,
                    Status = FindingStatus.Open,
                    StatusChangedAt = now,
                    HeldUntil = holding is null ? null : holding.End + PlannedWorkRules.SettleTime,
                    HeldFor = holding?.Title,
                });
                continue;
            }

            var cameBack = current.Status is FindingStatus.Resolved or FindingStatus.Cleared;

            // Coming back during planned work is held like a new finding; one already alerting isn't held after the fact.
            // A held finding that turns critical is released if the work lets critical findings through.
            var (heldUntil, heldFor) = cameBack
                ? (holding is null ? null : holding.End + PlannedWorkRules.SettleTime, holding?.Title)
                : current.IsHeld(now) && holding is null && report.Severity >= Severity.Critical
                    ? ((DateTimeOffset?)null, (string?)null)
                    : (current.HeldUntil, current.HeldFor);

            changed.Add(current with
            {
                Severity = report.Severity,
                Title = report.Title,
                Detail = report.Detail,
                Provider = report.Provider,
                ResourceId = report.ResourceId,
                EnvironmentName = report.EnvironmentName,
                Explanation = report.Explanation,
                Evidence = report.Evidence,
                LastSeen = now,
                Occurrences = current.Occurrences + 1,
                Status = cameBack ? FindingStatus.Open : current.Status,
                StatusChangedAt = cameBack ? now : current.StatusChangedAt,
                Reopened = current.Reopened || cameBack,
                HeldUntil = heldUntil,
                HeldFor = heldFor,
            });
        }

        if (!options.AutoClear)
            return changed;

        foreach (var finding in existing)
        {
            if (!seen.Contains(finding.Key) && finding.Status is FindingStatus.Open or FindingStatus.Muted && now - finding.LastSeen >= options.ClearAfter && !options.Protects(finding))
                changed.Add(finding with { Status = FindingStatus.Cleared, StatusChangedAt = now });
        }

        return changed;
    }
}
