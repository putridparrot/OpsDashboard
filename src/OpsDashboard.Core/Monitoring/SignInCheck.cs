using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Monitoring;

/// <summary>Checks you're signed in to every cloud your environments use.</summary>
public sealed class SignInCheck(IEnumerable<ISignInProvider> signIns, ExplanationEngine explanations) : IMonitorTask
{
    private readonly IReadOnlyList<ISignInProvider> _signIns = signIns.ToList();

    public string Id => "core.sign-in";

    public string Name => "Cloud sign-in";

    public string Description => "Checks your cloud logins (CLI / SSO / default credentials) work for every provider your environments use.";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task<MonitorResult> RunAsync(MonitorContext context, CancellationToken cancellationToken)
    {
        var findings = new List<FindingReport>();
        var blindSpots = new List<BlindSpot>();

        var used = context.Environments
            .SelectMany(e => e.Providers.Select(p => (Provider: p, Env: e.Name)))
            .GroupBy(x => x.Provider, StringComparer.OrdinalIgnoreCase);

        foreach (var group in used)
        {
            var envNames = string.Join(", ", group.Select(x => x.Env).Distinct());
            var signIn = _signIns.FirstOrDefault(s => string.Equals(s.Provider, group.Key, StringComparison.OrdinalIgnoreCase));
            if (signIn is null)
            {
                blindSpots.Add(new BlindSpot(Name, $"{group.Key} (used by {envNames})", $"No enabled plugin signs in to {group.Key}."));
                continue;
            }

            SignInStatus status;
            try
            {
                status = await signIn.GetStatusAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                status = new SignInStatus(false, "unknown")
                {
                    Problem = explanations.Explain(ex, $"Signing in to {signIn.DisplayName}", signIn.Provider),
                };
            }

            if (!status.IsSignedIn)
            {
                findings.Add(new FindingReport(signIn.Provider, Severity.Error, $"Not signed in to {signIn.DisplayName}",
                    $"Nothing from {signIn.DisplayName} can be checked for {envNames} until you sign in.")
                {
                    Provider = signIn.Provider,
                    Explanation = status.Problem,
                });
            }
        }

        return new MonitorResult(findings, blindSpots);
    }
}
