namespace OpsDashboard.Core.Learning;

/// <summary>One piece of a command and what it does, e.g. "--previous" → "the previous run's logs".</summary>
public sealed record CommandPart(string Text, string Meaning);

public sealed record DocLink(string Title, string Url);

/// <summary>A command explained: what it does overall, piece by piece, plus any query or nested command inside it.</summary>
public sealed record CommandExplanation(string Summary, IReadOnlyList<CommandPart> Parts)
{
    public IReadOnlyList<string> Notes { get; init; } = [];
    public IReadOnlyList<DocLink> Links { get; init; } = [];

    /// <summary>The KQL the command runs, explained step by step.</summary>
    public KqlExplanation? Query { get; init; }

    /// <summary>Commands it contains: <c>$( … )</c> substitutions and <c>&amp;&amp;</c> chains.</summary>
    public IReadOnlyList<(string Command, CommandExplanation Explanation)> Nested { get; init; } = [];
}

/// <param name="Depth">0 for the main query; 1 for steps inside a <c>let</c> sub-query.</param>
public sealed record KqlStep(string Text, string Meaning, int Depth = 0)
{
    /// <summary>Functions and operators used in this step, explained.</summary>
    public IReadOnlyList<string> Terms { get; init; } = [];
    public DocLink? Doc { get; init; }
}

public sealed record KqlExplanation(IReadOnlyList<KqlStep> Steps);
