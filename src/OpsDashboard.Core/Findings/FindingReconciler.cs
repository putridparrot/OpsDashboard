using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Findings;

/// <summary>
/// Merges one successful check run into the stored findings for that check:
/// <list type="bullet">
///   <item>new report → new Open finding</item>
///   <item>report for an existing finding → last seen and count updated; Muted stays Muted</item>
///   <item>report for a Resolved or Cleared finding → Open again, marked Reopened</item>
///   <item>Open or Muted finding not reported this run → Cleared (it went away by itself)</item>
/// </list>
/// Returns only the findings that changed.
/// </summary>
public static class FindingReconciler
{
    public static string KeyFor(string checkId, string reportKey) => $"{checkId}/{reportKey}";

    public static IReadOnlyList<Finding> Reconcile(
        string checkId, IReadOnlyList<Finding> existing, IReadOnlyList<FindingReport> reported, DateTimeOffset now)
    {
        var byKey = existing.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changed = new List<Finding>();

        foreach (var report in reported)
        {
            var key = KeyFor(checkId, report.Key);
            if (!seen.Add(key))
                continue;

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
                });
                continue;
            }

            var cameBack = current.Status is FindingStatus.Resolved or FindingStatus.Cleared;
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
            });
        }

        foreach (var finding in existing)
        {
            if (!seen.Contains(finding.Key) && finding.Status is FindingStatus.Open or FindingStatus.Muted)
                changed.Add(finding with { Status = FindingStatus.Cleared, StatusChangedAt = now });
        }

        return changed;
    }
}
