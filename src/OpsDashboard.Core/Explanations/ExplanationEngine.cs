using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

public sealed class ExplanationEngine(IEnumerable<IExplanationRule> rules)
{
    private readonly IReadOnlyList<IExplanationRule> _rules = rules.OrderBy(r => r.Order).ToList();

    public Explanation Explain(ProblemContext problem)
    {
        foreach (var rule in _rules)
        {
            if (rule.TryExplain(problem) is { } explanation)
                return explanation;
        }
        return Unrecognised(problem);
    }

    public Explanation Explain(Exception ex, string operation, string? provider = null, string? target = null) =>
        ex is ExplainedException explained
            ? explained.Explanation
            : Explain(ProblemContext.FromException(ex, operation, provider, target));

    internal static Explanation Unrecognised(ProblemContext problem) => new(
        "core.unrecognised",
        $"{problem.Operation} failed",
        $"No rule recognises this error yet. The message was: {problem.Message}",
        [
            "Read the message above; it usually names the setting or permission involved.",
            "Try the same operation from the provider's CLI to see if it fails there too.",
        ]);
}
