using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

/// <summary>
/// The fallback "Why?" for errors no specific rule recognises: reads the error text with <see cref="ErrorWording"/>
/// (exception, known codes, what it was reaching, kind of failure). It runs after the provider and common rules, so
/// only replaces "unrecognised" when it has something to say.
/// </summary>
public sealed class ErrorInsightRule(IEnumerable<IErrorKnowledge> knowledge) : IExplanationRule
{
    public const string RuleId = "core.error-insight";

    private readonly IReadOnlyList<IErrorKnowledge> _knowledge = knowledge.ToList();

    public string Id => RuleId;

    public int Order => CommonRules.Order + 100;

    public Explanation? TryExplain(ProblemContext problem)
    {
        var diagnosis = ErrorWording.Diagnose(Text(problem), _knowledge);
        // An exception type alone says nothing new: the unrecognised fallback already quotes the message.
        return diagnosis.Known.Count > 0 || diagnosis.Kind != FailureKind.Unknown ? Explain(problem.Operation, diagnosis, problem.Message) : null;
    }

    /// <summary>The error text the way logs write it, so the exception type is read along with the message.</summary>
    internal static string Text(ProblemContext problem) =>
        problem.ErrorTypes.Count > 0 ? $"{problem.ErrorTypes[0]}: {problem.Message}" : problem.Message;

    /// <summary>Turns a diagnosis into a "Why?". Also used for error text that didn't come from an exception (logs, finding details).</summary>
    public static Explanation Explain(string operation, ErrorDiagnosis d, string? message = null)
    {
        var dependency = d.Dependencies.FirstOrDefault();
        var first = d.Known.FirstOrDefault();
        var summary = first?.Code ?? (d.Kind != FailureKind.Unknown ? ErrorInsights.Describe(d.Kind) : d.ShortType ?? $"{operation} failed");
        var advice = ErrorInsights.Advice(d.Kind, dependency);
        var cause = first?.Meaning ?? advice;

        var checks = new List<string>();
        checks.AddRange(d.Known.Skip(1).Select(k => $"{k.Code}: {k.Meaning}"));
        if (first is not null && d.Kind != FailureKind.Unknown)
            checks.Add(advice);
        if (d.Location is { } location)
            checks.Add($"Where it came from: {location}{(d.ShortType is { } type ? $" ({type})" : "")}.");
        foreach (var dep in d.Dependencies.Take(3))
            checks.Add($"It was reaching {dep.Host}{(dep.Port is { } port ? $":{port}" : "")} ({dep.Service}).");
        if (!string.IsNullOrWhiteSpace(message))
            checks.Add($"The message was: {message}");

        return new Explanation(RuleId, summary, cause, checks) { Diagnosis = d };
    }
}
