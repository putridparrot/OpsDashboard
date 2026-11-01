using System.Text;
using System.Text.RegularExpressions;

namespace OpsDashboard.Core.Learning;

/// <summary>
/// Explains a KQL query step by step in plain English: what each <c>|</c> stage does, and the functions and operators
/// it uses. Rule-based and offline; it describes rather than validates, so unknown parts are passed through as-is.
/// </summary>
public static partial class KqlExplainer
{
    private const string Docs = "https://learn.microsoft.com/kusto/query/";

    public static KqlExplanation Explain(string kql)
    {
        var steps = new List<KqlStep>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in SplitTopLevel(StripComments(kql), ';').Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            var let = LetStatement().Match(statement);
            if (let.Success)
            {
                var name = let.Groups[1].Value;
                names.Add(name);
                var body = let.Groups[2].Value.Trim();
                var pipeline = SplitTopLevel(body, '|');
                if (pipeline.Count > 1 || IsKnownTable(body))
                {
                    steps.Add(new KqlStep($"let {name} = …", $"Names a sub-query \"{name}\" (the steps below) so later parts can use it.")
                        { Doc = new DocLink("let statement", Docs + "let-statement") });
                    steps.AddRange(Pipeline(pipeline, depth: 1, names));
                }
                else
                {
                    steps.Add(new KqlStep(Shorten(statement), $"Names the value {Shorten(body, 50)} \"{name}\" so later parts can use it.")
                        { Terms = Terms(body), Doc = new DocLink("let statement", Docs + "let-statement") });
                }
                continue;
            }
            steps.AddRange(Pipeline(SplitTopLevel(statement, '|'), depth: 0, names));
        }
        return new KqlExplanation(steps);
    }

    private static IEnumerable<KqlStep> Pipeline(IReadOnlyList<string> stages, int depth, IReadOnlySet<string> names)
    {
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = Normalise(stages[i]);
            if (stage.Length == 0)
                continue;
            var (meaning, doc) = i == 0 && !StartsWithOperator(stage) ? Source(stage, names) : Operator(stage);
            yield return new KqlStep((i == 0 ? "" : "| ") + Shorten(stage, 140), meaning, depth) { Terms = Terms(stage), Doc = doc };
        }
    }

    // ---- The first stage: where the rows come from ------------------------------------------------------------------

    private static readonly Dictionary<string, string> Tables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Resources"] = "every Azure resource you can see (Resource Graph)",
        ["ResourceContainers"] = "subscriptions, resource groups and management groups (Resource Graph)",
        ["securityresources"] = "Microsoft Defender for Cloud data: alerts, assessments, scores (Resource Graph)",
        ["resourcechanges"] = "recorded changes to your resources over the last 14 days (Resource Graph)",
        ["ServiceHealthResources"] = "Azure Service Health events: outages, maintenance, advisories (Resource Graph)",
        ["HealthResources"] = "Resource Health: each resource's availability (Resource Graph)",
        ["requests"] = "incoming requests your app handled (Application Insights)",
        ["exceptions"] = "exceptions your app recorded (Application Insights)",
        ["dependencies"] = "outgoing calls your app made: HTTP, SQL, storage… (Application Insights)",
        ["traces"] = "your app's log messages (Application Insights)",
        ["customEvents"] = "custom events your app sends (Application Insights)",
        ["pageViews"] = "browser page views (Application Insights)",
        ["AzureActivity"] = "the subscription's Activity log: who changed what (Log Analytics)",
        ["AzureDiagnostics"] = "diagnostic logs from many Azure services, e.g. Key Vault (Log Analytics)",
        ["SigninLogs"] = "Entra ID sign-ins (Log Analytics)",
        ["AppServiceHTTPLogs"] = "App Service web server logs (Log Analytics)",
        ["Heartbeat"] = "agent heartbeats from monitored machines (Log Analytics)",
        ["KubePodInventory"] = "pod state from Container Insights (Log Analytics)",
        ["ContainerLogV2"] = "container logs from Container Insights (Log Analytics)",
    };

    private static bool IsKnownTable(string text) => Tables.ContainsKey(FirstWord(text));

    private static (string, DocLink?) Source(string stage, IReadOnlySet<string> names)
    {
        var word = FirstWord(stage);
        if (names.Contains(word))
            return ($"Starts from the rows of \"{word}\", the sub-query named above.", null);
        if (word.Equals("union", StringComparison.OrdinalIgnoreCase))
            return Operator(stage);
        if (word.Equals("search", StringComparison.OrdinalIgnoreCase))
            return ("Searches every column of every table for the text (slow on big workspaces; fine for exploring).", new DocLink("search operator", Docs + "search-operator"));
        if (Tables.TryGetValue(word, out var what))
            return ($"Starts from the {word} table: {what}.", null);
        return ($"Starts from {word}.", null);
    }

    // ---- Operators ---------------------------------------------------------------------------------------------------

    private static readonly string[] OperatorWords =
    [
        "where", "filter", "project-away", "project-rename", "project-reorder", "project-keep", "project", "extend", "summarize",
        "order", "sort", "top", "take", "limit", "count", "distinct", "join", "union", "mv-expand", "mv-apply", "parse",
        "render", "lookup", "make-series", "evaluate", "sample", "serialize", "as", "invoke", "getschema", "search",
    ];

    private static bool StartsWithOperator(string stage) =>
        OperatorWords.Contains(FirstWord(stage).ToLowerInvariant()) && !Tables.ContainsKey(FirstWord(stage));

    private static (string, DocLink?) Operator(string stage)
    {
        var word = FirstWord(stage).ToLowerInvariant();
        var rest = stage[FirstWord(stage).Length..].Trim();
        DocLink Doc(string name) => new($"{name} operator", $"{Docs}{name}-operator");

        switch (word)
        {
            case "where" or "filter":
                return ($"Keeps only the rows where {Shorten(rest, 90)}.", Doc("where"));
            case "project":
                return ($"Keeps only these columns{Named(rest)}; \"name = expression\" creates a column from a calculation.", Doc("project"));
            case "project-away":
                return ($"Removes these columns: {Shorten(rest, 80)}.", Doc("project-away"));
            case "project-rename":
                return ($"Renames columns: {Shorten(rest, 80)}.", Doc("project-rename"));
            case "project-reorder" or "project-keep":
                return ($"Reorders or keeps columns: {Shorten(rest, 80)}.", Doc(word));
            case "extend":
                return ($"Adds calculated columns{Named(rest)}, keeping the existing ones.", Doc("extend"));
            case "summarize":
            {
                var by = SplitByKeyword(rest, "by");
                var aggregates = Named(by.Before);
                return (by.After is { } groups
                    ? $"Groups the rows by {Shorten(groups, 70)} and, for each group, calculates{aggregates}."
                    : $"Calculates{aggregates} over all the rows (one result row).", Doc("summarize"));
            }
            case "order" or "sort":
                return ($"Sorts the rows by {Shorten(rest.StartsWith("by ", StringComparison.OrdinalIgnoreCase) ? rest[3..] : rest, 70)} (desc = largest or newest first; asc = smallest or oldest first).", Doc("sort"));
            case "top":
                return ($"Keeps the top {Shorten(rest, 70)} rows.", Doc("top"));
            case "take" or "limit":
                return ($"Returns {rest} rows: any {rest}, not the first or best (add a sort first if order matters).", Doc("take"));
            case "count":
                return ("Counts the rows (one row with the total).", Doc("count"));
            case "distinct":
                return ($"Keeps one row per different combination of {Shorten(rest, 70)}.", Doc("distinct"));
            case "join":
            {
                var kind = Regex.Match(rest, @"kind\s*=\s*(\w+)", RegexOptions.IgnoreCase) is { Success: true } k ? k.Groups[1].Value.ToLowerInvariant() : "innerunique";
                var on = Regex.Match(rest, @"\bon\s+(.+)$", RegexOptions.IgnoreCase) is { Success: true } o ? Shorten(o.Groups[1].Value, 50) : "matching columns";
                var how = kind switch
                {
                    "leftouter" => "keeps every row from the left and adds matching columns from the right (blank when there's no match)",
                    "leftanti" or "anti" => "keeps only the left rows that have no match on the right; handy for \"new since…\" questions",
                    "rightanti" => "keeps only the right rows that have no match on the left",
                    "leftsemi" => "keeps the left rows that do have a match, without adding columns",
                    "inner" => "keeps rows that match on both sides, combining their columns",
                    "fullouter" => "keeps all rows from both sides, matched where possible",
                    _ => "keeps matching rows (one per distinct left key), combining their columns",
                };
                return ($"Joins with another query on {on}: kind={kind} {how}.", Doc("join"));
            }
            case "union":
                return ($"Combines the rows of {Shorten(rest.Replace("isfuzzy=true", "").Trim(), 70)} into one result{(rest.Contains("isfuzzy", StringComparison.OrdinalIgnoreCase) ? " (isfuzzy=true: tables that don't exist are skipped instead of failing)" : "")}.", Doc("union"));
            case "mv-expand":
                return ($"Turns each element of {Shorten(rest, 60)} into its own row (an array of 3 becomes 3 rows).", Doc("mv-expand"));
            case "parse":
                return ($"Pulls values out of text with a pattern: {Shorten(rest, 70)}.", Doc("parse"));
            case "render":
                return ($"Asks the client to draw a chart ({Shorten(rest, 40)}); this app shows a table.", Doc("render"));
            case "lookup":
                return ($"Adds columns from a lookup table: {Shorten(rest, 70)}.", Doc("lookup"));
            case "make-series":
                return ("Builds a time series (values per time bucket), usually for charts.", Doc("make-series"));
            case "sample":
                return ($"Returns {rest} random rows.", Doc("sample"));
            case "search":
                return ("Searches every column for the text.", Doc("search"));
            default:
                return ($"Applies {word}.", null);
        }
    }

    // ---- Functions and operators inside a stage ---------------------------------------------------------------------

    private static readonly Dictionary<string, string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ago"] = "a time that long before now, e.g. ago(7d) = 7 days ago (d days, h hours, m minutes)",
        ["now"] = "the current time (UTC)",
        ["bin"] = "rounds down into buckets, e.g. bin(timestamp, 1h) = per hour",
        ["count"] = "number of rows",
        ["countif"] = "number of rows where the condition is true",
        ["dcount"] = "number of different values (approximate on big data)",
        ["sum"] = "total", ["avg"] = "average", ["min"] = "smallest", ["max"] = "largest",
        ["percentile"] = "the value below which that percentage falls, e.g. percentile(duration, 95) = 95% are faster",
        ["make_set"] = "a list of the different values (up to the number given)",
        ["make_list"] = "a list of all the values",
        ["take_any"] = "any one value from the group, handy for a sample",
        ["arg_max"] = "the row with the largest value of the first argument",
        ["tostring"] = "converts to text", ["toint"] = "converts to a whole number", ["tolong"] = "converts to a whole number",
        ["todouble"] = "converts to a decimal number", ["tobool"] = "converts to true/false", ["todatetime"] = "converts to a date and time",
        ["tolower"] = "lower-cases text", ["toupper"] = "upper-cases text",
        ["coalesce"] = "the first value that isn't empty",
        ["column_ifexists"] = "the column if this table has it, otherwise the default given (stops queries failing on missing columns)",
        ["iff"] = "if-then-else: iff(condition, when true, when false)", ["case"] = "if-elseif-else over several conditions",
        ["strcat"] = "joins text together", ["split"] = "splits text into a list; [n] picks an item (from 0)",
        ["substring"] = "part of a text: substring(text, start, length)", ["extract"] = "pulls out the part of text a regex captures",
        ["url_decode"] = "turns %20-style URL encoding back into plain text",
        ["round"] = "rounds a number to the given decimal places",
        ["format_datetime"] = "formats a date as text", ["datetime_diff"] = "difference between two dates in the unit given",
        ["isempty"] = "true when the value is empty", ["isnotempty"] = "true when the value isn't empty",
        ["array_length"] = "number of items in a list", ["parse_json"] = "turns JSON text into a value you can dig into",
    };

    private static readonly (string Token, string Meaning)[] Operators =
    [
        ("=~", "=~ equals, ignoring upper/lower case"),
        ("!~", "!~ not equal, ignoring case"),
        ("!in~", "!in~ not one of the listed values (ignoring case)"),
        ("in~", "in~ one of the listed values (ignoring case)"),
        ("!in", "!in not one of the listed values"),
        ("has_any", "has_any contains any of the listed whole words (fast, indexed)"),
        ("has_all", "has_all contains all of the listed whole words"),
        ("!has", "!has doesn't contain the whole word"),
        ("has", "has contains the whole word (fast, indexed)"),
        ("!contains", "!contains doesn't contain the text"),
        ("contains", "contains contains the text anywhere (slower than has)"),
        ("startswith", "startswith begins with the text"),
        ("endswith", "endswith ends with the text"),
        ("matches regex", "matches regex matches the regular expression; (?i) at the start ignores case"),
        ("between", "between within a range, e.g. between (ago(7d) .. ago(1d))"),
    ];

    private static IReadOnlyList<string> Terms(string stage)
    {
        var code = StringLiterals().Replace(stage, "''");
        var terms = new List<string>();
        foreach (Match m in FunctionCall().Matches(code))
        {
            var name = m.Groups[1].Value;
            if (Functions.TryGetValue(name, out var meaning))
            {
                var term = $"{name}(): {meaning}";
                if (!terms.Contains(term))
                    terms.Add(term);
            }
        }
        // Operators are listed most specific first; a match inside one already found (e.g. "in~" inside "!in~",
        // "has" inside "has_any") is skipped.
        var taken = new List<(int Start, int End)>();
        foreach (var (token, meaning) in Operators)
        {
            var wordLike = char.IsLetter(token.TrimStart('!')[0]);
            var pattern = wordLike ? $@"(?<![\w]){Regex.Escape(token)}(?![\w])" : Regex.Escape(token);
            foreach (Match m in Regex.Matches(code, pattern, RegexOptions.IgnoreCase))
            {
                if (taken.Any(t => m.Index >= t.Start && m.Index < t.End))
                    continue;
                taken.Add((m.Index, m.Index + m.Length));
                if (!terms.Contains(meaning))
                    terms.Add(meaning);
            }
        }
        return terms;
    }

    // ---- Splitting and tidying ---------------------------------------------------------------------------------------

    /// <summary>Splits on <paramref name="separator"/> outside quotes and brackets.</summary>
    internal static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is { } q)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < text.Length && text[i - 1] != '@')
                {
                    current.Append(text[++i]);
                    continue;
                }
                if (c == q)
                    quote = null;
                continue;
            }
            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth = Math.Max(0, depth - 1);
                    break;
                default:
                    if (c == separator && depth == 0)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                        continue;
                    }
                    break;
            }
            current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static string StripComments(string kql) => string.Join('\n', kql.Replace("\r", "").Split('\n').Select(line =>
    {
        var i = line.IndexOf("//", StringComparison.Ordinal);
        return i >= 0 && line[..i].Count(c => c == '\'') % 2 == 0 && line[..i].Count(c => c == '"') % 2 == 0 ? line[..i] : line;
    }));

    private static string Normalise(string stage) => Whitespace().Replace(stage, " ").Trim();

    private static string FirstWord(string text) => FirstToken().Match(text.TrimStart()).Value;

    /// <summary>" (a, b, c)" from "a = x, b, c = y"; names only.</summary>
    private static string Named(string list)
    {
        var names = SplitTopLevel(list, ',')
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Select(item => item.Contains('=') && !item.Contains("==") ? item[..item.IndexOf('=')].Trim() : Shorten(item, 30))
            .ToList();
        return names.Count == 0 ? "" : $": {string.Join(", ", names)}";
    }

    private static (string Before, string? After) SplitByKeyword(string text, string keyword)
    {
        var m = Regex.Matches(text, $@"\b{keyword}\b", RegexOptions.IgnoreCase).LastOrDefault(x => OutsideQuotesAndBrackets(text, x.Index));
        return m is null ? (text, null) : (text[..m.Index].Trim(), text[(m.Index + keyword.Length)..].Trim());
    }

    private static bool OutsideQuotesAndBrackets(string text, int index)
    {
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < index; i++)
        {
            var c = text[i];
            if (quote is { } q) { if (c == q) quote = null; continue; }
            if (c is '\'' or '"') quote = c;
            else if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
        }
        return quote is null && depth == 0;
    }

    private static string Shorten(string text, int max = 120)
    {
        text = Normalise(text);
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    [GeneratedRegex(@"^let\s+([A-Za-z_]\w*)\s*=\s*([\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex LetStatement();

    [GeneratedRegex(@"\b([A-Za-z_][\w]*)\s*\(")]
    private static partial Regex FunctionCall();

    [GeneratedRegex(@"@?'(?:[^'\\]|\\.)*'|@?""(?:[^""\\]|\\.)*""")]
    private static partial Regex StringLiterals();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[\w\-$]+")]
    private static partial Regex FirstToken();
}
