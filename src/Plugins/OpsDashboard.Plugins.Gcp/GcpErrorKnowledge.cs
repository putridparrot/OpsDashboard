using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Plugins.Gcp;

/// <summary>What Google Cloud error text means: its service host names and the codes its APIs use. Reads text only; never calls Google Cloud.</summary>
public sealed class GcpErrorKnowledge : IErrorKnowledge
{
    private const string Google = "googleapis.com";

    // Hosts that belong to one of your resources: the suffix, and the service.
    private static readonly (string Suffix, string Service)[] Hosts =
    [
        (".run.app", "Cloud Run"),
        (".cloudfunctions.net", "Cloud Functions"),
        (".appspot.com", "App Engine"),
        (".firebaseio.com", "Firebase Realtime Database"),
    ];

    private static readonly Dictionary<string, string> Apis = new(StringComparer.OrdinalIgnoreCase)
    {
        ["storage"] = "Cloud Storage", ["pubsub"] = "Pub/Sub", ["firestore"] = "Firestore", ["datastore"] = "Datastore", ["bigquery"] = "BigQuery",
        ["bigquerystorage"] = "BigQuery", ["secretmanager"] = "Secret Manager", ["cloudkms"] = "Cloud KMS", ["sqladmin"] = "Cloud SQL Admin API",
        ["spanner"] = "Spanner", ["bigtable"] = "Bigtable", ["logging"] = "Cloud Logging", ["monitoring"] = "Cloud Monitoring", ["cloudtrace"] = "Cloud Trace",
        ["cloudtasks"] = "Cloud Tasks", ["container"] = "GKE API", ["compute"] = "Compute Engine API", ["run"] = "Cloud Run API",
        ["aiplatform"] = "Vertex AI", ["artifactregistry"] = "Artifact Registry", ["cloudresourcemanager"] = "Resource Manager",
        ["oauth2"] = "Google sign-in", ["sts"] = "Google sign-in", ["iamcredentials"] = "IAM (service account tokens)",
    };

    // What Google Cloud's status page calls each service above.
    private static readonly Dictionary<string, string[]> OnStatusPage = new()
    {
        ["Cloud Run"] = ["Cloud Run"], ["Cloud Run API"] = ["Cloud Run"], ["Cloud Functions"] = ["Google Cloud Functions"], ["App Engine"] = ["Google App Engine"],
        ["Cloud Storage"] = ["Google Cloud Storage"], ["Pub/Sub"] = ["Google Cloud Pub/Sub"], ["Firestore"] = ["Cloud Firestore"],
        ["Datastore"] = ["Google Cloud Datastore"], ["BigQuery"] = ["Google BigQuery"], ["Secret Manager"] = ["Secret Manager"],
        ["Cloud KMS"] = ["Cloud Key Management Service"], ["Cloud SQL Admin API"] = ["Google Cloud SQL"], ["Spanner"] = ["Cloud Spanner"],
        ["Bigtable"] = ["Google Cloud Bigtable"], ["Cloud Logging"] = ["Cloud Logging"], ["Cloud Monitoring"] = ["Cloud Monitoring"],
        ["Cloud Trace"] = ["Cloud Trace"], ["Cloud Tasks"] = ["Google Cloud Tasks"], ["GKE API"] = ["Google Kubernetes Engine"],
        ["Compute Engine API"] = ["Google Compute Engine"], ["Compute Engine VM"] = ["Google Compute Engine"],
        ["Vertex AI"] = ["Vertex Gemini API", "Vertex AI Online Prediction"], ["Artifact Registry"] = ["Artifact Registry"],
        ["Artifact Registry (container images)"] = ["Artifact Registry"], ["Container Registry"] = ["Container Registry", "Artifact Registry"],
        ["Resource Manager"] = ["Resource Manager API"], ["Google sign-in"] = ["Identity and Access Management"],
        ["IAM (service account tokens)"] = ["Identity and Access Management"],
    };

    // A whole label (a region or its zone), or the start of europe-west2-docker.pkg.dev and the like. Not part of a resource's own name.
    private const string Region = @"(?<region>(?:africa|asia|australia|europe|me|northamerica|southamerica|us)-[a-z]+\d{1,2})";
    private static readonly Regex InHost = new($@"(?:^|\.){Region}(?:-[a-z])?\.|^{Region}-[a-z0-9-]+\.(?:googleapis\.com|pkg\.dev|cloudfunctions\.net)$", RegexOptions.IgnoreCase);

    // Docs, console and sign-in pages, and names every Google API error carries (types and scopes, not services).
    private static readonly string[] Noise = ["google.com", "goo.gle"];
    private static readonly string[] NoiseHosts = [Google, "type.googleapis.com", "www.googleapis.com"];

