using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>What Azure error text means: Azure service host names and the codes Azure, Entra, Log Analytics and Service Bus use.</summary>
public sealed class AzureErrorKnowledge : IErrorKnowledge
{
    // Azure service host suffixes: what they are, and the resource type whose name is the host's first label.
    private static readonly (string Suffix, string Service, string ResourceType)[] Hosts =
    [
        (".redis.azure.net", "Azure Managed Redis", "microsoft.cache/redisenterprise"),
        (".redis.cache.windows.net", "Azure Cache for Redis", "microsoft.cache/redis"),
        (".database.windows.net", "Azure SQL", "microsoft.sql/servers"),
        (".postgres.database.azure.com", "Azure Database for PostgreSQL", "microsoft.dbforpostgresql/flexibleservers"),
        (".mysql.database.azure.com", "Azure Database for MySQL", "microsoft.dbformysql/flexibleservers"),
        (".documents.azure.com", "Cosmos DB", "microsoft.documentdb/databaseaccounts"),
        (".servicebus.windows.net", "Service Bus or Event Hubs", "microsoft.servicebus/namespaces"),
        (".vault.azure.net", "Key Vault", "microsoft.keyvault/vaults"),
        (".blob.core.windows.net", "Storage (blobs)", "microsoft.storage/storageaccounts"),
        (".queue.core.windows.net", "Storage (queues)", "microsoft.storage/storageaccounts"),
        (".table.core.windows.net", "Storage (tables)", "microsoft.storage/storageaccounts"),
        (".file.core.windows.net", "Storage (files)", "microsoft.storage/storageaccounts"),
        (".dfs.core.windows.net", "Storage (Data Lake)", "microsoft.storage/storageaccounts"),
        (".search.windows.net", "Azure AI Search", "microsoft.search/searchservices"),
        (".azconfig.io", "App Configuration", "microsoft.appconfiguration/configurationstores"),
        (".azurecr.io", "Container Registry", "microsoft.containerregistry/registries"),
        (".openai.azure.com", "Azure OpenAI", "microsoft.cognitiveservices/accounts"),
        (".cognitiveservices.azure.com", "Azure AI services", "microsoft.cognitiveservices/accounts"),
        (".azurewebsites.net", "App Service", "microsoft.web/sites"),
        (".azure-api.net", "API Management", "microsoft.apimanagement/service"),
        (".service.signalr.net", "Azure SignalR Service", "microsoft.signalrservice/signalr"),
        (".webpubsub.azure.com", "Azure Web PubSub", "microsoft.signalrservice/webpubsub"),
    ];

    // What Service Health calls each service above. Azure has renamed several, so the older names are here too.
    private static readonly Dictionary<string, string[]> InServiceHealth = new()
    {
        ["Azure Managed Redis"] = ["Azure Managed Redis", "Azure Cache for Redis Enterprise"], ["Azure Cache for Redis"] = ["Azure Cache for Redis", "Redis Cache"],
        ["Azure SQL"] = ["SQL Database", "Azure SQL Database"],
        ["Azure Database for PostgreSQL"] = ["Azure Database for PostgreSQL", "Azure Database for PostgreSQL flexible servers"],
        ["Azure Database for MySQL"] = ["Azure Database for MySQL", "Azure Database for MySQL flexible servers"],
        ["Cosmos DB"] = ["Azure Cosmos DB", "Cosmos DB"], ["Service Bus or Event Hubs"] = ["Service Bus", "Event Hubs", "Azure Service Bus", "Azure Event Hubs"],
        ["Key Vault"] = ["Key Vault", "Azure Key Vault"], ["Storage (blobs)"] = ["Storage", "Azure Storage"], ["Storage (queues)"] = ["Storage", "Azure Storage"],
        ["Storage (tables)"] = ["Storage", "Azure Storage"], ["Storage (files)"] = ["Storage", "Azure Storage", "Azure Files"],
        ["Storage (Data Lake)"] = ["Storage", "Azure Storage", "Azure Data Lake Storage Gen2"],
        ["Azure AI Search"] = ["Azure AI Search", "Azure Cognitive Search", "Azure Search"], ["App Configuration"] = ["App Configuration", "Azure App Configuration"],
        ["Container Registry"] = ["Container Registry", "Azure Container Registry"], ["Azure OpenAI"] = ["Azure OpenAI Service", "Azure OpenAI"],
        ["Azure AI services"] = ["Azure AI services", "Cognitive Services"], ["App Service"] = ["App Service", "Azure App Service"],
        ["API Management"] = ["API Management", "Azure API Management"], ["Azure SignalR Service"] = ["Azure SignalR Service", "SignalR"],
        ["Azure Web PubSub"] = ["Azure Web PubSub"],
    };

