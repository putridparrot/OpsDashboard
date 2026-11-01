using OpsDashboard.Core.Model;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Findings;

/// <summary>Findings raised by background checks. Muting and resolving are local only.</summary>
public sealed class FindingService(FindingStore store, TimeProvider time)
{
    public event Action? Changed;

    public IReadOnlyList<Finding> All() =>
        store.All().OrderByDescending(f => f.Status == FindingStatus.Open)
            .ThenByDescending(f => f.Severity)
            .ThenByDescending(f => f.LastSeen)
            .ToList();

    public IReadOnlyList<Finding> Open() => All().Where(f => f.Status == FindingStatus.Open).ToList();

    public void ApplyCheckResult(string checkId, IReadOnlyList<FindingReport> reports)
    {
        var changed = FindingReconciler.Reconcile(checkId, store.ForCheck(checkId), reports, time.GetUtcNow());
        if (changed.Count == 0)
            return;
        store.Save(changed);
        Changed?.Invoke();
    }

    public void Mute(string key) => SetStatus(key, FindingStatus.Muted);

    public void Resolve(string key) => SetStatus(key, FindingStatus.Resolved);

    public void Reopen(string key) => SetStatus(key, FindingStatus.Open);

    private void SetStatus(string key, FindingStatus status)
    {
        if (store.Get(key) is not { } finding || finding.Status == status)
            return;
        store.Save([finding with { Status = status, StatusChangedAt = time.GetUtcNow() }]);
        Changed?.Invoke();
    }
}
