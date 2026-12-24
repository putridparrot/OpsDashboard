using System.Text.RegularExpressions;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Explanations;

/// <summary>
/// Extra rules for the app's own error and blind-spot wording (permission gaps, reachability, health checks,
/// cancellations, JSON, Teams, plugins), on top of <see cref="ErrorInsights"/>. Pure and rules only, so it is unit tested.
/// </summary>
public static partial class ErrorWording
{
    private static readonly (Regex Pattern, Func<Match, KnownError?> Explain)[] Rules =
    [
        // Gaps: "kv-prod: no permission to list secrets (needs Key Vault Reader, or list in an access policy)".
        (new(@"no permission[^(\n]*\(needs (?<role>[^)\n]+)\)", RegexOptions.IgnoreCase),
            m => new("Missing role", $"The account the app signs in as needs {m.Groups["role"].Value.Trim()} on this resource or a scope above it. Ask an owner to assign it; the app only reads, so a reader role is enough.")),
        (new(@"no permission(?![^(\n]*\(needs )", RegexOptions.IgnoreCase),
            _ => new("No permission", "The account the app signs in as can't read this: usually a missing role assignment (a reader role for most things; a data-reader role for what's inside), or a firewall rule blocking this network.")),
        (new(@"firewall blocks this network|its firewall", RegexOptions.IgnoreCase),
            _ => new("Firewall", "The resource only accepts certain networks. From your machine that usually means the VPN, or it only allows its private endpoint: its networking settings say which.")),

        // Kubernetes RBAC: forbidden: User "x" cannot list resource "pods" in API group "" in the namespace "y".
        (new(@"forbidden: User ""(?<user>[^""]+)"" cannot (?<verb>\w+) resource ""(?<res>[^""]+)""(?:[^\n]*?in the namespace ""(?<ns>[^""]+)"")?", RegexOptions.IgnoreCase),
            m => new("Kubernetes RBAC", $"Kubernetes refused: {m.Groups["user"].Value} can't {m.Groups["verb"].Value} {m.Groups["res"].Value}{(m.Groups["ns"].Success ? $" in {m.Groups["ns"].Value}" : "")}. It needs a role binding that allows it (the built-in view role is enough to read).")),

        // Reachability from this machine.
        (new(@"could(?:n't| not) be reached|Connected to the VPN\?|\(private DNS\? VPN\?\)", RegexOptions.IgnoreCase),
            _ => new("Not reachable from here", "The app runs on your machine, so private addresses (private endpoints, internal hosts) only answer on the VPN or the office network. Check you're connected, then refresh.")),
        (new(@"host not found", RegexOptions.IgnoreCase),
            _ => new("Host not found", "The host name didn't resolve from this machine: a private DNS name that only resolves on the VPN, or a typo in the URL.")),
        (new(@"can't connect \((?<code>\w+)\)", RegexOptions.IgnoreCase), m => Socket(m.Groups["code"].Value)),
        (new(@"stopped updating", RegexOptions.IgnoreCase),
            _ => new("Gone quiet", "Every value from here stopped arriving while others carried on. Usually it became unreachable (VPN, private network), the app's access to it changed, or it was removed or renamed. The last run of the check that collects these values says which.")),

        // Health checks.
        (new(@"timed out after (?<s>\d+) s\b", RegexOptions.IgnoreCase),
            m => new("No answer", $"Nothing answered within {m.Groups["s"].Value} seconds: the service is hung or overloaded, its health check calls something slow, or a firewall or private network silently drops the traffic (VPN?).")),
        (new(@"Redirects \(often to a sign-in page\)", RegexOptions.IgnoreCase),
            _ => new("Redirect", "The URL answered with a redirect, usually to a sign-in page, so the check can't see the service's health. Point it at an endpoint that answers without signing in, such as /health or /healthz.")),
        (new(@"^\s*(?<code>[45]\d\d)(?::|\s*$)", RegexOptions.Multiline), m => ErrorInsights.Known($"status code {m.Groups["code"].Value}").FirstOrDefault()),
        (new(@"\bDegraded\b"),
            _ => new("Degraded", "The service is up, but its own health checks report a problem with something it depends on (a database, cache or queue). The response body names the check; the service's logs say why.")),

        // A check stopped by its time limit, or a call in it that gave up.
        (new(@"^\s*(?:A task was canceled|The operation was canceled)\.?\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline),
            _ => new("Cancelled", "The run was stopped: it took too long, or a call inside it gave up waiting. Something it calls is slow or not answering; narrow what it checks, or look at what it was waiting on.")),

        // JSON (imported settings).
        (new(@"LineNumber: (?<line>\d+) \| BytePositionInLine: (?<pos>\d+)", RegexOptions.IgnoreCase),
            m => new("Invalid JSON", $"The JSON isn't valid at line {int.Parse(m.Groups["line"].Value) + 1}, character {int.Parse(m.Groups["pos"].Value) + 1}: often a trailing comma, a missing quote or a missing closing brace.")),

        // Teams webhook.
        (new(@"Teams returned (?<code>\d{3})", RegexOptions.IgnoreCase), m => Teams(int.Parse(m.Groups["code"].Value))),
        (new(@"No Teams webhook is set", RegexOptions.IgnoreCase),
            _ => new("No webhook", "Nothing to post to: paste the channel's incoming webhook URL in Settings → Notifications.")),

        // Plugins.
        (new(@"Could not load (?:file or )?assembly '(?<a>[^,']+)", RegexOptions.IgnoreCase),
            m => new("Missing assembly", $"{m.Groups["a"].Value} couldn't be loaded: it's missing from the app's folder, or the app already has a different version of it. Rebuild the plugin against this version of the app.")),
        (new(@"TypeLoadException|MissingMethodException|ReflectionTypeLoadException|Method not found", RegexOptions.IgnoreCase),
            _ => new("Built for another version", "The plugin was built against a different version of the app or a library they share. Rebuild it against this version of the app.")),
        (new(@"BadImageFormatException", RegexOptions.IgnoreCase),
            _ => new("Not a .NET assembly", "A file in the plugin's folder isn't a .NET assembly for this machine: a native or 32-bit DLL, or a damaged copy.")),
    ];

    /// <summary>The app's own wordings recognised in the text, each with what it means. Duplicates are dropped.</summary>
    public static List<KnownError> Known(string? text)
    {
        var s = text ?? "";
        if (s.Trim().Length == 0)
            return [];
        return Rules.SelectMany(r => r.Pattern.Matches(s).Select(r.Explain))
            .OfType<KnownError>()
            .Where(k => k.Meaning.Length > 0)
            .DistinctBy(k => k.Code)
            .Take(4)
            .ToList();
    }

    /// <summary>What kind of failure the app's own wording describes, for text <see cref="ErrorInsights.Classify"/> doesn't place.</summary>
    public static FailureKind Classify(string? text)
    {
        var s = text ?? "";
        bool Has(params string[] words) => words.Any(w => s.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("host not found", "HostNotFound", "private DNS"))
            return FailureKind.Dns;
        if (Has("ConnectionRefused"))
            return FailureKind.Refused;
        if (Has("TimedOut", "HostUnreachable", "NetworkUnreachable", "could not be reached", "couldn't be reached", "Connected to the VPN?", "A task was canceled", "The operation was canceled"))
            return FailureKind.Timeout;
        if (Has("no permission", "firewall blocks", "forbidden: User"))
            return FailureKind.Auth;
        if (Has("Could not load file or assembly"))
            return FailureKind.NotFound;
        if (Has("BytePositionInLine", "No Teams webhook", "Redirects (often to a sign-in page)"))
            return FailureKind.Config;
        return FailureKind.Unknown;
    }

    /// <summary>
    /// The shared diagnosis with the app's own rules merged in: their known errors added, and their kind of failure
    /// used when the shared rules found none. Host names inside URLs are dependencies too.
    /// </summary>
    public static ErrorDiagnosis Diagnose(string? text, IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        var d = ErrorInsights.Diagnose(text ?? "", knowledge);
        var extra = Known(text);
        var kind = d.Kind != FailureKind.Unknown ? d.Kind : Classify(text);
        // The shared rules skip host names inside URLs; health check and finding details are mostly URLs.
        var urlHosts = UrlHost().Matches(text ?? "")
            .Select(m => m.Groups["port"].Success ? $"{m.Groups["host"].Value}:{m.Groups["port"].Value}" : m.Groups["host"].Value);
        var fromUrls = ErrorInsights.Dependencies(" " + string.Join(" ", urlHosts) + " ", knowledge)
            .Where(u => d.Dependencies.All(x => !x.Host.Equals(u.Host, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return extra.Count == 0 && kind == d.Kind && fromUrls.Count == 0 ? d : d with
        {
            Known = [.. d.Known.Concat(extra).DistinctBy(k => k.Code)],
            Kind = kind,
            Dependencies = [.. d.Dependencies, .. fromUrls],
        };
    }

    [GeneratedRegex(@"https?://(?<host>[a-z0-9-]+(?:\.[a-z0-9-]+)+)(?::(?<port>\d{2,5}))?", RegexOptions.IgnoreCase)]
    private static partial Regex UrlHost();

    /// <summary>
    /// Worth a "Why?": the text names an exception, a recognised error or a kind of failure. A host name alone isn't
    /// enough (plenty of finding details name hosts without being errors).
    /// </summary>
    public static bool WorthExplaining(ErrorDiagnosis d) => d.ExceptionType is not null || d.Known.Count > 0 || d.Kind != FailureKind.Unknown;

    /// <summary>
    /// The likely cause for a finding of warning or worse whose detail says something the rules recognise, or null. An
    /// error naming only a host still gets one (the host is looked up in the cloud); a warning needs a recognised error
    /// or kind of failure, and info never does.
    /// </summary>
    public static ErrorDiagnosis? ForFinding(Severity severity, string? detail, IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        if (severity < Severity.Warning || string.IsNullOrWhiteSpace(detail))
            return null;
        var d = Diagnose(detail, knowledge);
        return severity >= Severity.Error ? (d.HasFindings ? d : null) : WorthExplaining(d) ? d : null;
    }

    /// <summary>The text for a health check result: its URL (so the host is looked up) and the status code in words the shared rules read.</summary>
    public static string HealthCheckText(string url, int? statusCode, string? detail) =>
        string.Join("\n", new[] { $"GET {url}", statusCode is { } code && code >= 300 ? $"Status code {code}" : null, detail }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private static KnownError Socket(string code) => code switch
    {
        "ConnectionRefused" => new("Connection refused", "Something at that address refused the connection: nothing is listening on that port (the service is stopped or starting), or the URL has the wrong port."),
        "TimedOut" => new("Connect timed out", "No answer to the connection attempt: a firewall, security group or private network in the way (VPN?), or the host is down."),
        "HostUnreachable" or "NetworkUnreachable" => new("No route", "This machine has no route to that address: usually a private network that needs the VPN."),
        "ConnectionReset" => new("Connection reset", "The other end dropped the connection: a proxy or firewall cutting it, a TLS mismatch, or the service crashing mid-request."),
        "HostNotFound" or "NoData" => new("Host not found", "The host name didn't resolve from this machine: a private DNS name that only resolves on the VPN, or a typo in the URL."),
        _ => new($"Socket {code}", $"The connection failed at the network level ({code}): the network path between this machine and the service."),
    };

    private static KnownError Teams(int code) => code switch
    {
        400 => new("Teams 400", "Teams rejected the message: the webhook may be a Workflows flow expecting a different format, or the message is too long."),
        401 or 403 or 404 or 410 => new($"Teams {code}", "The webhook no longer exists or has been turned off (removed connector, deleted flow or channel). Create a new one and update Settings → Notifications."),
        429 => new("Teams 429", "Teams is throttling the webhook: too many messages in a short time. Later posts should go through."),
        >= 500 => new($"Teams {code}", "Teams had a problem of its own; try again later."),
        _ => new($"Teams {code}", ""),
    };
}
