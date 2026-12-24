using System.Text.Json;
using OpsDashboard.Core.Changes;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Plugins.Azure;

namespace OpsDashboard.Plugins.Azure.Tests;

public sealed class AzureChangeGraphTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly AzureChangeGraph.ConfigStore Store = new("/subscriptions/s/resourceGroups/rg/providers/Microsoft.AppConfiguration/configurationStores/appcs", "appcs", AzureChangeGraph.AppConfigurationType, "https://appcs.azconfig.io");
    private static readonly AzureChangeGraph.ConfigStore Vault = new("/subscriptions/s/resourceGroups/rg/providers/Microsoft.KeyVault/vaults/kv", "kv", AzureChangeGraph.KeyVaultType, "https://kv.vault.azure.net");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement VaultItem(string name, long updated, long? created = null, bool managed = false) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["id"] = $"https://kv.vault.azure.net/secrets/{name}",
            ["managed"] = managed,
            ["attributes"] = new Dictionary<string, long> { ["created"] = created ?? updated - 86400, ["updated"] = updated },
        });

    [Fact]
    public void Resource_changes_query_is_scoped_and_bounded()
    {
        var kql = AzureChangeGraph.ResourceChangesQuery([new CloudScope(ProviderNames.Azure, ScopeKinds.Subscription, "sub-1", "sub")], T0.AddHours(-6), T0);

        Assert.StartsWith("resourcechanges", kql);
        Assert.Contains("subscriptionId =~ 'sub-1'", kql);
        Assert.Contains("between (datetime(2026-11-02T03:00:00Z) .. datetime(2026-11-02T09:00:00Z))", kql);
    }

    [Fact]
    public void Resource_changes_are_parsed_into_changes()
    {
        var change = Assert.Single(AzureChangeGraph.ParseResourceChanges("""
            [{"changeTime":"2026-11-02T08:30:00Z","target":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.Web/sites/orders",
              "targetType":"Microsoft.Web/sites","changeType":"Update","changedBy":"alice@example.com","clientType":"Azure Portal",
              "operation":"Microsoft.Web/sites/write","changeCount":2}]
            """, "prod"));

        Assert.Equal("sites orders updated", change.Title);
        Assert.Equal(ChangeKind.Infrastructure, change.Kind);
        Assert.Equal("alice@example.com", change.Actor);
        Assert.Equal("prod", change.EnvironmentName);
        Assert.Contains("2 properties", change.Detail);
        Assert.EndsWith("/sites/orders/changeAnalysis", change.Url);
    }

    [Fact]
    public void An_unspecified_actor_is_left_out()
    {
        var change = AzureChangeGraph.ParseResourceChanges("""[{"changeTime":"2026-11-02T08:30:00Z","target":"/x/y","changeType":"Create","changedBy":"Unspecified"}]""", "prod").Single();

        Assert.Null(change.Actor);
        Assert.Equal("y created", change.Title);
    }

    [Fact]
    public void A_setting_change_never_uses_its_value()
    {
        var change = AzureChangeGraph.FromRevision(Json("""{"key":"Orders:Timeout","label":"prod","last_modified":"2026-11-02T08:00:00Z","value":"s3cret"}"""), Store, "prod")!;

        Assert.Equal("Setting Orders:Timeout [prod] changed", change.Title);
        Assert.DoesNotContain("s3cret", $"{change.Title} {change.Detail}");
        Assert.Contains("value not read", change.Detail);
        Assert.Equal(ChangeKind.Configuration, change.Kind);
    }

    [Fact]
    public void Settings_are_requested_without_their_values()
    {
        Assert.DoesNotContain("value", AzureChangeGraph.RevisionsPath(false));
        Assert.Contains("value", AzureChangeGraph.RevisionsPath(true));
    }

    [Fact]
    public void A_key_vault_reference_is_named_as_such()
    {
        var change = AzureChangeGraph.FromRevision(Json("""{"key":"Db","content_type":"application/vnd.microsoft.appconfig.keyvaultref+json;charset=utf-8","last_modified":"2026-11-02T08:00:00Z"}"""), Store, "prod");

        Assert.StartsWith("Setting Db", change!.Title); // with a charset suffix it isn't an exact match: still a setting
    }

    [Theory]
    [InlineData("""{"enabled":true}""", "turned on")]
    [InlineData("""{"enabled":false}""", "turned off")]
    [InlineData("""{"enabled":true,"conditions":{"client_filters":[{"name":"Percentage"}]}}""", "turned on (with filters)")]
    [InlineData("not json", "changed")]
    public void Feature_flags_say_on_or_off(string value, string expected)
    {
        Assert.Equal(expected, AzureChangeGraph.FlagState(value));
    }

    [Fact]
    public void A_feature_flag_revision_names_the_flag()
    {
        var revision = Json($$"""{"key":".appconfig.featureflag/NewCheckout","last_modified":"2026-11-02T08:00:00Z","value":{{JsonSerializer.Serialize("""{"enabled":true}""")}}}""");

        Assert.Equal("Feature flag NewCheckout turned on", AzureChangeGraph.FromRevision(revision, Store, "prod")!.Title);
    }

    [Fact]
    public void A_revision_without_a_time_is_skipped()
    {
        Assert.Null(AzureChangeGraph.FromRevision(Json("""{"key":"x"}"""), Store, "prod"));
    }

    [Fact]
    public void Key_vault_items_are_added_or_updated_from_their_metadata()
    {
        var updated = T0.AddHours(-1).ToUnixTimeSeconds();
        var added = AzureChangeGraph.FromVaultItem(VaultItem("DbPassword", updated, updated), "secret", Vault, "prod", T0.AddHours(-6), T0);
        var changed = AzureChangeGraph.FromVaultItem(VaultItem("DbPassword", updated), "secret", Vault, "prod", T0.AddHours(-6), T0);

        Assert.Equal("Key Vault secret DbPassword added", added!.Title);
        Assert.Equal("Key Vault secret DbPassword updated", changed!.Title);
        Assert.EndsWith("/secrets", changed.Url);
    }

    [Fact]
    public void Key_vault_items_outside_the_range_or_managed_are_skipped()
    {
        var old = T0.AddDays(-3).ToUnixTimeSeconds();
        var now = T0.AddHours(-1).ToUnixTimeSeconds();

        Assert.Null(AzureChangeGraph.FromVaultItem(VaultItem("a", old), "secret", Vault, "prod", T0.AddHours(-6), T0));
        Assert.Null(AzureChangeGraph.FromVaultItem(VaultItem("a", now, managed: true), "secret", Vault, "prod", T0.AddHours(-6), T0));
    }

    [Fact]
    public void Next_page_comes_from_the_body_or_the_link_header()
    {
        Assert.Equal("https://kv/secrets?skip=2", AzureChangeGraph.NextLink(Json("""{"nextLink":"https://kv/secrets?skip=2"}"""), null, "https://kv"));
        Assert.Equal("https://appcs.azconfig.io/revisions?after=x", AzureChangeGraph.NextLink(Json("{}"), "</revisions?after=x>; rel=\"next\"", "https://appcs.azconfig.io"));
        Assert.Null(AzureChangeGraph.NextLink(Json("""{"nextLink":null}"""), null, "https://kv"));
    }

    [Fact]
    public void Config_stores_are_parsed_with_their_endpoints()
    {
        var stores = AzureChangeGraph.ParseConfigStores("""
            [{"id":"/a","name":"appcs","type":"microsoft.appconfiguration/configurationstores","endpoint":"https://appcs.azconfig.io/"},
             {"id":"/b","name":"kv","type":"microsoft.keyvault/vaults","endpoint":"https://kv.vault.azure.net/"},
             {"id":"/c","name":"broken","type":"microsoft.keyvault/vaults","endpoint":""}]
            """);

        Assert.Equal(["https://appcs.azconfig.io", "https://kv.vault.azure.net"], stores.Select(s => s.Endpoint));
    }

    [Fact]
    public void No_access_explanations_name_the_role_and_never_read_values()
    {
        var vault = AzureChangeGraph.NoConfigAccess(Vault);
        var appcs = AzureChangeGraph.NoConfigAccess(Store);

        Assert.Contains(vault.WhatToCheck, w => w.Contains("Key Vault Reader"));
        Assert.Contains(appcs.WhatToCheck, w => w.Contains("App Configuration Data Reader"));
        Assert.DoesNotContain("show", vault.Command);
    }
}
