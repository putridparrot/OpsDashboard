using OpsDashboard.Core.Model;
using OpsDashboard.Core.Planning;
using OpsDashboard.Core.Settings;
using OpsDashboard.Core.Storage;

namespace OpsDashboard.Core.Findings;

/// <summary>Findings raised by background checks. Muting and resolving are local only.</summary>
public sealed class FindingService(FindingStore store, TimeProvider time, SettingsService? settings = null, PlannedWorkService? plannedWork = null)
{
    public event Action? Changed;

    public IReadOnlyList<Finding> All() =>
        store.All().OrderByDescending(f => f.Status == FindingStatus.Open)
            .ThenByDescending(f => f.Severity)
            .ThenByDescending(f => f.LastSeen)
            .ToList();

    public IReadOnlyList<Finding> Open() => All().Where(f => f.Status == FindingStatus.Open).ToList();

    /// <summary>Open findings that aren't held back by planned work: what notifications and the tray icon go by.</summary>
    public IReadOnlyList<Finding> Alerting()
    {
        var now = time.GetUtcNow();
        return Open().Where(f => !f.IsHeld(now)).ToList();
    }

    public Finding? Get(string key) => store.Get(key);

    public void ApplyCheckResult(string checkId, IReadOnlyList<FindingReport> reports, IReadOnlyList<BlindSpot>? blindSpots = null)
    {
        var findings = settings?.Current.Findings ?? new FindingSettings();
        var options = new ReconcileOptions
        {
            AutoClear = findings.AutoClear,
            ClearAfter = TimeSpan.FromMinutes(Math.Max(0, findings.ClearAfterMinutes)),
            BlindSpots = blindSpots ?? [],
            EnvironmentNames = settings?.Current.Environments.Select(e => e.Name).ToList() ?? [],
            PlannedWork = plannedWork?.Active() ?? [],
        };
        var changed = FindingReconciler.Reconcile(checkId, store.ForCheck(checkId), reports, time.GetUtcNow(), options);
        if (changed.Count == 0)
            return;
        store.Save(changed);
        Changed?.Invoke();
    }

    /// <summary>
    /// Clears findings whose check isn't there any more because its plugin, or that part of it, was switched off: nothing would ever
    /// update them. They reopen if it's switched on again and still reports them. Does nothing if auto-clear is off.
    /// </summary>
    public void ClearWithoutCheck(IReadOnlyCollection<string> checkIds)
    {
        if (settings?.Current.Findings.AutoClear == false)
            return;
        var now = time.GetUtcNow();
        var orphans = store.All()
            .Where(f => f.Status is FindingStatus.Open or FindingStatus.Muted && !checkIds.Contains(f.CheckId))
            .Select(f => f with { Status = FindingStatus.Cleared, StatusChangedAt = now })
            .ToList();
        if (orphans.Count == 0)
            return;
        store.Save(orphans);
        Changed?.Invoke();
    }

    public void Mute(string key) => SetStatus(key, FindingStatus.Muted);

    public void Resolve(string key) => SetStatus(key, FindingStatus.Resolved);

    public void Reopen(string key) => SetStatus(key, FindingStatus.Open);

    /// <summary>Stops holding a finding back (e.g. the planned work turned into a real problem).</summary>
    public void Release(string key)
    {
        if (store.Get(key) is not { HeldUntil: not null } finding)
            return;
        store.Save([finding with { HeldUntil = null, HeldFor = null }]);
        Changed?.Invoke();
    }

    /// <summary>Lets listeners re-evaluate, e.g. when held findings' hold has run out.</summary>
    public void Touch() => Changed?.Invoke();

    private void SetStatus(string key, FindingStatus status)
    {
        if (store.Get(key) is not { } finding || finding.Status == status)
            return;
        store.Save([finding with { Status = status, StatusChangedAt = time.GetUtcNow() }]);
        Changed?.Invoke();
    }
}
