using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// What a Log Analytics or Application Insights query error means: syntax, unknown tables and columns, access, throttling
/// and limits. Recognised in any error text, so pages, checks and "Why?" all get the same reading. Pure.
/// </summary>
public sealed class LogQueryErrorKnowledge : IErrorKnowledge
{
    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] QueryErrors =
    [
        (new(@"Query could not be parsed|Syntax error|\bSYN\d{4}\b|Unexpected token|expected token", RegexOptions.IgnoreCase),
            _ => new("KQL syntax error", "The query isn't valid KQL where the error says (it gives the line and column): often a missing pipe |, an unclosed quote or bracket, a stray comma, or a mistyped operator.")),
        (new(@"Failed to resolve table or column expression named '(?<n>[^']+)'", RegexOptions.IgnoreCase),
            m => new($"Unknown table '{m.Groups["n"].Value}'", $"Nothing called '{m.Groups["n"].Value}' exists here. Names are case-sensitive. An Application Insights resource only has its own tables (requests, dependencies, exceptions, traces…); a Log Analytics workspace calls the same data AppRequests, AppDependencies, AppExceptions and AppTraces, and tables like AzureDiagnostics only exist in a workspace.")),
        (new(@"Failed to resolve (?:scalar expression|column or scalar expression|column) named '(?<n>[^']+)'", RegexOptions.IgnoreCase),
            m => new($"Unknown column '{m.Groups["n"].Value}'", $"There's no column '{m.Groups["n"].Value}' at that point in the query: a typo (names are case-sensitive), a column an earlier project or summarize dropped, or one that belongs to another table. Values in customDimensions need customDimensions[\"name\"] or customDimensions.name.")),
        (new(@"Unknown function:?\s*'?(?<n>[\w.]+)'?", RegexOptions.IgnoreCase),
            m => new("Unknown function", $"KQL has no function '{m.Groups["n"].Value}' (or it isn't saved in this workspace). Check the spelling: KQL names are case-sensitive, e.g. tolower() and countif().")),
        (new(@"Cannot compare values of types|expected to be of type|arguments? .{0,60}(?:expected|must be)|types? mismatch|cannot be (?:applied|used) (?:to|with) .{0,40}type", RegexOptions.IgnoreCase),
            _ => new("Type mismatch", "A comparison or function got the wrong type of value, e.g. a string against a number or a date. Convert it first with tostring(), toint(), toreal() or todatetime(); values from customDimensions are dynamic and usually need tostring().")),
        (new(@"InsufficientAccessError|insufficient access", RegexOptions.IgnoreCase),
            _ => new("No read access to the logs", "The signed-in identity can't query this Application Insights resource or workspace. It needs a role such as Log Analytics Reader or Monitoring Reader on it (or its resource group or subscription). If the workspace uses resource-context access, it needs read on the resource itself. Also check you're signed in to the right tenant.")),
        (new(@"PathNotFoundError|WorkspaceNotFound|ComponentNotFound", RegexOptions.IgnoreCase),
            _ => new("Logs resource not found", "The Application Insights resource or workspace was deleted, moved or renamed since it was found, or this identity can't see its subscription. Refresh to look it up again.")),
        (new(@"ThrottledError|Too many requests|\b429\b", RegexOptions.IgnoreCase),
            _ => new("Query throttled", "Log Analytics limits how many queries one user runs at once (about 5, and 200 in 30 seconds). Running queries across many environments, or several pages and checks at once, can hit it. Wait a minute and run it again, or pick fewer environments.")),
        (new(@"E_LOW_MEMORY_CONDITION|E_RUNAWAY_QUERY|low memory|memory (?:limit|budget)|bad_alloc", RegexOptions.IgnoreCase),
            _ => new("Query ran out of memory", "A join, a summarize by many values or a make_set over a long range needed more memory than the service allows. Filter before joining, put the smaller table on the left of a join, shorten the time range, or summarize by fewer columns.")),
        (new(@"PartialError|partial (?:result|failure|error)|not fully processed|E_QUERY_RESULT_SET_TOO_LARGE|result set (?:has )?exceeded|record count limit|exceeds? (?:the )?(?:set )?limit of 64", RegexOptions.IgnoreCase),
            _ => new("Hit a result limit", "Log Analytics returns at most 500,000 rows or about 64 MB, so the query failed or came back only in part. Narrow it: a shorter time range, more where filters, fewer columns (project), summarize instead of raw rows, or take N.")),
        (new(@"GatewayTimeout|Query timed out|E_QUERY_TIMEOUT|exceeded the allowed (?:time|limits)", RegexOptions.IgnoreCase),
            _ => new("Query timed out", "The query ran longer than Log Analytics allows (10 minutes). Filter on timestamp first and shorten the range, use has rather than contains on long text, and avoid joins or unions over wide ranges.")),
        (new(@"(?:app|workspace|resource)\(\s*['""](?<n>[^'""]+)['""]\s*\)", RegexOptions.IgnoreCase),
            m => new("Cross-resource query", $"The query reads from another resource ({m.Groups["n"].Value}). That name or id must be right, and the signed-in identity needs read access there too.")),
    ];

    // Codes the general "semantic error" explanation is redundant beside.
    private static readonly string[] SpecificSemantic = ["Unknown table", "Unknown column", "Unknown function", "Type mismatch"];

    private static readonly Regex Semantic = new(@"semantic error|\bSEM\d{4}\b", RegexOptions.IgnoreCase);

    public Dependency? Describe(string host, int? port) => null;

    public IEnumerable<KnownError> Known(string text)
    {
        var known = QueryErrors.SelectMany(q => q.Pattern.Matches(text).Take(1).Select(q.Explain)).DistinctBy(k => k.Code).ToList();
        // The cross-resource hint only helps when the query failed on access or a name it couldn't find.
        if (!known.Any(k => k.Code.StartsWith("Unknown", StringComparison.Ordinal) || k.Code.StartsWith("No read access", StringComparison.Ordinal) || k.Code.StartsWith("Logs resource", StringComparison.Ordinal)))
            known.RemoveAll(k => k.Code == "Cross-resource query");
        if (!known.Any(k => SpecificSemantic.Any(s => k.Code.StartsWith(s, StringComparison.Ordinal))) && Semantic.IsMatch(text))
            known.Add(new("KQL semantic error", "The query parses, but refers to something that doesn't fit: a name that doesn't exist at that point, or a value of the wrong type. The message names the operator."));
        return known;
    }
}
