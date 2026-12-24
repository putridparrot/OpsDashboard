using System.Text.Json;
using OpsDashboard.Core.Alerts;
using OpsDashboard.Core.Expiry;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Pipelines;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Finds the resources of one type in some scopes, through Resource Graph.</summary>
internal static class AzureFind
{
    public const int MaxResources = 500;

    public static async Task<(IReadOnlyList<JsonElement> Rows, List<BlindSpot> BlindSpots)> ResourcesAsync(
        ResourceGraphClient graph, AzureScopeDiscovery discovery, IReadOnlyList<CloudScope> scopes, string source, string type, string extend, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, source, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return ([], blindSpots);
        var (pages, _, truncated) = await graph.QueryAsync(AzureHealthGraph.ResourcesQuery(reachable, type, extend), subscriptions, MaxResources, cancellationToken);
        if (truncated)
            blindSpots.Add(new BlindSpot(source, $"some {type} resources", $"Only the first {MaxResources} are read."));
        return (ArmHttp.Rows(pages), blindSpots);
    }

    public static string S(JsonElement row, string name) => AzureHealthGraph.Str(row, name);
}

/// <summary>Key Vault secret and certificate expiry dates (metadata only, never values), and your app registrations' credentials.</summary>
public sealed class AzureExpiry(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http) : IExpiryProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Key Vault and app registrations";

    public async Task<ProviderResult<IReadOnlyList<ExpiringItem>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (vaults, blindSpots) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, "microsoft.keyvault/vaults", "vaultUri = tostring(properties.vaultUri)", cancellationToken);
        var results = await Task.WhenAll(vaults.Select(async vault =>
        {
            var (name, id, uri) = (AzureFind.S(vault, "name"), AzureFind.S(vault, "id"), AzureFind.S(vault, "vaultUri").TrimEnd('/'));
            try
            {
                var secrets = await http.GetPagedAsync($"{uri}/secrets?api-version=7.4", AzureHealthGraph.VaultScope, cancellationToken);
                var certificates = await http.GetPagedAsync($"{uri}/certificates?api-version=7.4", AzureHealthGraph.VaultScope, cancellationToken);
                var items = secrets.Select(s => AzureHealthGraph.VaultItem(s, AzureHealthGraph.KeyVaultSecret, name, id, ""))
                    .Concat(certificates.Select(c => AzureHealthGraph.VaultItem(c, AzureHealthGraph.KeyVaultCertificate, name, id, "")))
                    .OfType<ExpiringItem>().ToList();
                return (Items: (IReadOnlyList<ExpiringItem>)items, BlindSpot: (BlindSpot?)null);
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                return (Items: [], BlindSpot: new BlindSpot(SourceName, $"vault {name}", ArmHttp.Reason(ex, "Key Vault Reader, or list in an access policy"), NoVaultAccess(name, ex)));
            }
        }));
        blindSpots.AddRange(results.Select(r => r.BlindSpot).OfType<BlindSpot>());
        return new ProviderResult<IReadOnlyList<ExpiringItem>>(results.SelectMany(r => r.Items).ToList(), blindSpots)
        {
            Commands = vaults.Take(3).Select(v => $"az keyvault secret list --vault-name {AzureFind.S(v, "name")} --query \"[].{{name:name, expires:attributes.expires, enabled:attributes.enabled}}\" -o table").ToList(),
        };
    }

    public async Task<ProviderResult<IReadOnlyList<ExpiringItem>>> ListAccountWideAsync(CancellationToken cancellationToken)
    {
        try
        {
            var apps = await http.GetPagedAsync(AzureHealthGraph.OwnedAppsUrl, AzureHealthGraph.GraphScope, cancellationToken);
            return new ProviderResult<IReadOnlyList<ExpiringItem>>(apps.SelectMany(AzureHealthGraph.AppCredentials).ToList(), [])
            {
                Commands = ["az ad app list --show-mine --query \"[].{name:displayName, secrets:passwordCredentials[].endDateTime, certificates:keyCredentials[].endDateTime}\""],
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Usually no consent for Microsoft Graph with this login: the vaults and TLS hosts still work.
            return new ProviderResult<IReadOnlyList<ExpiringItem>>([], [new BlindSpot(SourceName, "your app registrations",
                $"Microsoft Graph didn't list the applications you own: {ex.Message.Split('\n')[0]}",
                new Explanation("azure.graph-owned-apps", "Couldn't list your app registrations",
                    "Microsoft Graph refused or couldn't be reached with your sign-in: the tenant may not allow this client to read your owned applications without admin consent.",
                    ["Run the command below: if it fails the same way, it's your tenant's Graph consent, not this app.", "Turn off \"Include your app registrations\" in the Expiry settings if you don't need it."],
                    "az ad app list --show-mine --query \"[].displayName\""))]);
        }
    }

    private static Explanation NoVaultAccess(string vault, Exception ex) => new("azure.keyvault-list", $"Couldn't list {vault}'s secrets and certificates",
        ex.Message.Contains("Firewall", StringComparison.OrdinalIgnoreCase)
            ? "The vault's firewall doesn't let this machine's network in. Your role isn't the problem: connect to the VPN or a network it allows."
            : "Listing secret and certificate metadata needs Key Vault Reader (RBAC vaults) or list permission in an access policy. Values are never read.",
        ["The code in brackets in Azure's message says which: ForbiddenByRbac or ForbiddenByPolicy is permission, ForbiddenByFirewall the network.", "Run the command below from this machine."],
        $"az keyvault secret list --vault-name {vault} --query \"[].name\"");
}

