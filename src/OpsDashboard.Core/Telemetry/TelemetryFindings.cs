using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Telemetry;

/// <summary>What the telemetry checks report, with stable keys so a problem that carries on stays one finding.</summary>
public static class TelemetryFindings
{
    public static FindingReport Slowdown(string environment, Slowdown s) =>
        new(PerformanceRules.Fingerprint(environment, s), s.Severity, $"Slower: {PerformanceRules.Title(s.Group)}", s.Explanation)
        {
            EnvironmentName = environment,
            ResourceId = s.Group.ResourceId,
            Explanation = new Explanation("telemetry.slowdown", $"{s.Metric} is {PerformanceRules.Times(s.Ratio)} its usual value",
                s.Explanation, [PerformanceRules.Hint(s)]),
            Evidence = [new EvidenceLink("Open in Slowdowns", PerformanceRules.Href(environment, s.Group))],
        };

    /// <summary>One finding per target: it escalates from slow burn to fast burn to missed rather than multiplying.</summary>
    public static FindingReport? Slo(SloStatus status, int windowDays) =>
        SloRules.Problem(status, windowDays) is { } problem
            ? new FindingReport($"slo|{status.Environment}|{status.Service}|{status.Kind}", problem.Severity, problem.Title, problem.Detail)
            {
                EnvironmentName = status.Environment,
                Explanation = new Explanation("telemetry.slo-burn", "Spending the error budget too fast", problem.Detail,
                [
                    "Open the service on the Services map to see which operations and calls are failing or slow.",
                    "Look at what was deployed or changed when the burn started.",
                    "Burn rate 1× spends exactly the budget over the window; alerts fire at 14.4× over an hour or 6× over 6 hours.",
                ]),
                Evidence = [new EvidenceLink("Open on the services map", $"services?select={Uri.EscapeDataString(status.Service)}")],
            }
            : null;

    public static FindingReport Stray(string environment, StrayTelemetry stray) =>
        new($"stray|{environment}|{stray.Kind}|{stray.Service}", stray.Severity, stray.Title, stray.Detail)
        {
            EnvironmentName = environment,
            Evidence = [new EvidenceLink("Open on the services map", $"services?select={Uri.EscapeDataString(stray.Service)}")],
        };
}
