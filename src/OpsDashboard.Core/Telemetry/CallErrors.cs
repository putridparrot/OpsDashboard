using System.Text;
using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;

namespace OpsDashboard.Core.Telemetry;

/// <summary>
/// Words a failed telemetry item so the shared error rules can read it: telemetry records a dependency's result bare
/// (a SQL error number, an HTTP status), so "SQL call to db failed with Error Number:40613" is written out for them.
/// </summary>
public static class CallErrors
{
    /// <summary>
    /// The error text for a telemetry item: "Type: message" and the method for an exception, "SQL call … failed with
    /// Error Number:40613" or "… with status code 503" for a dependency. <paramref name="related"/> is an exception logged
    /// with the failure, added because it often holds the detail the call itself doesn't.
    /// </summary>
    public static string Text(CallRecord call, CallRecord? related = null)
    {
        var text = new StringBuilder();
        switch (call.ItemType)
        {
            case "exception":
                AppendException(text, call);
                break;
            case "dependency":
                text.Append(call.DependencyType.Length > 0 ? call.DependencyType : "Dependency").Append(" call");
                if (call.Name.Length > 0)
                    text.Append(' ').Append(call.Name);
                if (call.Target.Length > 0 && !call.Name.Contains(call.Target, StringComparison.OrdinalIgnoreCase))
                    text.Append(" to ").Append(call.Target);
                text.Append(" failed").Append(CodePhrase(call.DependencyType, call.ResultCode, call.Target)).Append('.');
                if (call.Detail.Length > 0)
                    text.Append('\n').Append(Truncate(call.Detail, 600));
                break;
            case "request":
                text.Append(call.Name.Length > 0 ? call.Name : "The request").Append(" failed");
                if (call.ResultCode.Length > 0)
                    text.Append(int.TryParse(call.ResultCode, out _) ? $" with status code {call.ResultCode}" : $" with result code {call.ResultCode}");
                text.Append('.');
                break;
            default:
                text.Append(call.Detail.Length > 0 ? call.Detail : call.Name);
                break;
        }
        if (related is { ItemType: "exception" } ex && ex != call)
        {
            text.Append("\n\n");
            AppendException(text, ex);
        }
        return text.ToString();
    }

    /// <summary>
    /// An exception logged with a failed call, which usually holds the detail the call lacks: for a dependency, the next
    /// exception in the same service under the same parent; for a request, one logged inside it.
    /// </summary>
    public static CallRecord? RelatedException(IReadOnlyList<CallRecord> calls, CallRecord call) => call.ItemType switch
    {
        "dependency" => calls.FirstOrDefault(c => c.ItemType == "exception" && c.Role == call.Role && c.Timestamp >= call.Timestamp
                                                  && (c.ParentId.Length == 0 || c.ParentId == call.ParentId || c.ParentId == call.Id)),
        "request" when call.Id.Length > 0 => calls.FirstOrDefault(c => c.ItemType == "exception" && c.ParentId == call.Id),
        _ => null,
    };

    private static void AppendException(StringBuilder text, CallRecord ex)
    {
        var type = ex.Name.Length > 0 ? ex.Name : "Exception";
        var message = ex.OuterMessage.Length > 0 ? ex.OuterMessage : ex.Detail;
        // The shared rules look for "Namespace.SomeException: message"; a type without the suffix is still read for codes and hosts.
        text.Append(type).Append(": ").Append(message.Length > 0 ? Truncate(message, 800) : "(no message)");
        if (ex.InnermostMessage.Length > 0 && ex.InnermostMessage != message)
            text.Append("\n ---> ").Append(ex.InnermostType.Length > 0 ? ex.InnermostType : "Inner exception").Append(": ").Append(Truncate(ex.InnermostMessage, 800));
        if (ex.Method.Length > 0)
            text.Append("\n   at ").Append(ex.Method);
    }

    private static string CodePhrase(string type, string resultCode, string target)
    {
        var code = resultCode.Trim();
        if (code.Length == 0)
            return "";
        if (IsSql(type, target))
            return $" with Error Number:{code}";
        return int.TryParse(code, out var n) && n is 0 or (>= 100 and <= 599) ? $" with status code {code}" : $" with result code {code}";
    }

    public static bool IsSql(string? type, string? target) =>
        ((type ?? "").Contains("SQL", StringComparison.OrdinalIgnoreCase) && !(type ?? "").Contains("Cosmos", StringComparison.OrdinalIgnoreCase))
        || (string.IsNullOrEmpty(type) && (target ?? "").Contains(".database.windows.net", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>
/// Result codes as telemetry words them (see <see cref="CallErrors.Text"/>) that the shared rules don't already explain:
/// more SQL error numbers, no HTTP response at all, and cancelled or faulted calls.
/// </summary>
public sealed partial class TelemetryErrorKnowledge : IErrorKnowledge
{
    public Dependency? Describe(string host, int? port) => null;

    public IEnumerable<KnownError> Known(string text)
    {
        foreach (Match m in SqlNumber().Matches(text))
            if (Sql(m.Groups["n"].Value) is { } sql)
                yield return sql;
        if (NoResponse().IsMatch(text))
            yield return new KnownError("No response", "No HTTP status came back: the connection failed or was cut before the service answered (DNS, network path, TLS, or the caller's timeout).");
        if (ResultCode().Match(text) is { Success: true } r)
        {
            switch (r.Groups["code"].Value.ToLowerInvariant())
            {
                case "canceled" or "cancelled" or "taskcanceledexception" or "operationcanceledexception":
                    yield return new KnownError("Cancelled", "The call was cancelled before it finished: usually the caller's timeout, or the request that made it was abandoned (the user went away).");
                    break;
                case "faulted":
                    yield return new KnownError("Faulted", "The call threw instead of returning a result: the exception logged in the same operation has the reason.");
                    break;
            }
        }
    }

    // SQL error numbers the shared table doesn't cover.
    private static KnownError? Sql(string number) => number switch
    {
        "0" => new("SQL result 0", "No SQL error number: the call failed outside SQL Server itself, usually a client-side timeout, a dropped connection or an exhausted connection pool. The exception logged in the same operation has the detail."),
        "102" => new("SQL 102", "Incorrect syntax: the SQL the code sent isn't valid, often built from strings or meant for another SQL Server version."),
        "245" or "8114" => new($"SQL {number}", "Conversion failed: a value couldn't be converted to the column's or parameter's type (e.g. text into a number)."),
        "40549" => new("SQL 40549", "Session ended for a long-running transaction: break the work into smaller transactions."),
        "40552" => new("SQL 40552", "Session ended for excessive transaction log use: insert, update or delete in smaller batches."),
        "40553" => new("SQL 40553", "Session ended for excessive memory use: the query needs rewriting or fewer rows at a time."),
        "49918" or "49919" or "49920" => new($"SQL {number}", "Too many operations in progress on the server or subscription: wait and retry."),
        "42108" or "42109" => new($"SQL {number}", "The serverless database or pool is paused or still resuming: the first call after a quiet spell fails while it wakes. Retry, or set a longer auto-pause delay."),
        _ => null,
    };

    [GeneratedRegex(@"Error Number:\s*(?<n>-?\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlNumber();

    [GeneratedRegex(@"failed with status code 0\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoResponse();

    [GeneratedRegex(@"failed with result code (?<code>\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex ResultCode();
}
