using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

/// <summary>
/// Turns a raw failure into a plain-English "Why?". Rules run in <see cref="Order"/> (lowest first) and the
/// first match wins, so provider-specific rules should use a lower order than the generic core ones.
/// </summary>
public interface IExplanationRule
{
    string Id { get; }

    int Order { get; }

    Explanation? TryExplain(ProblemContext problem);
}

/// <summary>A rule written as "pattern → explanation".</summary>
public sealed class PatternRule(
    string id,
    int order,
    Func<ProblemContext, bool> matches,
    Func<ProblemContext, Explanation> explain) : IExplanationRule
{
    public string Id => id;

    public int Order => order;

    public Explanation? TryExplain(ProblemContext problem) => matches(problem) ? explain(problem) : null;
}
