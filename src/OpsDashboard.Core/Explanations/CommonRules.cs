using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

/// <summary>Cloud-neutral rules. They run after provider rules, which can say something more specific.</summary>
public static class CommonRules
{
    public const int Order = 1000;

    public static IReadOnlyList<IExplanationRule> All { get; } =
    [
        new PatternRule("core.throttled", Order,
            p => p.StatusCode == 429 || p.MessageContains("TooManyRequests") || p.MessageContains("rate limit"),
            p => new Explanation("core.throttled",
                "Being rate limited",
                $"The provider is throttling requests while {Lower(p.Operation)}. This is temporary.",
                ["Wait a minute and refresh.", "Use a longer auto-refresh interval on busy pages."])),

        new PatternRule("core.timeout", Order,
            p => p.HasErrorType(nameof(TimeoutException)) || p.HasErrorType(nameof(TaskCanceledException))
                 || p.StatusCode is 408 or 504,
            p => new Explanation("core.timeout",
                "Took too long",
                $"No answer arrived in time while {Lower(p.Operation)}. The service may be slow, or the network may be dropping the connection.",
                ["Refresh to try again.", "Check your VPN or proxy if this keeps happening."])),

        new PatternRule("core.unreachable", Order,
            p => p.HasErrorType("SocketException")
                 || (p.HasErrorType(nameof(HttpRequestException)) && p.StatusCode is null)
                 || p.MessageContains("No such host") || p.MessageContains("name resolution"),
            p => new Explanation("core.unreachable",
                "Couldn't reach the service",
                $"The network call failed before any answer came back while {Lower(p.Operation)}: you may be offline, on the wrong VPN, or behind a proxy that blocks it.",
                ["Check you're online and on the right VPN.", "If you use a proxy, check HTTPS_PROXY is set for this app."])),

        new PatternRule("core.unauthorized", Order,
            p => p.StatusCode == 401,
            p => new Explanation("core.unauthorized",
                "Sign-in rejected",
                "The service didn't accept your sign-in. It has probably expired, or it's for a different tenant or account.",
                ["Sign in again with your cloud CLI.", "Check the CLI is pointed at the right tenant or account."])),

        new PatternRule("core.forbidden", Order,
            p => p.StatusCode == 403,
            p => new Explanation("core.forbidden",
                "No permission",
                $"You're signed in, but your identity isn't allowed to read this{Target(p)}. Read-only roles are enough for this dashboard.",
                ["Ask for a read-only role (e.g. Reader) on the scope.", "Check you're signed in as the identity you expect."])),

        new PatternRule("core.not-found", Order,
            p => p.StatusCode == 404,
            p => new Explanation("core.not-found",
                "Not found",
                $"The provider says this doesn't exist{Target(p)}. It may have been deleted or renamed, or the id in your settings is wrong.",
                ["Check the scope ids in Settings → Environments."])),

        new PatternRule("core.provider-error", Order,
            p => p.StatusCode is >= 500 and <= 599,
            p => new Explanation("core.provider-error",
                "Provider-side error",
                "The cloud provider returned a server error. This is usually on their side and short-lived.",
                ["Refresh in a few minutes.", "Check the provider's status page if it continues."])),
    ];

    private static string Lower(string operation) =>
        operation.Length == 0 ? operation : char.ToLowerInvariant(operation[0]) + operation[1..];

    private static string Target(ProblemContext p) => p.Target is null ? "" : $" ({p.Target})";
}
