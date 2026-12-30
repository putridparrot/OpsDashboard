using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Telemetry;

namespace OpsDashboard.Core.Releases;

/// <summary>
/// The likely cause of what a release makes fail: error text the shared <see cref="ErrorInsights"/> engine recognises,
/// built from telemetry's exceptions and calls, plus rules for what a new version typically gets wrong (missing
/// registrations or settings, assembly mismatches, changed data shapes). Pure, so it is unit tested.
/// </summary>
public static partial class ReleaseErrorRules
{
    /// <summary>The shared diagnosis with extra rules' findings first.</summary>
    public static ErrorDiagnosis With(ErrorDiagnosis diagnosis, IEnumerable<KnownError> extra) =>
        diagnosis with { Known = [.. extra.Concat(diagnosis.Known).DistinctBy(k => k.Code).Take(8)] };

    /// <summary>The "Why?" for an exception type from the release.</summary>
    public static Explanation Explain(ExceptionChange e, ErrorInsightService insights)
    {
        var text = ExceptionText(e);
        return ErrorInsightRule.Explain("The request", With(insights.Diagnose(text), Known(text)), e.Message);
    }

    /// <summary>The "Why?" for a failing outgoing call.</summary>
    public static Explanation Explain(DependencyChange d, ErrorInsightService insights)
    {
        var text = DependencyText(d);
        return ErrorInsightRule.Explain($"Calling {d.Target}", With(insights.Diagnose(text), DependencyKnown(d)), text);
    }

