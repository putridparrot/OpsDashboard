using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Expiry;

/// <summary>Something that stops working on a date: a secret, a certificate, an app registration's credential.</summary>
/// <param name="Kind">What it is, in words, e.g. "Key Vault secret" or "TLS certificate".</param>
/// <param name="Container">Where it lives: the vault, the app registration or the host.</param>
public sealed record ExpiringItem(string Kind, string Name, string Container, DateTimeOffset? ExpiresAt)
{
    public string? Provider { get; init; }
    public string? EnvironmentName { get; init; }
    public string? ResourceId { get; init; }

    /// <summary>Where to see or rotate it (the provider's portal, the site).</summary>
    public string? Url { get; init; }

    /// <summary>Something wrong besides the date, e.g. a TLS certificate this machine doesn't trust.</summary>
    public string? Problem { get; init; }

    /// <summary>Stable as it gets closer to expiry, so its finding escalates rather than duplicates.</summary>
    public string Key => $"{Kind}|{Container}|{Name}".ToLowerInvariant();
}

public static class ExpiryKinds
{
    public const string TlsCertificate = "TLS certificate";
}

public static class ExpiryRules
{
    /// <summary>Expired is critical, within <paramref name="errorDays"/> an error, within <paramref name="warnDays"/> a warning; otherwise fine (null).</summary>
    public static Severity? SeverityOf(ExpiringItem item, DateTimeOffset now, int warnDays = 30, int errorDays = 7)
    {
        if (item.Problem is not null)
            return Severity.Error;
        if (item.ExpiresAt is not { } expires)
            return null;
        var days = (expires - now).TotalDays;
        return days <= 0 ? Severity.Critical
            : days <= errorDays ? Severity.Error
            : days <= warnDays ? Severity.Warning
            : null;
    }

    /// <summary>"expires in 5 days (03 Nov 2026)", "expired 2 days ago (…)", or the problem when there's no date.</summary>
    public static string Describe(ExpiringItem item, DateTimeOffset now)
    {
        if (item.ExpiresAt is not { } expires)
            return item.Problem ?? "no expiry date";
        var days = (int)Math.Floor((expires - now).TotalDays);
        var when = days < 0 ? $"expired {-days} day{(days == -1 ? "" : "s")} ago" : days == 0 ? "expires today" : $"expires in {days} day{(days == 1 ? "" : "s")}";
        return $"{when} ({expires.ToLocalTime():dd MMM yyyy})" + (item.Problem is { } p ? $"; {p}" : "");
    }

    public static FindingReport Finding(ExpiringItem item, Severity severity, DateTimeOffset now) =>
        new($"expiry|{item.Key}", severity, $"{item.Kind} {item.Name} ({item.Container}) {Describe(item, now)}",
            item.Problem is not null && item.ExpiresAt is null
                ? $"{item.Problem}. Clients that check the certificate will refuse to connect."
                : "Whatever uses it starts failing to authenticate or connect when it expires. Rotate it and update whatever reads it.")
        {
            Provider = item.Provider,
            ResourceId = item.ResourceId,
            EnvironmentName = item.EnvironmentName,
            Evidence = [new EvidenceLink("Expiring soon", "expiry"), .. item.Url is null ? Array.Empty<EvidenceLink>() : [new EvidenceLink($"Open {item.Container}", item.Url)]],
        };
}

/// <summary>
/// Implemented by cloud plugins that know about things that expire: vault secrets and certificates (from metadata, never
/// values), and the credentials of app registrations. Read-only.
/// </summary>
public interface IExpiryProvider
{
    string Provider { get; }

    string SourceName { get; }

    /// <summary>Items in these scopes (e.g. the vaults in an environment's subscriptions).</summary>
    Task<ProviderResult<IReadOnlyList<ExpiringItem>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);

    /// <summary>Items that belong to your account rather than an environment (e.g. app registrations you own).</summary>
    Task<ProviderResult<IReadOnlyList<ExpiringItem>>> ListAccountWideAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ProviderResult<IReadOnlyList<ExpiringItem>>([], []));
}