    // Hosts that turn up in Azure error text but aren't what the code was talking to (docs links, sign-in endpoints).
    private static readonly string[] Noise =
        ["aka.ms", "microsoft.com", "login.microsoftonline.com", "management.azure.com", "azure.com"];

    public Dependency? Describe(string host, int? port)
    {
        foreach (var (suffix, service, type) in Hosts)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return new Dependency(host, port, service) { Provider = ProviderNames.Azure, ResourceType = type, ResourceName = host.Split('.')[0], StatusNames = InServiceHealth.GetValueOrDefault(service, []) };
        }
        return null;
    }

    public bool IsNoise(string host) => Noise.Any(n => host == n || host.EndsWith("." + n, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<KnownError> Known(string text) =>
        Patterns.SelectMany(p => p.Pattern.Matches(text).Select(p.Explain)).Where(k => k.Meaning.Length > 0);

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] Patterns =
    [
        // Log Analytics / App Insights query API errors.
        (new(@"\b(?<c>InsufficientAccessError|WorkspaceNotFoundError|PathNotFoundError|SemanticError|ThrottledError|PartialError|SyntaxError)\b"),
            m => LogAnalyticsCode(m.Groups["c"].Value)),
        (new(@"Partial query failure|E_QUERY_RESULT_SET_TOO_LARGE|exceeded the allowed (?:result|limits)", RegexOptions.IgnoreCase),
            _ => new("Query limits", "The query hit a size or time limit, so the results are partial. Narrow the time range or summarise more.")),

        // Service Bus client errors.
        (new(@"\b(?<c>MessageLockLost|SessionLockLost|ServiceCommunicationProblem|MessageSizeExceeded)\b"), m => ServiceBusCode(m.Groups["c"].Value)),

        // Microsoft Entra sign-in errors.
        (new(@"AADSTS(?<n>\d{5,7})"), m => Aadsts(m.Groups["n"].Value)),

        // Sign-in on this machine.
        (new(@"DefaultAzureCredential|AzureCliCredential|CredentialUnavailableException|run 'az login'|No accounts were found in the cache|interaction[_ ]required", RegexOptions.IgnoreCase),
            _ => new("Sign-in needed", "The app couldn't get an Azure token on this machine. Run az login with the account that has access, then refresh. If you're signed in, it may have expired or be for the wrong tenant: az account show says which.")),

        // Container Registry pulls.
        (new(@"401 Unauthorized.*(?:registry|azurecr)", RegexOptions.IgnoreCase),
            _ => new("ACR refused the pull", "The node couldn't authenticate to Azure Container Registry: check the cluster's kubelet identity has AcrPull on it (az aks check-acr), or the pod's image pull secret.")),

        // Azure Resource Manager and data-plane error codes.
        (new(@"\b(?<c>AuthorizationFailed|InvalidAuthenticationToken|ExpiredAuthenticationToken|ResourceNotFound|ResourceGroupNotFound|SubscriptionNotFound|LinkedAuthorizationFailed|RequestDisallowedByPolicy|MissingSubscriptionRegistration|SecretNotFound|KeyNotFound|CertificateNotFound|MessagingEntityNotFound|QuotaExceeded|ServerBusy|ForbiddenByRbac|ForbiddenByPolicy|ForbiddenByFirewall|AuthorizationPermissionMismatch|AuthorizationFailure|ContainerNotFound|BlobNotFound|Authorization_RequestDenied|RateLimiting|RBACAccessDenied)\b"),
            m => AzureCode(m.Groups["c"].Value)),
    ];

    private static KnownError Aadsts(string code) => code switch
    {
        "700016" => new("AADSTS700016", "The application (client) id wasn't found in that tenant: wrong client id or tenant, or the app registration was deleted."),
        "7000215" => new("AADSTS7000215", "Invalid client secret: the secret is wrong (often the secret's id was used instead of its value)."),
        "7000222" => new("AADSTS7000222", "The client secret has expired: create a new one and update where it's stored."),
        "70021" => new("AADSTS70021", "No matching federated identity credential: the workload identity's token (issuer, subject or audience) doesn't match any federated credential on the app or managed identity."),
        "700024" => new("AADSTS700024", "The client assertion isn't within its valid time range: the workload identity token expired, or the node's clock is off."),
        "50076" or "50079" => new($"AADSTS{code}", "Multi-factor authentication required: sign in again interactively."),
        "50173" or "700082" or "70043" => new($"AADSTS{code}", "The sign-in has expired (password change, sign-in frequency policy or an old refresh token): sign in again, e.g. az login."),
        "65001" => new("AADSTS65001", "Consent required: the app hasn't been granted the permission it asks for."),
        "50020" => new("AADSTS50020", "The account isn't in that tenant: sign in with an account from the right tenant, or add it as a guest."),
        "53003" => new("AADSTS53003", "Blocked by a Conditional Access policy (e.g. device or location rules)."),
        "90002" => new("AADSTS90002", "Tenant not found: wrong tenant id or domain."),
        "50034" => new("AADSTS50034", "The user account doesn't exist in that tenant."),
        "500011" => new("AADSTS500011", "The resource (audience) asked for isn't registered in the tenant: a wrong scope or resource URI."),
        _ => new($"AADSTS{code}", "A Microsoft Entra sign-in error: look up the code at login.microsoftonline.com/error?code=" + code),
    };

    private static KnownError AzureCode(string code) => code switch
    {
        "AuthorizationFailed" or "LinkedAuthorizationFailed" => new(code, "The identity lacks the Azure role for that action on that scope. The message names the action and scope: assign a role that includes it (Reader is enough for reading)."),
        "InvalidAuthenticationToken" or "ExpiredAuthenticationToken" => new(code, "The access token was rejected or has expired: sign in again (az login), or check the identity and tenant."),
        "ResourceNotFound" or "ResourceGroupNotFound" or "SubscriptionNotFound" => new(code, "It doesn't exist, or isn't visible to this identity: deleted or moved, a wrong name, or no access to the subscription."),
        "RequestDisallowedByPolicy" => new(code, "An Azure Policy assignment blocks this request; the message names the policy."),
        "MissingSubscriptionRegistration" => new(code, "The subscription isn't registered for that resource provider (az provider register)."),
        "SecretNotFound" or "KeyNotFound" or "CertificateNotFound" => new(code, "Key Vault has no item with that name (or version): a typo, a deleted item, or the wrong vault."),
        "ForbiddenByRbac" or "ForbiddenByPolicy" => new(code, "Key Vault refused: the identity has no data-plane access (an RBAC role such as Key Vault Secrets User, or an access policy)."),
        "AuthorizationPermissionMismatch" or "AuthorizationFailure" => new(code, "Storage refused: the identity lacks a data role (e.g. Storage Blob Data Reader), or a firewall or network rule blocks the caller."),
        "ContainerNotFound" or "BlobNotFound" => new(code, "That storage container or blob doesn't exist."),
        "ForbiddenByFirewall" => new(code, "The resource's firewall blocks the caller's network: use a private endpoint, a VNet rule, or allow the caller's IP (or connect to the VPN)."),
        "Authorization_RequestDenied" => new(code, "Microsoft Graph refused: the signed-in account or app lacks the directory permission for that call (or admin consent for it)."),
        "RateLimiting" => new(code, "Throttled by Azure Resource Graph or Resource Manager: too many queries in a short time. It eases off on its own; spread the calls out."),
        "RBACAccessDenied" => new(code, "No access to cost data: it needs Cost Management Reader (or Reader) on the subscription, and for Enterprise Agreements the account's view-charges setting."),
        "MessagingEntityNotFound" => new(code, "That Service Bus queue, topic or subscription doesn't exist (or the name's wrong)."),
        "QuotaExceeded" => new(code, "A quota is full (e.g. a Service Bus entity's size, or a subscription limit)."),
        "ServerBusy" => new(code, "The service is throttling: back off and retry; persistent means more capacity is needed."),
        _ => new(code, ""),
    };

    private static KnownError LogAnalyticsCode(string code) => code switch
    {
        "InsufficientAccessError" => new(code, "No read access to the Log Analytics workspace or Application Insights resource: it needs Log Analytics Reader (or Monitoring Reader, or Reader on the resource)."),
        "WorkspaceNotFoundError" or "PathNotFoundError" => new(code, "The workspace or Application Insights resource wasn't found: a wrong id, a deleted resource, or no access to its subscription."),
        "SemanticError" => new(code, "The query refers to something that doesn't exist here: a table, column or function name that's wrong, or one that's named differently in this workspace (Application Insights tables are AppRequests, AppExceptions... in a workspace)."),
        "SyntaxError" => new(code, "The query has a syntax error: the message gives the line and position."),
        "ThrottledError" => new(code, "Too many queries at once against the workspace: it eases off on its own; run fewer at a time."),
        "PartialError" => new(code, "The query only partly ran (a limit was hit, or part of the data couldn't be read), so the results are incomplete."),
        _ => new(code, ""),
    };

    private static KnownError ServiceBusCode(string code) => code switch
    {
        "MessageLockLost" or "SessionLockLost" => new(code, "The consumer held a message (or session) longer than the lock duration, so another consumer may get it again: processing is slow, or the lock should be renewed or made longer."),
        "ServiceCommunicationProblem" => new(code, "The client couldn't talk to Service Bus: network, DNS or firewall between the caller and the namespace, or a brief service problem."),
        "MessageSizeExceeded" => new(code, "A message is bigger than the tier allows (256 KB on Standard, up to 100 MB on Premium)."),
        _ => new(code, ""),
    };
}
