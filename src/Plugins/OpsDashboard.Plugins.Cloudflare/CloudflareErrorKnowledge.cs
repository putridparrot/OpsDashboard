using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Cloudflare;

/// <summary>
/// What Cloudflare's errors mean. Mostly it answers "is it Cloudflare or us?": codes 520 to 526 are Cloudflare reporting that the
/// server behind it (the origin) failed. Reads text only; never calls Cloudflare.
/// </summary>
public sealed class CloudflareErrorKnowledge : IErrorKnowledge
{
    // The host's suffix, the service, and what the status page calls it.
    private static readonly (string Suffix, string Service, string[] OnStatusPage)[] Hosts =
    [
        (".workers.dev", "Cloudflare Workers", ["Workers"]),
        (".pages.dev", "Cloudflare Pages", ["Pages"]),
        (".r2.cloudflarestorage.com", "Cloudflare R2", ["R2"]),
        (".cfargotunnel.com", "Cloudflare Tunnel", ["Tunnel"]),
        (".trycloudflare.com", "Cloudflare Tunnel", ["Tunnel"]),
    ];

    private static readonly string[] ApiOnStatusPage = ["API"];

    public Dependency? Describe(string host, int? port)
    {
        if (host == "api.cloudflare.com")
            return new Dependency(host, port, "Cloudflare API") { Provider = ProviderNames.Cloudflare, StatusNames = ApiOnStatusPage };
        foreach (var (suffix, service, onStatusPage) in Hosts)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return new Dependency(host, port, service) { Provider = ProviderNames.Cloudflare, ResourceName = host.Split('.')[0], StatusNames = onStatusPage };
        }
        return null;
    }

    // Docs, support and dashboard links, as on its error pages.
    public bool IsNoise(string host) => host == "cloudflare.com" || host.EndsWith(".cloudflare.com", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<KnownError> Known(string text)
    {
        var isCloudflare = Evidence.IsMatch(text);
        return Patterns.Where(p => isCloudflare || !p.NeedsEvidence).SelectMany(p => p.Pattern.Matches(text).Select(p.Explain)).Where(k => k.Meaning.Length > 0);
    }

    private static readonly Regex Evidence = new(@"cloudflare|\bcf-ray\b|\bRay ID\b", RegexOptions.IgnoreCase);

    private static readonly (Regex Pattern, bool NeedsEvidence, Func<Match, KnownError> Explain)[] Patterns =
    [
        // Its 1xxx errors. The bare body is exactly "error code: 1020"; MySQL also says "Error Code: 1020. …", so anything else needs evidence.
        (new(@"^error code: (?<c>1\d{3})\s*$", RegexOptions.Multiline), false, m => Code(m.Groups["c"].Value)),
        (new(@"\berror(?: code)?:? (?<c>1\d{3})\b", RegexOptions.IgnoreCase), true, m => Code(m.Groups["c"].Value)),
        (new(@"\berror(?: code)?:? (?<c>52[0-6]|530)\b", RegexOptions.IgnoreCase), true, m => Http(m.Groups["c"].Value)),

        // As an HTTP status these numbers are Cloudflare's own.
        (new(@"(?:status ?code[:=]?\s*|\bstatus[:=]\s*|\bHTTP(?:/\d(?:\.\d)?)?\s+|does not indicate success:\s*)(?<c>52[0-6]|530)\b|^\s*(?<c>52[0-6]|530):\s", RegexOptions.IgnoreCase | RegexOptions.Multiline), false,
            m => Http(m.Groups["c"].Value)),

        (new(@"<title>Just a moment\.\.\.</title>|cf-mitigated: challenge|Attention Required! \| Cloudflare", RegexOptions.IgnoreCase), false,
            _ => new("Cloudflare challenge", "Cloudflare answered with a page to check for bots, which a program can't pass, so the request never reached your server. Let this caller through with a WAF or bot rule, or call the origin another way.") { Kind = FailureKind.Auth }),
    ];

    private static KnownError Http(string code) => code switch
    {
        "520" => Origin(code, "Your server gave Cloudflare an empty or invalid answer, or cut the connection. It often crashed on that request, or sent headers that are too large. Look in its logs at that time.", FailureKind.Unknown),
        "521" => Origin(code, "Your server refused Cloudflare's connection: the web server is down or not listening on that port, or a firewall there blocks Cloudflare's addresses.", FailureKind.Refused),
        "522" => Origin(code, "Cloudflare couldn't open a connection to your server in time: it's overloaded or off, its address in Cloudflare's DNS is wrong, or a firewall silently drops Cloudflare's traffic.", FailureKind.Timeout),
        "523" => Origin(code, "Cloudflare found no route to your server: usually its address changed and the DNS record in Cloudflare wasn't updated.", FailureKind.Dns),
        "524" => Origin(code, "Cloudflare connected to your server, but the answer took too long (100 seconds or so by default). Find what's slow, or move long work to the background.", FailureKind.Timeout),
        "525" => Origin(code, "The TLS handshake between Cloudflare and your server failed: no certificate for that host name there, port 443 closed, or no cipher in common.", FailureKind.Tls),
        "526" => Origin(code, "Cloudflare doesn't trust your server's certificate (with the Full (strict) setting): it has expired, is self-signed, or is for another name.", FailureKind.Tls),
        "530" => Origin(code, "Cloudflare couldn't reach your server. The page also shows a 1xxx error with the actual reason, often 1016 (its host name doesn't resolve) or 1033 (its tunnel isn't connected).", FailureKind.Unknown),
        _ => new($"HTTP {code}", ""),
    };

    private static KnownError Origin(string code, string meaning, FailureKind kind) => new($"HTTP {code}", meaning) { Kind = kind };

    private static KnownError Code(string code) => code switch
    {
        "1000" => Error(code, "The DNS record in Cloudflare points at an address that isn't allowed, usually one of Cloudflare's own.", FailureKind.Config),
        "1001" => Error(code, "Cloudflare couldn't resolve the requested host name: a wrong or recently changed DNS record, or a CNAME to a Cloudflare site that no longer exists.", FailureKind.Dns),
        "1006" or "1007" or "1008" => Error(code, "The site's owner has blocked the caller's IP address in Cloudflare.", FailureKind.Auth),
        "1009" => Error(code, "The site blocks the country or region the caller's address is in.", FailureKind.Auth),
        "1010" => Error(code, "Cloudflare blocked the caller because of its browser signature, which often happens to scripts and monitoring tools.", FailureKind.Auth),
        "1015" => Error(code, "The caller hit a rate limit set on the site in Cloudflare: slow down, or change the rate limiting rule if this caller is yours.", FailureKind.Throttled),
        "1016" => Error(code, "Cloudflare can't resolve your server's host name: the DNS record it points to is missing or wrong.", FailureKind.Dns),
        "1020" => Error(code, "A firewall (WAF) rule on the site blocked the request. If it's yours, the Ray ID finds the rule in Cloudflare's security events.", FailureKind.Auth),
        "1033" => Error(code, "The Cloudflare Tunnel to your server isn't connected: cloudflared has stopped, or can't get out of its network.", FailureKind.Refused),
        "1101" => Error(code, "The Cloudflare Worker threw an exception: its own logs say where.", FailureKind.Unknown),
        "1102" => Error(code, "The Cloudflare Worker used more CPU time than its plan allows.", FailureKind.Capacity),
        _ => new($"Cloudflare {code}", ""),
    };

    private static KnownError Error(string code, string meaning, FailureKind kind) => new($"Cloudflare {code}", meaning) { Kind = kind };
}