    public Dependency? Describe(string host, int? port)
    {
        if (host is "metadata.google.internal")
            return Found(host, port, "Google Cloud metadata server (gives workloads their credentials)", null);
        if (host == "gcr.io" || host.EndsWith(".gcr.io", StringComparison.OrdinalIgnoreCase))
            return Found(host, port, "Container Registry", null);
        if (host.EndsWith(".pkg.dev", StringComparison.OrdinalIgnoreCase))
            return Found(host, port, "Artifact Registry (container images)", null);
        if (host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) && host.Contains(".c.", StringComparison.OrdinalIgnoreCase))
            return Found(host, port, "Compute Engine VM", host.Split('.')[0]);
        foreach (var (suffix, service) in Hosts)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return Found(host, port, service, host.Split('.')[0]);
        }
        if (NoiseHosts.Contains(host, StringComparer.OrdinalIgnoreCase) || !host.EndsWith("." + Google, StringComparison.OrdinalIgnoreCase))
            return null;

        // bucket.storage.googleapis.com, europe-west2-aiplatform.googleapis.com, pubsub.europe-west2.rep.googleapis.com
        var labels = host[..^(Google.Length + 1)].Split('.');
        var api = Enumerable.Reverse(labels).Append(labels[^1][(labels[^1].LastIndexOf('-') + 1)..]).FirstOrDefault(Apis.ContainsKey);
        return Found(host, port, api is null ? "Google Cloud API" : Apis[api], api == "storage" && labels.Length > 1 ? string.Join('.', labels[..^1]) : null);
    }

    private static Dependency Found(string host, int? port, string service, string? name) =>
        new(host, port, service) 
        {
            Provider = ProviderNames.Gcp,
            ResourceName = name,
            Region = InHost.Match(host) is { Success: true } m ? m.Groups["region"].Value.ToLowerInvariant() : null,
            StatusNames = OnStatusPage.GetValueOrDefault(service, []),
        };

    public bool IsNoise(string host) =>
        NoiseHosts.Contains(host, StringComparer.OrdinalIgnoreCase) || Noise.Any(n => host == n || host.EndsWith("." + n, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<KnownError> Known(string text)
    {
        var isGoogle = Evidence.IsMatch(text);
        return Patterns.Where(p => isGoogle || !p.NeedsEvidence).SelectMany(p => p.Pattern.Matches(text).Select(p.Explain)).Where(k => k.Meaning.Length > 0);
    }

    /// <summary>Any gRPC service answers PERMISSION_DENIED and the like, so those only count in text that's plainly about Google Cloud.</summary>
    private static readonly Regex Evidence = new(@"googleapis|\bgoogle[. ](?:api|cloud|rpc|auth)|\bGoogleApiException\b|\bgcloud\b|\bGCP\b|gserviceaccount|\bcloudsql\b", RegexOptions.IgnoreCase);

    private static readonly (Regex Pattern, bool NeedsEvidence, Func<Match, KnownError> Explain)[] Patterns =
    [
        // The specific causes first: they say more than the status code that comes with them.
        (new(@"\bSERVICE_DISABLED\b|API has not been used in project \S+ before or it is disabled", RegexOptions.IgnoreCase), false,
            _ => new("API not enabled", "That Google Cloud API isn't turned on in the project the call is billed to. Someone who manages the project has to enable it; check it's the project you expect, too.") { Kind = FailureKind.Config }),
        (new(@"\bBILLING_DISABLED\b|requires billing to be enabled", RegexOptions.IgnoreCase), true,
            _ => new("Billing is off", "The project has no active billing account, so Google Cloud refuses the call: a closed or unpaid account, or a project that was never linked to one.") { Kind = FailureKind.Config }),
        (new(@"\bVPC_SERVICE_CONTROLS\b|Request is prohibited by organization's policy", RegexOptions.IgnoreCase), false,
            _ => new("VPC Service Controls", "A service perimeter blocks this call: the caller is outside the perimeter around the project, whatever its roles are. The id in the message finds the denial in the audit log.") { Kind = FailureKind.Auth }),
        (new(@"Permission '?(?<p>[a-z]\w*(?:\.\w+){2,})'? denied|does not have (?<p>[a-z]\w*(?:\.\w+){2,}) access|(?:missing|required) permission:? '?(?<p>[a-z]\w*(?:\.\w+){2,})", RegexOptions.IgnoreCase), true,
            m => new($"Missing permission: {m.Groups["p"].Value}", $"The account has no role that includes {m.Groups["p"].Value} on that resource or its project. Grant the narrowest role that has it. Google also says this when the resource doesn't exist.") { Kind = FailureKind.Auth }),
        (new(@"default credentials were not found|Could not (?:automatically )?(?:load|determine) (?:the )?(?:default )?credentials|Application Default Credentials (?:are not available|were not found)", RegexOptions.IgnoreCase), false,
            _ => new("No Google credentials", "The Google Cloud library found no credentials: no service account is attached to where this runs, or on your own machine you haven't run gcloud auth application-default login.") { Kind = FailureKind.Auth }),
        (new(@"\binvalid_grant\b|\binvalid_rapt\b|Reauthentication (?:is needed|failed|required)", RegexOptions.IgnoreCase), true,
            _ => new("Google sign-in expired", "Google refused to renew the sign-in: it expired or was revoked, the service account key was deleted, or the machine's clock is off. On your own machine, sign in again with gcloud auth login (or gcloud auth application-default login for apps).") { Kind = FailureKind.Auth }),
        (new(@"\bZONE_RESOURCE_POOL_EXHAUSTED(?:_WITH_DETAILS)?\b"), false,
            _ => new("Zone out of machines", "Google Cloud has no spare machines of that type in that zone just now: try another zone or machine type, or later. It isn't your quota.") { Kind = FailureKind.Capacity }),
        (new(@"Quota exceeded for quota metric '(?<m>[^']+)'", RegexOptions.IgnoreCase), false,
            m => new("Quota exceeded", $"The project used up its quota for \"{m.Groups["m"].Value}\". Per-minute quotas recover by themselves: back off and retry, make fewer calls, or ask for more on the project's Quotas page.") { Kind = FailureKind.Throttled }),
        (new(@"\b(?:userRateLimitExceeded|rateLimitExceeded)\b"), false,
            _ => new("rateLimitExceeded", "Too many calls in a short time for the project or user: back off and retry, or batch the calls.") { Kind = FailureKind.Throttled }),

        // Status codes: PERMISSION_DENIED in JSON, PermissionDenied from .NET's gRPC client.
        (new(@"\b(?:PERMISSION_DENIED|PermissionDenied)\b"), true, _ => Status("PERMISSION_DENIED")),
        (new(@"\b(?:UNAUTHENTICATED|Unauthenticated)\b"), true, _ => Status("UNAUTHENTICATED")),
        (new(@"\b(?:RESOURCE_EXHAUSTED|ResourceExhausted)\b"), true, _ => Status("RESOURCE_EXHAUSTED")),
        (new(@"\b(?:DEADLINE_EXCEEDED|DeadlineExceeded)\b"), true, _ => Status("DEADLINE_EXCEEDED")),
        (new(@"\bNOT_FOUND\b|StatusCode=""?NotFound\b"), true, _ => Status("NOT_FOUND")),
        (new(@"\bFAILED_PRECONDITION\b|StatusCode=""?FailedPrecondition\b"), true, _ => Status("FAILED_PRECONDITION")),
        (new(@"\bUNAVAILABLE\b|StatusCode=""?Unavailable\b"), true, _ => Status("UNAVAILABLE")),
    ];

    private static KnownError Status(string code) => code switch
    {
        "PERMISSION_DENIED" => new(code, "Google Cloud refused: the account is signed in but has no role that allows this. It can also mean the API is off in the project, or the resource doesn't exist.") { Kind = FailureKind.Auth },
        "UNAUTHENTICATED" => new(code, "The call had no valid credentials: a missing or expired token, or one meant for another service.") { Kind = FailureKind.Auth },
        "RESOURCE_EXHAUSTED" => new(code, "A quota or rate limit was reached (or, less often, a message was bigger than gRPC allows). Back off and retry; if it keeps happening, make fewer calls or ask for more quota.") { Kind = FailureKind.Throttled },
        "DEADLINE_EXCEEDED" => new(code, "The call didn't finish within the caller's deadline: the service is slow, the network path is blocked, or the deadline is too short. The work may still have been done.") { Kind = FailureKind.Timeout },
        "NOT_FOUND" => new(code, "It doesn't exist in that project and location: a wrong name, project or region, or it was deleted.") { Kind = FailureKind.NotFound },
        "FAILED_PRECONDITION" => new(code, "The resource isn't in a state that allows this, so retrying won't help until that changes. In Firestore it usually means a query needs an index; the message links to it."),
        "UNAVAILABLE" => new(code, "The service couldn't be reached or was briefly down: safe to retry with back-off. If it lasts, check the network path and Google Cloud's status page."),
        _ => new(code, ""),
    };
}
