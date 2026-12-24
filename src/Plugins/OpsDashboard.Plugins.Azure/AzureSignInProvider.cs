using System.Text;
using System.Text.Json;
using Azure.Core;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

public sealed class AzureSignInProvider(TokenCredential credential, ExplanationEngine explanations) : ISignInProvider
{
    internal const string ManagementScope = "https://management.azure.com/.default";
    private const string Method = "Azure CLI (or azd / Azure PowerShell) login";

    public string Provider => ProviderNames.Azure;

    public string DisplayName => "Azure";

    public async Task<SignInStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        // Asks the CLI afresh, so signing in again (or as someone else) is picked up by everything from here on.
        (credential as CachedTokenCredential)?.Clear();
        try
        {
            var token = await credential.GetTokenAsync(new TokenRequestContext([ManagementScope]), cancellationToken);
            var claims = TokenClaims.Read(token.Token);
            return new SignInStatus(true, Method, claims.Account, claims.TenantId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new SignInStatus(false, Method)
            {
                Problem = explanations.Explain(ex, "Signing in to Azure", ProviderNames.Azure),
            };
        }
    }
}

/// <summary>Reads who you are from an access token's payload. The signature isn't checked: it's for display only.</summary>
internal sealed record TokenClaims(string? Account, string? TenantId)
{
    /// <summary>The signed-in identity's object id ("oid"), used as the user name for Entra sign-in to data planes.</summary>
    public string? ObjectId { get; init; }

    public static TokenClaims Read(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2)
            return new TokenClaims(null, null);

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            var root = doc.RootElement;
            return new TokenClaims(
                First(root, "upn", "unique_name", "preferred_username", "email", "appid"),
                First(root, "tid"))
            {
                ObjectId = First(root, "oid"),
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return new TokenClaims(null, null);
        }
    }

    private static string? First(JsonElement root, params string[] names) =>
        names.Select(n => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));
}
