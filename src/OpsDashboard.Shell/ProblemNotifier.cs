using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Settings;

namespace OpsDashboard.Shell;

/// <summary>Keeps the host's status (tray icon) current and notifies when a new serious finding opens.</summary>
public sealed class ProblemNotifier(FindingService findings, SettingsService settings, IDesktopHost host) : IDisposable
{
    private readonly Lock _gate = new();
    private HashSet<string> _open = [];

    public void Start()
    {
        var open = findings.Open();
        _open = open.Select(f => f.Key).ToHashSet();
        host.ShowStatus(FindingAlerts.Status(open));
        findings.Changed += OnChanged;
    }

    private void OnChanged()
    {
        var open = findings.Open();
        IReadOnlyList<Core.Model.Finding> fresh;
        lock (_gate)
        {
            fresh = FindingAlerts.NewlyOpened(_open, open);
            _open = open.Select(f => f.Key).ToHashSet();
        }

        host.ShowStatus(FindingAlerts.Status(open));
        if (fresh.Count == 0 || !settings.Current.Desktop.NotifyNewProblems)
            return;

        host.Notify(
            fresh.Count == 1 ? $"{fresh[0].Severity}: {fresh[0].Title}" : $"{fresh.Count} new problems",
            fresh.Count == 1 ? fresh[0].Detail : string.Join("\n", fresh.Take(3).Select(f => f.Title)));
    }

    public void Dispose() => findings.Changed -= OnChanged;
}