/// <summary>Service Bus queues and topic subscriptions: counts and settings from Azure Resource Manager. Messages are never read.</summary>
public sealed class AzureMessaging(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http) : IMessagingProvider
{
    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Service Bus";

    public async Task<ProviderResult<IReadOnlyList<MessageEntity>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken)
    {
        var (namespaces, blindSpots) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, "microsoft.servicebus/namespaces", "sku = tostring(sku.name)", cancellationToken);
        var results = await Task.WhenAll(namespaces.Select(async ns =>
        {
            var (id, name) = (AzureFind.S(ns, "id"), AzureFind.S(ns, "name"));
            try
            {
                var queues = await http.GetPagedAsync(AzureHealthGraph.QueuesUrl(id), ArmHttp.ArmScope, cancellationToken);
                var topics = await http.GetPagedAsync(AzureHealthGraph.TopicsUrl(id), ArmHttp.ArmScope, cancellationToken);
                var subscriptions = await Task.WhenAll(topics.Select(async t =>
                {
                    var topic = AzureFind.S(t, "name");
                    var subs = await http.GetPagedAsync(AzureHealthGraph.SubscriptionsUrl(id, topic), ArmHttp.ArmScope, cancellationToken);
                    return subs.Select(s => AzureHealthGraph.Entity(s, name, id, "", "Subscription", $"{topic}/{AzureFind.S(s, "name")}"));
                }));
                var entities = queues.Select(q => AzureHealthGraph.Entity(q, name, id, "", "Queue", AzureFind.S(q, "name"))).Concat(subscriptions.SelectMany(s => s)).ToList();
                return (Items: (IReadOnlyList<MessageEntity>)entities, BlindSpot: (BlindSpot?)null);
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                return (Items: [], BlindSpot: new BlindSpot(SourceName, $"namespace {name}", ArmHttp.Reason(ex, "Reader on the namespace")));
            }
        }));
        blindSpots.AddRange(results.Select(r => r.BlindSpot).OfType<BlindSpot>());
        return new ProviderResult<IReadOnlyList<MessageEntity>>(results.SelectMany(r => r.Items).ToList(), blindSpots)
        {
            Commands = namespaces.Take(3).Select(ns => $"az servicebus queue list --namespace-name {AzureFind.S(ns, "name")} -g {AzureFind.S(ns, "resourceGroup")} --query \"[].{{name:name, active:countDetails.activeMessageCount, deadLetter:countDetails.deadLetterMessageCount}}\" -o table").ToList(),
        };
    }
}

/// <summary>Data Factory pipeline runs and Logic App workflow runs: run history only, never inputs or outputs.</summary>
public sealed class AzurePipelines(ResourceGraphClient graph, AzureScopeDiscovery discovery, ArmHttp http, TimeProvider time) : IPipelineProvider
{
    private const int MaxRunPages = 4;

    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Data Factory and Logic Apps";

