using System.Net;
using System.Reflection;

namespace OpsDashboard.Core.Model;

/// <summary>The raw facts about a failure that explanation rules match against.</summary>
public sealed record ProblemContext(string Operation, string Message)
{
    public string? Provider { get; init; }
    public int? StatusCode { get; init; }
    public string? ErrorCode { get; init; }

    /// <summary>Exception type names, outermost first.</summary>
    public IReadOnlyList<string> ErrorTypes { get; init; } = [];

    /// <summary>What was being looked at, e.g. a subscription id.</summary>
    public string? Target { get; init; }

    public bool MessageContains(string text) => Message.Contains(text, StringComparison.OrdinalIgnoreCase);

    public bool HasErrorType(string typeName) => ErrorTypes.Contains(typeName, StringComparer.Ordinal);

    public bool HasErrorCode(string code) => string.Equals(ErrorCode, code, StringComparison.OrdinalIgnoreCase);

    public bool IsProvider(string provider) => string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds a context from an exception chain. Status and error codes are read by convention (an int
    /// <c>Status</c>/<c>StatusCode</c> and a string <c>ErrorCode</c> property), which covers the Azure, AWS and
    /// Google SDK exceptions without the core referencing them.
    /// </summary>
    public static ProblemContext FromException(Exception ex, string operation, string? provider = null, string? target = null)
    {
        var chain = new List<Exception>();
        for (var e = ex; e is not null && chain.Count < 10; e = e.InnerException)
        {
            chain.Add(e);
            if (e is AggregateException { InnerExceptions.Count: > 1 } aggregate)
            {
                chain.AddRange(aggregate.InnerExceptions);
                break;
            }
        }

        int? status = null;
        string? code = null;
        foreach (var e in chain)
        {
            status ??= ReadStatus(e);
            code ??= ReadString(e, "ErrorCode");
        }

        return new ProblemContext(operation, string.Join(" → ", chain.Select(e => e.Message).Distinct()))
        {
            Provider = provider,
            StatusCode = status,
            ErrorCode = code,
            ErrorTypes = chain.Select(e => e.GetType().Name).ToList(),
            Target = target,
        };
    }

    private static int? ReadStatus(Exception e)
    {
        if (e is HttpRequestException { StatusCode: { } httpStatus })
            return (int)httpStatus;

        foreach (var name in new[] { "Status", "StatusCode" })
        {
            var value = e.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(e);
            switch (value)
            {
                case int i when i > 0: return i;
                case HttpStatusCode h: return (int)h;
            }
        }
        return null;
    }

    private static string? ReadString(Exception e, string name) =>
        e.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(e) is string { Length: > 0 } s
            ? s
            : null;
}
