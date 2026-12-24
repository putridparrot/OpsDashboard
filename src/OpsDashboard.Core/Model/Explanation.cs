namespace OpsDashboard.Core.Model;

/// <summary>
/// The "Why?" for a problem: produced by a rule (pattern → explanation → what to check), plus the command
/// you'd run to see it yourself.
/// </summary>
public sealed record Explanation(
    string RuleId,
    string Summary,
    string LikelyCause,
    IReadOnlyList<string> WhatToCheck,
    string? Command = null)
{
    /// <summary>When the "Why?" came from reading the error text: the exception, codes and dependencies found in it.</summary>
    public Explanations.ErrorDiagnosis? Diagnosis { get; init; }
}

/// <summary>Something that couldn't be checked, and why. Pages list these instead of failing.</summary>
public sealed record BlindSpot(string Source, string What, string Reason, Explanation? Explanation = null);

/// <summary>Thrown when the thrower already knows the explanation (e.g. "every source failed").</summary>
public sealed class ExplainedException(Explanation explanation, Exception? inner = null)
    : Exception(explanation.LikelyCause, inner)
{
    public Explanation Explanation { get; } = explanation;
}