    /// <summary>
    /// An exception type from the release as error text: "Type: message", the innermost exception, and the method from its
    /// problem id as a stack frame, so the engine finds the exception, its location and the codes in it.
    /// </summary>
    public static string ExceptionText(ExceptionChange e)
    {
        var at = e.ProblemId.IndexOf(" at ", StringComparison.Ordinal);
        var type = e.Type is { Length: > 0 } t ? t : at > 0 ? e.ProblemId[..at].Trim() : e.ProblemId.Trim();
        var lines = new List<string> { $"{type}: {e.Message}" };
        if (e.InnerMessage is { Length: > 0 } inner && inner != e.Message)
            lines.Add($" ---> {e.InnerType ?? type}: {inner}");
        if (at > 0 && e.ProblemId[(at + 4)..].Trim() is { Length: > 0 } method)
            lines.Add($"   at {method}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// A failing outgoing call as error text the engine reads: a SQL call's result code is its error number
    /// ("Error Number:40613"), an HTTP call's its status ("status code 503").
    /// </summary>
    public static string DependencyText(DependencyChange d)
    {
        var type = d.Type is { Length: > 0 } t ? t : "Outgoing";
        var lines = new List<string> { $"{type} call to {d.Target} failed ({d.AfterFailed:N0} of {d.AfterTotal:N0} after the release, {d.BeforeFailed:N0} of {d.BeforeTotal:N0} before)." };
        foreach (var code in d.FailedCodes)
        {
            lines.Add(IsSql(d) && int.TryParse(code, out var n) && n != 0 ? $"Error Number:{code}"
                : IsHttpStatus(code) ? $"Result: status code {code}"
                : $"Result code: {code}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>What a failing call's type and result codes mean, where the engine has nothing for them.</summary>
    public static IReadOnlyList<KnownError> DependencyKnown(DependencyChange d)
    {
        var known = new List<KnownError>();
        foreach (var code in d.FailedCodes)
        {
            if (code is "Canceled" or "Cancelled" or "TaskCanceled")
                known.Add(new("Cancelled", "The call was cancelled before it finished: usually a client-side timeout (HttpClient.Timeout, a Polly or SDK timeout), or the incoming request being aborted. A slow target, or a timeout lowered in this release."));
            else if (code is "Faulted" || (code == "0" && !IsSql(d)))
                known.Add(new("No response", "The call never got an answer: it couldn't connect (DNS, firewall, private endpoint, TLS) or the connection was cut. The release's exceptions usually include the matching HttpRequestException or SocketException."));
            else if (IsSql(d) && code == "207")
                known.Add(InvalidColumn);
        }
        return [.. known.Concat(Known(DependencyText(d))).DistinctBy(k => k.Code)];
    }

    private static readonly KnownError InvalidColumn = new("SQL 207", "Invalid column name: the code expects a column the database doesn't have. Usually a migration that hasn't run in this environment, or code released before its database change.");

    // Failures that a new version typically brings with it.
    private static readonly (Regex Pattern, KnownError Error)[] ReleaseRules =
    [
        (new(@"Unable to resolve service for type|No service for type|Cannot resolve scoped service", RegexOptions.IgnoreCase),
            new("Missing registration", "The new version asks for a service it never registers: a missing services.Add… call, or a registration removed or renamed in this release. The message names the type.")),
        (new(@"MissingMethodException|MissingFieldException|TypeLoadException|Could not load (?:file or assembly|type)|FileLoadException", RegexOptions.IgnoreCase),
            new("Assembly mismatch", "Code built against one version of a library found another at run time: package versions changed in this release without the rest, or the deployment left old DLLs behind (deploy a clean package, or run from package).")),
        (new(@"OptionsValidationException|is not configured|ConnectionString property has not been initialized|Parameter '(?:connectionString|key|endpoint|uri)'|configuration (?:value|section|key) .*(?:missing|not found)", RegexOptions.IgnoreCase),
            new("Missing setting", "The new version expects a setting this environment doesn't have: a new or renamed app setting, secret reference or connection string that wasn't added here.")),
        (new(@"JsonException|JsonSerializationException|could not be converted to System\.|Unexpected character encountered|Error converting value", RegexOptions.IgnoreCase),
            new("Data shape changed", "Data didn't match the shape the code expects: a request, message or response format changed on one side (this release, or a service it talks to that changed at the same time).")),
        (new(@"Invalid column name", RegexOptions.IgnoreCase), InvalidColumn),
        (new(@"HttpClient\.Timeout|The request was canceled due to the configured", RegexOptions.IgnoreCase),
            new("HttpClient timeout", "An outgoing HTTP call took longer than HttpClient.Timeout (100 seconds by default): a slow or hung target, or a timeout lowered in this release.")),
        (new(@"NullReferenceException", RegexOptions.IgnoreCase),
            new("Null reference", "A bug: something was null that the code didn't expect. New in this release, so usually code changed here, or data or a setting it now reads is missing. The location is the best lead.")),
        (new(@"MessageLockLost|SessionLockLost", RegexOptions.IgnoreCase),
            new("Lock lost", "A message's lock expired before it was completed: processing took longer than the lock duration (often slower code in this release), or the lock wasn't renewed.")),
        (new(@"MessageSizeExceeded", RegexOptions.IgnoreCase),
            new("MessageSizeExceeded", "A message is over the broker's size limit. Something in this release may be sending bigger messages.")),
    ];

    /// <summary>Rules for errors a new version brings.</summary>
    public static IReadOnlyList<KnownError> Known(string? text) =>
        [.. ReleaseRules.Where(r => r.Pattern.IsMatch(text ?? "")).Select(r => r.Error).DistinctBy(k => k.Code)];

    /// <summary>
    /// The likely cause for the release as a whole, from what its new failures have in common (all 401s to one host, all
    /// 404s, missing schema, several targets timing out at once). Null when nothing stands out.
    /// </summary>
    public static ErrorDiagnosis? Summarise(ReleaseMetrics m, string environment = "this environment", IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        var regressed = m.Dependencies.Where(d => d.Regressed).ToList();
        var newExceptions = m.Exceptions.Where(e => e.IsNew && e.After >= 3).ToList();
        var findings = new List<KnownError>();
        var kind = FailureKind.Unknown;
        var codes = string.Join(" or ", regressed.SelectMany(d => d.FailedCodes).Distinct());
        var targets = string.Join(", ", regressed.Select(d => d.Target).Take(3)) + (regressed.Count > 3 ? "…" : "");
        bool All(Func<string, bool> test) => regressed.Count > 0 && regressed.All(d => d.FailedCodes.Count > 0 && d.FailedCodes.All(test));

        if (All(c => c is "401" or "403"))
        {
            kind = FailureKind.Auth;
            findings.Add(regressed.Count == 1
                ? new("Credentials changed?", $"Every new failure calling {regressed[0].Target} is a {codes}: the new version is sending different credentials, or none. Look for a changed key, connection string, token scope or audience, client id or managed identity setting in this release, or access rules on the target changed at the same time.")
                : new("Credentials changed?", $"Calls to {regressed.Count} targets ({targets}) now fail with {codes}: something they share changed in this release, most likely the identity the app signs in with (managed identity, client id or secret, tenant) or how it asks for tokens."));
        }
        else if (All(c => c == "404"))
        {
            kind = FailureKind.NotFound;
            findings.Add(new("Wrong address?", $"New failures calling {targets} are all 404s: the new version calls a path or resource that doesn't exist. A changed URL or route, a base address setting, or the other service not deployed with that endpoint yet."));
        }
        else if (regressed.Any(d => IsSql(d) && d.FailedCodes.Any(c => c is "207" or "208" or "2812"))
                 || newExceptions.Any(e => SchemaMissing().IsMatch(e.Message + " " + e.InnerMessage)))
        {
            kind = FailureKind.NotFound;
            findings.Add(new("Missing migration?", $"The database doesn't have the tables, columns or procedures this version expects: a migration not run in {environment}, run against another database, or code released ahead of its database change."));
        }
        else if (regressed.Count >= 2 && All(c => c is "0" or "Canceled" or "Cancelled" or "Faulted" or "408" or "504" or "-2"))
        {
            kind = FailureKind.Timeout;
            findings.Add(new("Caller-side network?", $"Calls to {regressed.Count} targets ({targets}) fail without an answer at once. All of them failing together is less likely than something on the caller's side: a timeout setting, the outbound network, DNS, or a new dependency on a private endpoint."));
        }
        else if (regressed.Count == 1 && All(c => c.Length == 3 && c[0] == '5' && !IsSql(regressed[0])))
        {
            findings.Add(new("The target is failing", $"Calls to {regressed[0].Target} fail with {codes}: errors inside that service. It may have changed at the same time (check its own releases), or the new version sends it something it can't handle."));
        }

        // What the new exception types say (missing registrations or settings, assembly mismatches...).
        findings.AddRange(newExceptions.SelectMany(e => Known(ExceptionText(e))));
        if (kind == FailureKind.Unknown && newExceptions.Count > 0)
            kind = ErrorInsights.Classify(string.Join("\n", newExceptions.Select(ExceptionText)));

        if (findings.Count == 0 && regressed.Count == 0 && newExceptions.Count == 0
            && m.After.Requests >= ReleaseAnalyzer.MinRequests && ReleaseAnalyzer.FailureRateUp(m))
        {
            findings.Add(new("Failing without exceptions", "More requests fail, but with no new exceptions or failing calls: the new version is probably answering with errors on purpose, such as validation, a changed route, or authorisation on its own API. The failing requests' result codes and URLs say which."));
        }

        if (findings.Count == 0)
            return null;
        var deps = ErrorInsights.Dependencies(string.Join("\n", regressed.Select(d => d.Target)), knowledge);
        return new ErrorDiagnosis(null, "", null, deps, [.. findings.DistinctBy(f => f.Code)], kind);
    }

    private static bool IsSql(DependencyChange d) => CallErrors.IsSql(d.Type, d.Target);

    private static bool IsHttpStatus(string code) => code.Length == 3 && code[0] is '4' or '5' && code.All(char.IsDigit);

    [GeneratedRegex(@"Invalid object name|Invalid column name|Could not find stored procedure", RegexOptions.IgnoreCase)]
    private static partial Regex SchemaMissing();
}
