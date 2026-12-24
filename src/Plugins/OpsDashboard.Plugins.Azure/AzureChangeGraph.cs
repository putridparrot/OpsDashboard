using System.Globalization;
using System.Text.Json;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Azure's own change log (Resource Graph <c>resourcechanges</c>) and configuration changes, as change events. Pure, so it's unit tested.</summary>
internal static class AzureChangeGraph
{
    public const string ResourceChangesSource = "Azure resource changes";
    public const string ConfigChangesSource = "Azure configuration changes";
    public const int MaxResourceChanges = 500;

    /// <summary>Resource Graph keeps changes for 14 days.</summary>
    public static readonly TimeSpan ResourceChangeHistory = TimeSpan.FromDays(14);

    public static string ResourceChangesQuery(IReadOnlyList<CloudScope> scopes, DateTimeOffset from, DateTimeOffset to) =>
        $"""
        resourcechanges
        | where {ResourceGraph.ScopeFilter(scopes)}
        | extend changeTime = todatetime(properties.changeAttributes.timestamp)
        | where changeTime between (datetime({Iso(from)}) .. datetime({Iso(to)}))
        | project changeTime, target = tostring(properties.targetResourceId), targetType = tostring(properties.targetResourceType),
            changeType = tostring(properties.changeType), changedBy = tostring(properties.changeAttributes.changedBy),
            clientType = tostring(properties.changeAttributes.clientType), operation = tostring(properties.changeAttributes.operation),
            changeCount = toint(properties.changeAttributes.changesCount)
        | order by changeTime desc
        """.Replace("\r", "");

