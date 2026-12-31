using System.Text.RegularExpressions;
using OpsDashboard.Core.Health;

namespace OpsDashboard.Plugins.Cloudflare;

/// <summary>
/// "Is it Cloudflare or us?" for one HTTP answer, from its status, headers and body. Follows Cloudflare's own documentation of its 5xx
/// errors, cf-cache-status and cf-mitigated.
/// </summary>
public sealed partial class CloudflareEdge : IEdgeDetector
{
    private const string Name = "Cloudflare";

    public EdgeAnswer? Read(int statusCode, IReadOnlyDictionary<string, string> headers, string body)
    {
        if (!headers.TryGetValue("cf-ray", out var ray) || string.IsNullOrWhiteSpace(ray))
            return null;
        var (by, meaning) = Judge(statusCode, headers, body.Trim());
        return new EdgeAnswer(Name, by, meaning) { RequestId = $"Ray ID {ray.Trim()}" };
    }

    private static (AnsweredBy By, string Meaning) Judge(int status, IReadOnlyDictionary<string, string> headers, string body)
    {
        if (Header(headers, "cf-mitigated").Equals("challenge", StringComparison.OrdinalIgnoreCase))
            return (AnsweredBy.Edge, "Cloudflare answered with a check for bots, so the request never reached your server. Let this check through with a WAF or bot rule, or point it at the server directly.");
        if (status is >= 300 and < 400 && Uri.TryCreate(Header(headers, "location"), UriKind.Absolute, out var to)
            && to.Host.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase))
            return (AnsweredBy.Edge, "Cloudflare Access wants a sign-in first, so the request never reached your server. Let the health path through with a bypass policy.");

        // Its 1xxx errors say more than the status they come with.
        if (ErrorCode(body) is { } code)
        {
            switch (code)
            {
                case 1000 or 1001 or 1016 or 1033:
                    return (AnsweredBy.EdgeOriginFailed, $"Cloudflare wrote this answer (its error {code}) because it couldn't reach your server.");
                case >= 1100 and < 1200:
                    return (AnsweredBy.Edge, $"A Cloudflare Worker in front of your server failed (Cloudflare's error {code}). The Worker's own logs say why.");
                case >= 1000 and < 2000:
                    return (AnsweredBy.Edge, $"Cloudflare stopped the request itself (its error {code}), so it never reached your server. Check the firewall and rate limiting rules on the site.");
            }
        }

        if (status is >= 520 and <= 526 or 530)
            return (AnsweredBy.EdgeOriginFailed, "Cloudflare wrote this answer because your server, or the way to it, failed. Look there first.");

        if (status is 502 or 504)
        {
            // Counter-intuitive, but documented: the branded page replaces a 502 or 504 your server sent; a bare one is Cloudflare's.
            if (Branded().IsMatch(body))
                return (AnsweredBy.Origin, $"The page is Cloudflare's, but it shows that one when your own server (or a proxy there) answers {status}.");
            if (body.Length == 0 || Bare().IsMatch(body))
                return (AnsweredBy.Edge, $"Cloudflare seems to have made this {status} itself: it shows its full error page when the {status} comes from your server. Check Cloudflare's status, and its logs for the Ray ID.");
            if (ErrorCode(body) is not null)
                return (AnsweredBy.Unclear, $"Cloudflare replaced the original answer, so this {status} could be your server's or its own. Your server's logs for that time will say whether the request arrived.");
        }

        return Header(headers, "cf-cache-status").ToUpperInvariant() switch
        {
            "HIT" or "STALE" or "UPDATING" => (AnsweredBy.EdgeCache, "This came from Cloudflare's cache without waiting for your server, so it doesn't show whether the server is up. Leave the health path out of the cache."),
            "MISS" or "EXPIRED" or "BYPASS" or "DYNAMIC" or "REVALIDATED" => (AnsweredBy.Origin, "Your server gave this answer; Cloudflare only passed it on."),
            "NONE" or "UNKNOWN" or "NONE/UNKNOWN" => (AnsweredBy.Edge, "Cloudflare made this answer itself (a firewall rule, a redirect or a Worker), not your server."),
            _ => (AnsweredBy.Unclear, "This came through Cloudflare, with nothing to say whether it or your server wrote it."),
        };
    }

    private static string Header(IReadOnlyDictionary<string, string> headers, string name) => headers.GetValueOrDefault(name, "").Trim();

    /// <summary>The code when the whole body is "error code: 1020", as Cloudflare answers programs, or its error page shows one.</summary>
    private static int? ErrorCode(string body)
    {
        var match = PlainCode().Match(body);
        if (!match.Success && Branded().IsMatch(body))
            match = PageCode().Match(body);
        return match.Success ? int.Parse(match.Groups["c"].Value) : null;
    }

    [GeneratedRegex(@"^error code: (?<c>\d{3,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainCode();

    [GeneratedRegex(@"cf-error-code""?>\s*(?<c>1\d{3})\b|\bError(?:\s|<[^>]*>)+(?<c>1\d{3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex PageCode();

    // Its full error page, as opposed to the bare one-line page below.
    [GeneratedRegex(@"cf-error-details|cf-error-code|cf-wrapper|\| Cloudflare</title>", RegexOptions.IgnoreCase)]
    private static partial Regex Branded();

    [GeneratedRegex(@"<center>\s*cloudflare(?:-nginx)?\s*</center>", RegexOptions.IgnoreCase)]
    private static partial Regex Bare();
}
