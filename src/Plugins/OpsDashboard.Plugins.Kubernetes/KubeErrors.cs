using System.Text.Json;
using k8s.Autorest;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Kubernetes;

/// <summary>An API server refused or failed a request (see <see cref="Clusters.KubeResponse"/>); usually reported, not thrown.</summary>
public sealed class KubeApiException(int status, string path, string serverMessage)
    : Exception(serverMessage.Length > 0 ? serverMessage : $"{status} from {path}")
{
    public int Status { get; } = status;
}

/// <summary>Turns Kubernetes API failures into explanations, and the rules that recognise them.</summary>
public static class KubeErrors
{
    public const string Provider = "kubernetes";
    public const int Order = 200;

    public static bool IsStatus(Exception ex, int status) => StatusOf(ex) == status;

    public static int? StatusOf(Exception ex) => ex switch
    {
        KubeApiException api => api.Status,
        HttpOperationException { Response: { } response } => (int)response.StatusCode,
        HttpRequestException { StatusCode: { } code } => (int)code,
        _ => ex.InnerException is { } inner ? StatusOf(inner) : null,
    };

    public static ProblemContext Context(Exception ex, string operation, KubernetesCluster cluster)
    {
        var context = ProblemContext.FromException(ex, operation, Provider, cluster.Name);
        if (ex is KubeApiException api)
            context = context with { StatusCode = api.Status };
        if (ex is HttpOperationException { Response: { } response })
        {
            context = context with { StatusCode = (int)response.StatusCode, Message = $"{context.Message} {StatusMessage(response.Content)}".Trim() };
        }
        return context with { Message = $"{context.Message} [context: {cluster.Context}]" };
    }

    public static Explanation Explain(ExplanationEngine engine, Exception ex, string operation, KubernetesCluster cluster) =>
        ex is ExplainedException explained ? explained.Explanation : engine.Explain(Context(ex, operation, cluster));

    /// <summary>The "message" of a Kubernetes Status response body, if that's what it is.</summary>
    internal static string StatusMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
            return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("message", out var message) ? message.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string Context(ProblemContext p) =>
        p.Message.LastIndexOf("[context: ", StringComparison.Ordinal) is var i and >= 0 ? p.Message[(i + 10)..].TrimEnd(']') : "";

    public static IReadOnlyList<IExplanationRule> Rules { get; } =
    [
        new PatternRule("k8s.forbidden", Order,
            p => p.IsProvider(Provider) && p.StatusCode == 403,
            p => new Explanation("k8s.forbidden",
                "Kubernetes RBAC doesn't allow this",
                $"You reached the cluster{(p.Target is null ? "" : $" {p.Target}")}, but your identity has no Kubernetes role that allows reading this. {FirstSentence(p.Message)}",
                [
                    "Ask for a read-only role: on AKS, \"Azure Kubernetes Service RBAC Reader\"; otherwise a binding to the built-in \"view\" ClusterRole.",
                    "Or limit the watched namespaces to ones you can read (Kubernetes → Namespaces).",
                ],
                $"kubectl --context {Context(p)} auth can-i --list")),

        new PatternRule("k8s.unauthorized", Order,
            p => p.IsProvider(Provider) && p.StatusCode == 401,
            p => new Explanation("k8s.unauthorized",
                "The cluster rejected your sign-in",
                "The API server didn't accept your token. Your sign-in may have expired, be for a different tenant, or the cluster may not trust your identity provider.",
                ["Sign in again with your cloud CLI.", "Check kubectl works for this cluster."],
                $"kubectl --context {Context(p)} get namespaces")),

        new PatternRule("k8s.exec-plugin", Order,
            p => p.IsProvider(Provider) && (p.MessageContains("kubelogin") || p.MessageContains("gke-gcloud-auth-plugin")
                 || (p.MessageContains("exec") && (p.MessageContains("not found") || p.MessageContains("cannot find")))),
            p => new Explanation("k8s.exec-plugin",
                "Credential plugin not found",
                "This kubeconfig context gets its token from a credential plugin (kubelogin, aws, gke-gcloud-auth-plugin…) that isn't installed or isn't on the PATH.",
                ["Install the plugin your context uses, or check kubectl works for it."],
                $"kubectl config view --minify --context {Context(p)}")),

        new PatternRule("k8s.certificate", Order,
            p => p.IsProvider(Provider) && (p.MessageContains("certificate") || p.MessageContains("SSL connection")),
            p => new Explanation("k8s.certificate",
                "The cluster's certificate wasn't trusted",
                "The API server's TLS certificate didn't match the cluster CA the app was given, e.g. after the cluster's certificates were rotated.",
                ["Refresh your cluster credentials, then refresh this page."],
                $"kubectl --context {Context(p)} cluster-info")),

        new PatternRule("k8s.private-cluster", Order,
            p => p.IsProvider(Provider) && p.MessageContains("privatelink") && p.StatusCode is null,
            p => new Explanation("k8s.private-cluster",
                "Private cluster not reachable",
                "This is a private cluster: its API server is only reachable from its virtual network.",
                ["Connect to the VPN or network that can reach it, then refresh."],
                $"kubectl --context {Context(p)} cluster-info")),
    ];

    private static string FirstSentence(string message) =>
        message.Split(" [context:")[0] is { Length: > 0 } m ? $"The server said: {m}" : "";
}
