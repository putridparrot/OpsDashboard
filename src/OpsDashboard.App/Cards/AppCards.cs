using OpsDashboard.Core.Plugins;

namespace OpsDashboard.App.Cards;

/// <summary>The Overview cards the app itself offers.</summary>
public sealed class AppCards : IOverviewCards
{
    public IReadOnlyList<CardKind> Kinds { get; } =
    [
        new(CoreCardTypes.OpenFindings, "Open findings", "The latest problems the background checks raised, worst first.", typeof(OpenFindingsCard)) { Href = _ => "findings" },
        new(CoreCardTypes.AlertsFiring, "Alerts still firing", "Monitoring alerts that are still firing, worst first.", typeof(AlertsFiringCard))
        {
            Href = _ => "azure/alerts", CheckId = "core.alerts",
        },
        new(CoreCardTypes.BlindSpots, "Blind spots", "What the app can't see right now.", typeof(BlindSpotsCard)) { Href = _ => "blind-spots" },
        new(CoreCardTypes.ProviderIssues, "Provider issues and maintenance", "Service issues, upcoming maintenance and unavailable resources.", typeof(ProviderIssuesCard))
        {
            Href = _ => "azure/status", CheckId = "core.provider-health",
        },
        new(CoreCardTypes.FirstTrouble, "First sign of trouble", "The Timeline's first sign of trouble and the changes just before it.", typeof(FirstTroubleCard)) { Href = _ => "timeline" },
    ];
}
