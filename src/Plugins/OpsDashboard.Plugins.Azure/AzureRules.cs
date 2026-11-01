using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Azure;

/// <summary>Azure-specific "Why?" rules. They run before the generic core rules.</summary>
public static class AzureRules
{
    public const int Order = 100;

    public static IReadOnlyList<IExplanationRule> All { get; } =
    [
        Rule("azure.cli-not-installed",
            p => p.MessageContains("Azure CLI not installed") || p.MessageContains("'az' is not recognized"),
            _ => new Explanation("azure.cli-not-installed",
                "Azure CLI isn't installed",
                "This app signs in with your Azure CLI login, but the az command couldn't be found.",
                ["Install the Azure CLI, then run az login.", "If it's installed, check az is on the PATH this app starts with."],
                "az version")),

        Rule("azure.token-expired",
            p => p.MessageContains("AADSTS700082") || p.MessageContains("AADSTS50173") || p.MessageContains("AADSTS70043")
                 || p.MessageContains("refresh token has expired"),
            _ => new Explanation("azure.token-expired",
                "Azure sign-in has expired",
                "Your Azure CLI login is too old (or your password changed), so it can't get new tokens.",
                ["Run az login again."],
                "az login")),

        Rule("azure.mfa-required",
            p => p.MessageContains("AADSTS50076") || p.MessageContains("AADSTS50079") || p.MessageContains("multi-factor"),
            p => new Explanation("azure.mfa-required",
                "Azure wants multi-factor sign-in",
                "Your tenant requires MFA for Azure Resource Manager and your current CLI login didn't do it.",
                ["Sign in again for the management scope; the CLI will prompt for MFA."],
                $"az login{TenantArg(p)} --scope https://management.core.windows.net//.default")),

        Rule("azure.wrong-tenant",
            p => p.MessageContains("AADSTS50020") || p.MessageContains("InvalidAuthenticationTokenTenant") || p.HasErrorCode("InvalidAuthenticationTokenTenant"),
            _ => new Explanation("azure.wrong-tenant",
                "Signed in to a different tenant",
                "The subscription belongs to a different Microsoft Entra tenant from the one your CLI login is for.",
                ["Sign in to the subscription's tenant.", "List your subscriptions and their tenants to check."],
                "az account list --all --query \"[].{name:name, id:id, tenant:tenantId}\" -o table")),

        Rule("azure.not-signed-in",
            p => p.MessageContains("az login") || p.MessageContains("Please run 'Connect-AzAccount'")
                 || p.HasErrorType("CredentialUnavailableException")
                 || (p.IsProvider(ProviderNames.Azure) && p.HasErrorType("AuthenticationFailedException")),
            _ => new Explanation("azure.not-signed-in",
                "Not signed in to Azure",
                "None of your developer logins (Azure CLI, azd, Azure PowerShell) are signed in, so there's no identity to read Azure with.",
                ["Run az login and pick the account you use for these subscriptions.", "Then refresh this page."],
                "az login")),

        Rule("azure.aks-cluster-user-role",
            p => p.MessageContains("listClusterUserCredential") && (p.StatusCode == 403 || p.HasErrorCode("AuthorizationFailed")),
            _ => new Explanation("azure.aks-cluster-user-role",
                "No AKS Cluster User role",
                "Reading the cluster's address and CA certificate needs the \"Azure Kubernetes Service Cluster User Role\" (it grants no access inside the cluster).",
                ["Ask for Azure Kubernetes Service Cluster User Role on the cluster.", "Inside the cluster you also need a read role, e.g. Azure Kubernetes Service RBAC Reader."],
                "az role assignment list --assignee $(az ad signed-in-user show --query id -o tsv) --all -o table")),

        Rule("azure.authorization-failed",
            p => p.HasErrorCode("AuthorizationFailed") || (p.IsProvider(ProviderNames.Azure) && p.StatusCode == 403),
            p => new Explanation("azure.authorization-failed",
                "No read permission in Azure",
                $"You're signed in, but your identity has no role that allows reading this{(p.Target is null ? "" : $" ({p.Target})")}. Reader is enough for this dashboard.",
                ["Check your role assignments on the subscription or resource group.", "Ask for the Reader role if you have none."],
                $"az role assignment list --assignee $(az ad signed-in-user show --query id -o tsv) --all -o table")),

        Rule("azure.subscription-not-found",
            p => p.HasErrorCode("SubscriptionNotFound") || p.HasErrorCode("InvalidSubscriptionId") || p.MessageContains("SubscriptionNotFound"),
            p => SubscriptionNotVisible(p.Target ?? "the subscription")),

        Rule("azure.resource-graph-query",
            p => p.HasErrorCode("BadRequest") && p.MessageContains("query") || p.HasErrorCode("InvalidQuery"),
            _ => new Explanation("azure.resource-graph-query",
                "Resource Graph rejected the query",
                "The query text isn't valid KQL for Resource Graph, usually because of a filter value with unusual characters.",
                ["Simplify the search text and try again.", "Run the query from the CLI to see the exact error."])),
    ];

    public static Explanation AksLocalAccountsOnly(string cluster) => new(
        "azure.aks-local-accounts",
        "Cluster doesn't use Entra sign-in",
        $"{cluster} uses Kubernetes local accounts, whose credentials are long-lived keys. This app only uses your own Entra identity and won't fetch keys.",
        ["Enable Entra ID integration on the cluster (recommended), or watch it through a kubeconfig context you already have."],
        $"az aks show -n {cluster} -g <resource-group> --query aadProfile");

    public static Explanation AksStopped(string cluster) => new(
        "azure.aks-stopped",
        "Cluster is stopped",
        $"{cluster} is stopped in Azure, so its API server isn't running.",
        ["Nothing to check until it's started again."],
        $"az aks show -n {cluster} -g <resource-group> --query powerState");

    public static Explanation SubscriptionNotVisible(string subscriptionIds) => new(
        "azure.subscription-not-visible",
        "Subscription not visible",
        $"Your Azure sign-in can't see subscription {subscriptionIds}. It may be in another tenant, have been cancelled, or you may have no role on it.",
        ["List the subscriptions you can see and compare the ids.", "If it's in another tenant, run az login --tenant <tenant-id>."],
        "az account list --all -o table");

    private static PatternRule Rule(string id, Func<ProblemContext, bool> matches, Func<ProblemContext, Explanation> explain) =>
        new(id, Order, matches, explain);

    private static string TenantArg(ProblemContext p) => p.Target is { Length: > 0 } t && Guid.TryParse(t, out _) ? $" --tenant {t}" : "";
}