    public static IReadOnlyList<ChangeEvent> ParseResourceChanges(string json, string environment)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var changes = new List<ChangeEvent>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (Time(row, "changeTime") is not { } at || Str(row, "target") is not { Length: > 0 } target)
                continue;
            var name = target.TrimEnd('/')[(target.TrimEnd('/').LastIndexOf('/') + 1)..];
            var verb = Str(row, "changeType") switch
            {
                "Create" => "created",
                "Delete" => "deleted",
                "Update" => "updated",
                var other => other?.ToLowerInvariant() ?? "changed",
            };
            var type = Str(row, "targetType") is { Length: > 0 } t ? ShortType(t) : "";
            var count = Int(row, "changeCount") is > 0 and var n ? $"{n} propert{(n == 1 ? "y" : "ies")}" : null;
            changes.Add(new ChangeEvent(at, $"{type} {name} {verb}".Trim(), ChangeKind.Infrastructure, ResourceChangesSource)
            {
                Detail = string.Join(" · ", new[] { count, Str(row, "operation"), Str(row, "clientType") }.Where(s => !string.IsNullOrWhiteSpace(s))),
                Actor = Str(row, "changedBy") is { Length: > 0 } by && !by.Equals("Unspecified", StringComparison.OrdinalIgnoreCase) ? by : null,
                Provider = ProviderNames.Azure,
                EnvironmentName = environment,
                ResourceId = target,
                Url = $"https://portal.azure.com/#@/resource{target}/changeAnalysis",
            });
        }
        return changes;
    }

    /// <summary>"Microsoft.Web/sites" → "sites"; "Microsoft.Sql/servers/databases" → "databases".</summary>
    public static string ShortType(string type) => type[(type.LastIndexOf('/') + 1)..];

    // ---- configuration (App Configuration and Key Vault) ----

    public const string AppConfigurationType = "microsoft.appconfiguration/configurationstores";
    public const string KeyVaultType = "microsoft.keyvault/vaults";
    public const string FeatureFlagPrefix = ".appconfig.featureflag/";
    private const string KeyVaultReference = "application/vnd.microsoft.appconfig.keyvaultref+json";

    public sealed record ConfigStore(string Id, string Name, string Type, string Endpoint);

    public static string ConfigStoresQuery(IReadOnlyList<CloudScope> scopes) =>
        $"""
        Resources
        | where type in~ ('{AppConfigurationType}', '{KeyVaultType}')
        | where {ResourceGraph.ScopeFilter(scopes)}
        | project id, name, type = tolower(type), endpoint = iff(type =~ '{KeyVaultType}', tostring(properties.vaultUri), tostring(properties.endpoint))
        | order by name asc
        """.Replace("\r", "");

    public static IReadOnlyList<ConfigStore> ParseConfigStores(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];
        return doc.RootElement.EnumerateArray()
            .Where(r => Str(r, "endpoint") is { Length: > 0 } && Str(r, "id") is { Length: > 0 })
            .Select(r => new ConfigStore(Str(r, "id")!, Str(r, "name") ?? "", Str(r, "type") ?? "", Str(r, "endpoint")!.TrimEnd('/')))
            .ToList();
    }

    /// <summary>
    /// The App Configuration revisions request: settings without their values (they can be secrets), or feature flags with
    /// theirs (only to say on or off). Newest first.
    /// </summary>
    public static string RevisionsPath(bool featureFlags) => featureFlags
        ? $"/revisions?api-version=2023-11-01&key={Uri.EscapeDataString(FeatureFlagPrefix)}*&$select=key,label,last_modified,value"
        : "/revisions?api-version=2023-11-01&$select=key,label,content_type,last_modified";

    /// <summary>One App Configuration revision as a change; null if it has no time. A setting's value is never used.</summary>
    public static ChangeEvent? FromRevision(JsonElement revision, ConfigStore store, string environment)
    {
        if (!DateTimeOffset.TryParse(Str(revision, "last_modified"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return null;
        var key = Str(revision, "key") ?? "";
        var label = Str(revision, "label") is { Length: > 0 } l ? $" [{l}]" : "";
        var link = $"https://portal.azure.com/#@/resource{store.Id}/kvs";
        if (key.StartsWith(FeatureFlagPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new ChangeEvent(at, $"Feature flag {key[FeatureFlagPrefix.Length..]}{label} {FlagState(Str(revision, "value") ?? "")}", ChangeKind.Configuration, ConfigChangesSource)
            {
                Detail = $"App Configuration {store.Name}", Provider = ProviderNames.Azure, EnvironmentName = environment, ResourceId = store.Id, Url = link,
            };
        }

        var what = string.Equals(Str(revision, "content_type"), KeyVaultReference, StringComparison.OrdinalIgnoreCase) ? "Key Vault reference" : "Setting";
        return new ChangeEvent(at, $"{what} {key}{label} changed", ChangeKind.Configuration, ConfigChangesSource)
        {
            Detail = $"App Configuration {store.Name} (value not read)", Provider = ProviderNames.Azure, EnvironmentName = environment, ResourceId = store.Id, Url = link,
        };
    }

    /// <summary>"turned on", "turned off", "turned on (with filters)", or "changed" when the flag can't be read.</summary>
    public static string FlagState(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var enabled = root.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
            var filtered = root.TryGetProperty("conditions", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty("client_filters", out var f) && f.ValueKind == JsonValueKind.Array && f.GetArrayLength() > 0;
            return !enabled ? "turned off" : filtered ? "turned on (with filters)" : "turned on";
        }
        catch (JsonException)
        {
            return "changed";
        }
    }

    /// <summary>A Key Vault secret or certificate added or updated in the range, from its metadata (the value is never read).</summary>
    public static ChangeEvent? FromVaultItem(JsonElement item, string kind, ConfigStore vault, string environment, DateTimeOffset from, DateTimeOffset to)
    {
        if (item.TryGetProperty("managed", out var managed) && managed.ValueKind == JsonValueKind.True)
            return null; // a certificate's own backing secret: the certificate entry covers it
        var attributes = item.TryGetProperty("attributes", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        DateTimeOffset? Unix(string name) => attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.TryGetInt64(out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s)
            : null;
        if (Unix("updated") is not { } updated || updated < from || updated > to)
            return null;
        var name = (Str(item, "id") ?? "").TrimEnd('/').Split('/')[^1];
        var added = Unix("created") is { } created && Math.Abs((updated - created).TotalSeconds) < 2;
        return new ChangeEvent(updated, $"Key Vault {kind} {name} {(added ? "added" : "updated")}", ChangeKind.Configuration, ConfigChangesSource)
        {
            Detail = $"Key Vault {vault.Name} (value not read)",
            Provider = ProviderNames.Azure,
            EnvironmentName = environment,
            ResourceId = vault.Id,
            Url = $"https://portal.azure.com/#@/resource{vault.Id}/{kind}s",
        };
    }

    /// <summary>The next page: the body's <c>nextLink</c>/<c>@nextLink</c>, or the <c>Link</c> header's rel="next".</summary>
    public static string? NextLink(JsonElement body, string? linkHeader, string endpoint)
    {
        var next = Str(body, "nextLink") ?? Str(body, "@nextLink");
        if (next is null && linkHeader is { Length: > 0 } header && header.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase))
        {
            var start = header.IndexOf('<');
            var end = header.IndexOf('>');
            if (start >= 0 && end > start)
                next = header[(start + 1)..end];
        }
        if (string.IsNullOrWhiteSpace(next))
            return null;
        return next.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? next : endpoint + (next.StartsWith('/') ? next : "/" + next);
    }

    public static Explanation NoConfigAccess(ConfigStore store) => store.Type == KeyVaultType
        ? new Explanation("azure.config.vault-access",
            $"Can't list the secrets and certificates in Key Vault {store.Name}.",
            "Your sign-in has no permission to list them (values are never read; listing only needs metadata), or the vault's firewall doesn't allow this network.",
            [
                "With Azure RBAC on the vault: the Key Vault Reader role lets you list names and dates without reading values.",
                "With access policies: List permission for secrets and certificates.",
                "Networking → Firewalls: is your network (or VPN) allowed?",
            ],
            $"az keyvault secret list --vault-name {store.Name} --query \"[].{{name:name, updated:attributes.updated}}\" -o table")
        : new Explanation("azure.config.appconfig-access",
            $"Can't read the change history of App Configuration {store.Name}.",
            "Reading settings' history needs a data-plane role, which Reader on the resource doesn't give; or the store only allows private access.",
            [
                "Give yourself the App Configuration Data Reader role on the store (values aren't read; only keys, labels and dates).",
                "Networking: does the store allow access from your network?",
            ],
            $"az appconfig revision list --name {store.Name} --fields key label last_modified --top 20 --auth-mode login");

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
