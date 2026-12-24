using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Core.Expiry;

/// <summary>
/// The TLS certificate a host presents, and whether this machine trusts it for that name. Only a TLS handshake: no
/// request is sent and nothing is logged in to.
/// </summary>
public static class TlsCertificates
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Source = "TLS certificates";

    /// <summary>"https://orders.example.com:8443/health" or "orders.example.com" → host, port and how to show it.</summary>
    public static (string Host, int Port, string Display)? Parse(string? entry)
    {
        var text = (entry ?? "").Trim();
        if (text.Length == 0)
            return null;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0)
            return null;
        var port = uri.IsDefaultPort ? 443 : uri.Port;
        return (uri.Host, port, port == 443 ? uri.Host : $"{uri.Host}:{port}");
    }

    /// <summary>Hosts listed, and the hosts of https health checks, once each.</summary>
    public static IReadOnlyList<(string Host, int Port, string Display, string? EnvironmentName)> Targets(
        IEnumerable<string> hosts, IEnumerable<(string Url, string? EnvironmentName)> healthChecks) =>
        hosts.Select(h => (Entry: h, Env: (string?)null))
            .Concat(healthChecks.Select(h => (Entry: h.Url, Env: h.EnvironmentName)))
            .Select(x => Parse(x.Entry) is { } t ? (t.Host, t.Port, t.Display, x.Env) : ((string, int, string, string?)?)null)
            .OfType<(string Host, int Port, string Display, string? EnvironmentName)>()
            .GroupBy(t => t.Display, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    /// <summary>Why a policy error matters, in words; null when the certificate is fine.</summary>
    public static string? Problem(SslPolicyErrors errors, string host) =>
        errors == SslPolicyErrors.None ? null
        : errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? $"certificate isn't valid for {host}"
        : errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable) ? "no certificate was presented"
        : "certificate isn't trusted (chain error)";

    public static async Task<(IReadOnlyList<ExpiringItem> Items, IReadOnlyList<BlindSpot> BlindSpots)> CheckAsync(
        IReadOnlyList<(string Host, int Port, string Display, string? EnvironmentName)> targets, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(targets.Select(t => CheckOneAsync(t.Host, t.Port, t.Display, t.EnvironmentName, cancellationToken)));
        return (results.Select(r => r.Item).OfType<ExpiringItem>().ToList(), results.Select(r => r.BlindSpot).OfType<BlindSpot>().ToList());
    }

    private static async Task<(ExpiringItem? Item, BlindSpot? BlindSpot)> CheckOneAsync(string host, int port, string display, string? environment, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timeout.Token);
            X509Certificate2? presented = null;
            var errors = SslPolicyErrors.None;
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, e) =>
            {
                presented = cert is null ? null : X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                errors = e;
                return true; // read the certificate even when it isn't trusted, and say why
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);
            using (presented)
            {
                return (new ExpiringItem(ExpiryKinds.TlsCertificate, presented?.GetNameInfo(X509NameType.SimpleName, false) ?? host, display,
                    presented is null ? null : new DateTimeOffset(presented.NotAfter.ToUniversalTime(), TimeSpan.Zero))
                {
                    Problem = Problem(errors, host),
                    Url = $"https://{display}",
                    EnvironmentName = environment,
                }, null);
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException
                                   && !cancellationToken.IsCancellationRequested)
        {
            // A failed handshake says "see inner exception"; the inner one has the reason.
            var reason = ex is OperationCanceledException ? $"no answer within {Timeout.TotalSeconds:0} seconds"
                : ex.InnerException is { } inner && inner.Message != ex.Message ? $"{ex.Message.Split('\n')[0]} {inner.Message.Split('\n')[0]}"
                : ex.Message.Split('\n')[0];
            return (null, new BlindSpot(Source, display, $"Couldn't connect: {reason}"));
        }
    }
}