    public async Task<ProviderResult<IReadOnlyList<JobRun>>> ListRunsAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var (factories, blindSpots) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, "microsoft.datafactory/factories", "kind = 'factory'", cancellationToken);
        var (workflows, more) = await AzureFind.ResourcesAsync(graph, discovery, scopes, SourceName, "microsoft.logic/workflows", "state = tostring(properties.state)", cancellationToken);
        blindSpots.AddRange(more.Where(b => !blindSpots.Any(x => x.What == b.What)));

        var factoryRuns = factories.Select(async f =>
        {
            var (id, name) = (AzureFind.S(f, "id"), AzureFind.S(f, "name"));
            try
            {
                return (Runs: await PipelineRunsAsync(id, name, since, cancellationToken), BlindSpot: (BlindSpot?)null);
            }
            catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
            {
                return (Runs: (IReadOnlyList<JobRun>)[], BlindSpot: new BlindSpot(SourceName, $"Data Factory {name}", ArmHttp.Reason(ex, "Reader or Data Factory Contributor")));
            }
        });
        var workflowRuns = workflows
            .Where(w => !AzureFind.S(w, "state").Equals("Disabled", StringComparison.OrdinalIgnoreCase)) // switched off on purpose
            .Select(async w =>
            {
                var (id, name) = (AzureFind.S(w, "id"), AzureFind.S(w, "name"));
                try
                {
                    var items = await http.GetPagedAsync(AzureHealthGraph.LogicAppRunsUrl(id, since), ArmHttp.ArmScope, cancellationToken, MaxRunPages);
                    return (Runs: (IReadOnlyList<JobRun>)items.Select(r => AzureHealthGraph.LogicAppRun(r, name, id, "")).OfType<JobRun>().ToList(), BlindSpot: (BlindSpot?)null);
                }
                catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
                {
                    return (Runs: (IReadOnlyList<JobRun>)[], BlindSpot: new BlindSpot(SourceName, $"Logic App {name}", ArmHttp.Reason(ex, "Reader")));
                }
            });
        var results = await Task.WhenAll(factoryRuns.Concat(workflowRuns));
        blindSpots.AddRange(results.Select(r => r.BlindSpot).OfType<BlindSpot>());
        return new ProviderResult<IReadOnlyList<JobRun>>(results.SelectMany(r => r.Runs).ToList(), blindSpots)
        {
            Commands =
            [
                .. factories.Take(2).Select(f => $"az datafactory pipeline-run query-by-factory --factory-name {AzureFind.S(f, "name")} -g {AzureFind.S(f, "resourceGroup")} --last-updated-after {since.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} --last-updated-before {time.GetUtcNow().UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}"),
                .. workflows.Take(2).Select(w => $"az rest --method get --url \"{AzureHealthGraph.LogicAppRunsUrl(AzureFind.S(w, "id"), since)}\""),
            ],
        };
    }

    private async Task<IReadOnlyList<JobRun>> PipelineRunsAsync(string factoryId, string factory, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var runs = new List<JobRun>();
        string? continuation = null;
        for (var page = 0; page < MaxRunPages; page++)
        {
            var root = await http.PostReadAsync(AzureHealthGraph.PipelineRunsUrl(factoryId), AzureHealthGraph.PipelineRunsBody(since, time.GetUtcNow(), continuation), cancellationToken);
            if (root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                runs.AddRange(value.EnumerateArray().Select(r => AzureHealthGraph.PipelineRun(r, factory, factoryId, "")).OfType<JobRun>());
            continuation = AzureFind.S(root, "continuationToken") is { Length: > 0 } c ? c : null;
            if (continuation is null)
                break;
        }
        return runs;
    }

    public async Task<ProviderResult<IReadOnlyList<JobFailureStep>>?> GetFailureAsync(JobRun run, CancellationToken cancellationToken)
    {
        if (run.RunId is not { Length: > 0 } runId || run.ResourceId is not { Length: > 0 } resourceId)
            return null;
        var what = run.Kind == AzureHealthGraph.LogicApp ? "the run's actions" : "the run's activities";
        try
        {
            if (run.Kind == AzureHealthGraph.LogicApp)
            {
                var actions = await http.GetPagedAsync(AzureHealthGraph.LogicAppFailedActionsUrl(resourceId, runId), ArmHttp.ArmScope, cancellationToken, 2);
                return new ProviderResult<IReadOnlyList<JobFailureStep>>(AzureHealthGraph.LogicAppFailures(actions), []);
            }
            var root = await http.PostReadAsync(AzureHealthGraph.ActivityRunsUrl(resourceId, runId), AzureHealthGraph.ActivityRunsBody(run.Start, time.GetUtcNow()), cancellationToken);
            var activities = root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];
            return new ProviderResult<IReadOnlyList<JobFailureStep>>(AzureHealthGraph.ActivityFailures(activities), []);
        }
        catch (Exception ex) when (ArmHttp.IsReadFailure(ex, cancellationToken))
        {
            return new ProviderResult<IReadOnlyList<JobFailureStep>>([], [new BlindSpot(SourceName, what, ArmHttp.Reason(ex, "Reader"))]);
        }
    }

    public IReadOnlyList<KnownError> StoppedCauses(JobHealth job) => AzureHealthGraph.StoppedCauses(job);
}

/// <summary>Azure Monitor alerts (log search, metric, activity log, smart detector...) from Resource Graph. Never acknowledged or closed.</summary>
public sealed class AzureAlerts(ResourceGraphClient graph, AzureScopeDiscovery discovery) : IAlertProvider
{
    private const int MaxAlerts = 2000;

    public string Provider => ProviderNames.Azure;

    public string SourceName => "Azure Monitor alerts";

    public async Task<ProviderResult<IReadOnlyList<CloudAlert>>> ListAsync(IReadOnlyList<CloudScope> scopes, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var (reachable, blindSpots) = await AzureAccess.ReachableAsync(discovery, scopes, SourceName, cancellationToken);
        var subscriptions = ResourceGraph.SubscriptionIds(reachable);
        if (subscriptions.Count == 0)
            return new ProviderResult<IReadOnlyList<CloudAlert>>([], blindSpots);
        var kql = AzureHealthGraph.AlertsQuery(reachable, since);
        var (pages, _, truncated) = await graph.QueryAsync(kql, subscriptions, MaxAlerts, cancellationToken);
        if (truncated)
            blindSpots.Add(new BlindSpot(SourceName, "older alerts", $"Only the latest {MaxAlerts} alerts are read; pick fewer days to see the rest."));
        return new ProviderResult<IReadOnlyList<CloudAlert>>(pages.SelectMany(p => AzureHealthGraph.ParseAlerts(p, "")).ToList(), blindSpots)
        {
            Truncated = truncated,
            Commands = [$"az graph query -q \"{kql.Replace("\n", " ").Replace("\"", "\\\"")}\" --subscriptions {string.Join(' ', subscriptions)} --first 100"],
        };
    }
}
