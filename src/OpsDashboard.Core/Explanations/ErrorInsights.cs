using System.Text.RegularExpressions;

namespace OpsDashboard.Core.Explanations;

/// <summary>What kind of failure an error message describes, which says where to look next.</summary>
public enum FailureKind
{
    Unknown,
    Timeout,
    Refused,
    Dns,
    Auth,
    Tls,
    NotFound,
    Config,
    Throttled,
    Capacity,
}

/// <summary>A Kubernetes Service named by an in-cluster address (&lt;service&gt;.&lt;namespace&gt;.svc.cluster.local).</summary>
public sealed record KubeServiceRef(string Service, string Namespace);

/// <summary>Something the failing code was trying to reach: a host, and the cloud service or in-cluster Service it is.</summary>
public sealed record Dependency(string Host, int? Port, string Service)
{
    /// <summary>The provider whose service this is (e.g. "azure"), when a provider recognised the host.</summary>
    public string? Provider { get; init; }

    /// <summary>The provider's resource type behind the host (e.g. microsoft.cache/redisenterprise).</summary>
    public string? ResourceType { get; init; }

    /// <summary>The resource's name, from the host (cloud service hosts usually start with it).</summary>
    public string? ResourceName { get; init; }

    public KubeServiceRef? KubeService { get; init; }

    /// <summary>The region the host names, as the provider writes it (e.g. "eu-west-2").</summary>
    public string? Region { get; init; }

    /// <summary>What the provider's status page calls this service. Exact names: they link an error to an open incident.</summary>
    public IReadOnlyList<string> StatusNames { get; init; } = [];

    public bool IsExternal => Provider is null && KubeService is null;
}

/// <summary>A cloud service named by the error itself, such as by its SDK's exception type, without saying which host or region.</summary>
/// <param name="StatusNames">What the provider's status page calls it, as in <see cref="Dependency.StatusNames"/>.</param>
/// <param name="ServiceFault">The text says the service itself failed (such as "Service Unavailable"), rather than refusing the request.</param>
public sealed record ServiceMention(string Provider, string Service, IReadOnlyList<string> StatusNames, bool ServiceFault);

/// <summary>A recognised error (an HTTP status, a SQL error number, a cloud error code...) and what it means.</summary>
public sealed record KnownError(string Code, string Meaning)
{
    /// <summary>The kind of failure this code always means, for when the wording around it doesn't say.</summary>
    public FailureKind Kind { get; init; }
}

/// <summary>
/// The likely cause of an error: the exception (if any) and where in the app's own code it came from, what it was
/// trying to reach, the recognised error codes in it, and what kind of failure it is.
/// </summary>
public sealed record ErrorDiagnosis(string? ExceptionType, string Message, string? Location, IReadOnlyList<Dependency> Dependencies,
    IReadOnlyList<KnownError> Known, FailureKind Kind)
{
    /// <summary>Services the error names that <see cref="Dependencies"/> doesn't already cover.</summary>
    public IReadOnlyList<ServiceMention> Services { get; init; } = [];

    /// <summary>The same failure has the same exception (or first error code) and first dependency; used to find others failing the same way.</summary>
    public string Signature => $"{ExceptionType ?? Known.FirstOrDefault()?.Code ?? Kind.ToString()}|{Dependencies.FirstOrDefault()?.Host ?? ""}";

    public string? ShortType => ExceptionType?[(ExceptionType.LastIndexOf('.') + 1)..];

    /// <summary>Something useful was recognised: an exception, a dependency, a known code or a kind of failure.</summary>
    public bool HasFindings => ExceptionType is not null || Dependencies.Count > 0 || Known.Count > 0 || Kind != FailureKind.Unknown;
}

/// <summary>
/// What a cloud provider knows about error text: the host names of its services and the error codes its APIs use.
/// Registered by provider plugins; pure (no I/O), so it can be used in rules and tested.
/// </summary>
public interface IErrorKnowledge
{
    /// <summary>The provider service behind a host name, or null if the host isn't one of this provider's.</summary>
    Dependency? Describe(string host, int? port);

    /// <summary>Hosts that turn up in error text but aren't what the code was talking to (docs links, sign-in endpoints).</summary>
    bool IsNoise(string host) => false;

    /// <summary>The provider's own error codes recognised in the text, each with what it means.</summary>
    IEnumerable<KnownError> Known(string text) => [];

    /// <summary>The provider's services that the text names other than by host, such as by an SDK's exception type.</summary>
    IEnumerable<ServiceMention> Services(string text) => [];
}

/// <summary>
/// Reads the likely cause of an error from its text: an exception message, a stack trace, log lines, an API error or a
/// Kubernetes event. Rules only (no AI) and pure, so it is unit tested. Cloud-specific hosts and codes come from the
/// <see cref="IErrorKnowledge"/> passed in.
/// </summary>
public static partial class ErrorInsights
{
    // Hosts that turn up in error text but aren't what the code was talking to, whatever the cloud.
    private static readonly string[] NoiseHosts = ["github.io", "github.com", "stackoverflow.com"];

    /// <summary>The likely cause from log lines (oldest first): the first exception in them, its location, dependencies and known codes.</summary>
    public static ErrorDiagnosis? DiagnoseLines(IEnumerable<string> lines, IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        knowledge ??= [];
        var text = lines.SelectMany(l => l.Split('\n')).Select(l => l.TrimEnd('\r')).ToList();
        var index = text.FindIndex(l => ExceptionLine().IsMatch(l));
        if (index < 0)
        {
            // No exception: the lines may still name a known error or a dependency.
            var plain = Diagnose(string.Join("\n", text), knowledge);
            return plain.HasFindings ? plain : null;
        }
        var match = ExceptionLine().Match(text[index]);
        // The message often goes on for a few lines (inner exceptions start "--->"), until the stack trace.
        var detail = string.Join("\n", text.Skip(index).TakeWhile(l => !StackFrame().IsMatch(l)));
        var frames = text.Skip(index).Select(l => StackFrame().Match(l)).Where(m => m.Success).ToList();
        return Build(match.Groups["type"].Value, match.Groups["message"].Value.Trim(), Location(frames), detail, knowledge);
    }

    /// <summary>
    /// The likely cause from a single error text (an exception's ToString, an API error, an event message). Never null:
    /// when nothing is recognised, <see cref="ErrorDiagnosis.HasFindings"/> is false.
    /// </summary>
    public static ErrorDiagnosis Diagnose(string? text, IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        knowledge ??= [];
        text ??= "";
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var index = lines.FindIndex(l => ExceptionLine().IsMatch(l));
        if (index >= 0)
        {
            var match = ExceptionLine().Match(lines[index]);
            var frames = lines.Skip(index).Select(l => StackFrame().Match(l)).Where(m => m.Success).ToList();
            return Build(match.Groups["type"].Value, match.Groups["message"].Value.Trim(), Location(frames), text, knowledge);
        }
        var first = lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return Build(null, first, null, text, knowledge);
    }

    private static ErrorDiagnosis Build(string? type, string message, string? location, string errorText, IReadOnlyList<IErrorKnowledge> knowledge)
    {
        var known = Known(errorText, knowledge);
        var kind = Classify(errorText);
        if (kind == FailureKind.Unknown)
            kind = known.Select(k => k.Kind).FirstOrDefault(k => k != FailureKind.Unknown);
        var dependencies = Dependencies(errorText, knowledge);
        return new(type, message.Length > 240 ? message[..240].TrimEnd() + "…" : message, location, dependencies, known, kind)
        {
            Services = Services(errorText, dependencies, knowledge),
        };
    }

    /// <summary>A host says more than an exception type (often the region), so a service with a host is left out.</summary>
    private static List<ServiceMention> Services(string text, List<Dependency> dependencies, IReadOnlyList<IErrorKnowledge> knowledge) =>
        knowledge.SelectMany(k => k.Services(text))
            .Where(s => !dependencies.Any(d => d.Provider == s.Provider && d.StatusNames.Intersect(s.StatusNames).Any()))
            .DistinctBy(s => (s.Provider, s.Service)).ToList();

    private static string? Location(List<Match> frames)
    {
        var own = frames.FirstOrDefault(f => f.Groups["file"].Success) ?? frames.FirstOrDefault(f => !IsFramework(f.Groups["method"].Value));
        return own is null ? null
            : own.Groups["file"].Success
                ? $"{Path.GetFileName(own.Groups["file"].Value)} line {own.Groups["line"].Value}, in {ShortMethod(own.Groups["method"].Value)}"
                : ShortMethod(own.Groups["method"].Value);
    }

    /// <summary>The hosts named in error text, with what each one is.</summary>
    public static List<Dependency> Dependencies(string text, IReadOnlyList<IErrorKnowledge>? knowledge = null)
    {
        knowledge ??= [];
        return HostPattern().Matches(text)
            .Select(m => (Host: m.Groups["host"].Value.ToLowerInvariant().TrimEnd('.'), Port: int.TryParse(m.Groups["port"].Value, out var p) ? p : (int?)null))
            .DistinctBy(h => h.Host)
            .Select(h => (h.Host, Known: knowledge.Select(k => k.Describe(h.Host, h.Port)).FirstOrDefault(d => d is not null), h.Port))
            // A provider's service host is never noise, even under a domain that otherwise is (e.g. *.postgres.database.azure.com).
            .Where(h => h.Known is not null || !IsNoise(h.Host, knowledge))
            .Select(h => h.Known ?? Describe(h.Host, h.Port))
            .ToList();
    }

    private static bool IsNoise(string host, IReadOnlyList<IErrorKnowledge> knowledge) =>
        NoiseHosts.Any(n => host == n || host.EndsWith("." + n, StringComparison.Ordinal)) || knowledge.Any(k => k.IsNoise(host));

    private static Dependency Describe(string host, int? port)
    {
        if (host.EndsWith(".svc.cluster.local", StringComparison.Ordinal) || host.EndsWith(".svc", StringComparison.Ordinal))
        {
            var parts = host.Split('.');
            return new Dependency(host, port, "Kubernetes Service") { KubeService = new(parts[0], parts.Length > 1 ? parts[1] : "") };
        }
        return new Dependency(host, port, "External host");
    }

    /// <summary>What kind of failure the error text describes, from the words .NET, Redis, SQL, HTTP and Kubernetes use.</summary>
    public static FailureKind Classify(string text)
    {
        bool Has(params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("Name or service not known", "No such host is known", "nodename nor servname", "NameResolution", "Temporary failure in name resolution", "getaddrinfo", "no such host"))
            return FailureKind.Dns;
        if (Has("remote certificate", "SSL connection", "TLS handshake", "certificate verify failed", "x509:", "AuthenticationException", "unexpected EOF"))
            return FailureKind.Tls;
        if (Has(" 429", "(429)", "Too Many Requests", "TooManyRequests", "throttl", "rate limit", "RateLimiting", "Number 40501", "Error Number:40501", "ServerBusy"))
            return FailureKind.Throttled;
        if (Has("timed out", "timeout", "TimedOut", "ConnectTimeout", "Connection Timeout Expired", "deadline exceeded", "i/o timeout",
                "did not properly respond after a period of time", "A task was canceled", "The operation was canceled", "TaskCanceledException", "OperationCanceledException"))
            return FailureKind.Timeout;
        if (Has("Connection refused", "ConnectionRefused", "actively refused", "ECONNREFUSED", "No connection could be made"))
            return FailureKind.Refused;
        if (Has("Insufficient cpu", "Insufficient memory", "OOMKilled", "OutOfMemory", "QuotaExceeded", "exceeded quota", "No space left"))
            return FailureKind.Capacity;
        if (Has(" 401", "(401)", " 403", "(403)", "Unauthorized", "Forbidden", "Login failed", "AuthenticationFailed", "AuthorizationFailed", "WRONGPASS", "NOAUTH",
                "AADSTS", "CredentialUnavailable", "DefaultAzureCredential failed", "az login", "InvalidAuthenticationToken", "ExpiredAuthenticationToken",
                "InsufficientAccessError", "Authorization_RequestDenied", "RBACAccessDenied", "AccessDenied", "permission", "cannot get resource", "cannot list resource"))
            return FailureKind.Auth;
        if (Has(" 404", "(404)", "does not exist", "ResourceNotFound", "Could not find stored procedure", "Invalid object name", "Invalid column name", "NotFound", "manifest unknown"))
            return FailureKind.NotFound;
        if (Has("Value cannot be null", "ArgumentNullException", "is not configured", "connection string", "OptionsValidationException", "CreateContainerConfigError", "configmap", "not set",
                "Unable to resolve service for type", "Could not load file or assembly", "MissingMethodException", "TypeLoadException"))
            return FailureKind.Config;
        return FailureKind.Unknown;
    }

    // Known error codes and messages, and what they mean. Matched on the error text; order only affects display.
    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] KnownErrors =
    [
        // HTTP status codes, as .NET, cloud SDKs and probes report them.
        (Http(), m => HttpStatus(int.Parse(m.Groups["code"].Value))),
        // "503: Service Unavailable" at the start of a line, as health checks and some APIs write it.
        (new(@"(?m)^\s*(?<code>[45]\d\d):\s"), m => HttpStatus(int.Parse(m.Groups["code"].Value))),

        // SQL Server / Azure SQL error numbers.
        (new(@"(?:Error Number:|Number=|SqlException \(0x80131904\).*?\b|error )\s*(?<n>18456|40613|40501|40197|40544|4060|2812|208|207|515|2628|8152|1222|1205|-2|10928|10929|547|2627|2601|40615|40532|233|53)\b", RegexOptions.IgnoreCase),
            m => SqlError(m.Groups["n"].Value)),
        (new(@"Login failed for user", RegexOptions.IgnoreCase), _ => SqlError("18456")),
        (new(@"Could not find stored procedure", RegexOptions.IgnoreCase), _ => SqlError("2812")),
        (new(@"Invalid object name", RegexOptions.IgnoreCase), _ => SqlError("208")),
        (new(@"Invalid column name", RegexOptions.IgnoreCase), _ => SqlError("207")),
        (new(@"was deadlocked", RegexOptions.IgnoreCase), _ => SqlError("1205")),

        // .NET start-up and wiring errors that usually come with a new release.
        (new(@"Unable to resolve service for type '(?<t>[^']+)'"), m => new("Missing registration", $"The app asked dependency injection for {m.Groups["t"].Value.Split('.')[^1]} and nothing was registered for it: a registration missing from start-up, or a new dependency added without one.")),
        (new(@"Could not load file or assembly|MissingMethodException|TypeLoadException|Method not found:"), _ => new("Assembly mismatch", "Code was built against a different version of a library than the one deployed: a package version mismatch between projects, or a partial deployment.")),
        (new(@"OptionsValidationException"), _ => new("Invalid settings", "A settings section failed validation at start-up: a value is missing or out of range in configuration.")),

        // Kubernetes RBAC: 'User "x" cannot list resource "pods" in API group "" in the namespace "shop"'.
        (new(@"cannot (?<verb>\w+) resource ""(?<res>[^""]+)""(?: in API group ""[^""]*"")?(?: in the namespace ""(?<ns>[^""]+)"")?"),
            m => new("Kubernetes RBAC", $"Kubernetes refused: your identity may not {m.Groups["verb"].Value} {m.Groups["res"].Value}{(m.Groups["ns"].Success ? $" in {m.Groups["ns"].Value}" : " cluster-wide")}. It needs a Role or ClusterRole binding that allows it (e.g. the built-in view role).")),

        // Kubernetes: image pulls, scheduling, mounts and probes.
        (new(@"manifest unknown|manifest for .+ not found|not found: manifest", RegexOptions.IgnoreCase),
            _ => new("Image tag not found", "The registry has no image with that name and tag: a typo, a tag that was never pushed, or one that was deleted.")),
        (new(@"pull access denied|failed to authorize|unauthorized: authentication required", RegexOptions.IgnoreCase),
            _ => new("Registry refused the pull", "The node couldn't authenticate to the container registry: check the cluster's pull identity has read access to it, or the pod's image pull secret.")),
        (new(@"Insufficient (?<r>cpu|memory|pods|nvidia\.com/gpu)", RegexOptions.IgnoreCase),
            m => new($"Insufficient {m.Groups["r"].Value}", $"No node has enough unreserved {m.Groups["r"].Value} for the pod's requests. Lower its requests, free capacity, or let the cluster autoscaler add nodes (check its maximum).")),
        (new(@"didn't match Pod's node affinity|didn't match node selector|node\(s\) didn't match", RegexOptions.IgnoreCase),
            _ => new("No matching node", "The pod's node selector or affinity rules don't match any node with room: check its nodeSelector, affinity and the node pools' labels.")),
        (new(@"untolerated taint|had taint", RegexOptions.IgnoreCase),
            _ => new("Node taints", "The nodes with room have taints the pod doesn't tolerate (e.g. a system or spot pool). Add a toleration or target another pool.")),
        (new(@"unbound immediate PersistentVolumeClaims|persistentvolumeclaim .* not found", RegexOptions.IgnoreCase),
            _ => new("Volume claim not bound", "The pod's PersistentVolumeClaim has no volume yet: the storage class can't provision one, or it's in another zone than the nodes.")),
        (new(@"secrets-store|SecretProviderClass|csi-secrets", RegexOptions.IgnoreCase),
            _ => new("Secrets CSI mount failed", "The Secrets Store CSI driver couldn't fetch the secrets: check the SecretProviderClass, the identity it uses and its access to the secret store, and that the secret names exist.")),
        (new(@"(?:Readiness|Liveness|Startup) probe failed: HTTP probe failed with statuscode: (?<code>\d{3})", RegexOptions.IgnoreCase),
            m => new($"Probe answered {m.Groups["code"].Value}", $"The app is running and answering its health endpoint, but with HTTP {m.Groups["code"].Value}, so it reports itself unhealthy. Its logs (and its health checks' own detail) say which check fails: often a database, cache or other dependency it can't reach.")),
        (new(@"probe failed: .*(?:connection refused|connect: connection refused)", RegexOptions.IgnoreCase),
            _ => new("Probe connection refused", "Nothing is listening on the probe's port: the app hasn't started listening yet (a startup probe or initial delay may be too short), or the probe's port is wrong.")),
        (new(@"probe failed: .*(?:context deadline exceeded|Client\.Timeout|timeout)", RegexOptions.IgnoreCase),
            _ => new("Probe timed out", "The health endpoint didn't answer within the probe's timeout: the app is overloaded, blocked, or the check itself is slow (it may call dependencies).")),
        (new(@"OOMKilled", RegexOptions.IgnoreCase),
            _ => new("OOMKilled", "The container used more memory than its limit and was killed. Raise the memory limit or find what's using it.")),
        (new(@"BackoffLimitExceeded", RegexOptions.IgnoreCase),
            _ => new("BackoffLimitExceeded", "A Job's pods failed more times than it allows (backoffLimit), so Kubernetes stopped retrying. The pods' exit codes and logs say why they failed.")),
    ];

    /// <summary>The recognised error codes and messages in the text, each with what it means. Duplicates are dropped.</summary>
    public static List<KnownError> Known(string text, IReadOnlyList<IErrorKnowledge>? knowledge = null) =>
        KnownErrors.SelectMany(k => k.Pattern.Matches(text).Select(k.Explain))
            .Concat((knowledge ?? []).SelectMany(k => k.Known(text)))
            .Where(k => k.Meaning.Length > 0)
            .DistinctBy(k => k.Code)
            .Take(6)
            .ToList();

    /// <summary>Where to look next for a kind of failure, in plain words.</summary>
    public static string Advice(FailureKind kind, Dependency? dependency)
    {
        var target = dependency is null ? "the service" : dependency.Service is "External host" or "Kubernetes Service" ? dependency.Host : $"the {dependency.Service}";
        var capitalised = char.ToUpperInvariant(target[0]) + target[1..];
        return kind switch
        {
            FailureKind.Timeout => $"Nothing answered in time. Usually the network path to {target} (private endpoint, private DNS zone linked to the caller's network, firewall or security group rules, VPN), or {target} itself being down or overloaded.",
            FailureKind.Refused => $"Something answered but refused the connection: often the wrong port, or {target} not listening (stopped, or still starting).",
            FailureKind.Dns => "The name didn't resolve. For a private endpoint, check the private DNS zone is linked to the caller's network (or you're on the VPN); otherwise check the host name in configuration.",
            FailureKind.Auth => $"{capitalised} rejected the credentials or the caller lacks permission: a missing role assignment, a changed key or password, an expired secret, or the wrong tenant or audience.",
            FailureKind.Tls => "The secure connection failed: a certificate that isn't trusted, has expired or doesn't match the host name, or a TLS version mismatch.",
            FailureKind.NotFound => $"Something expected doesn't exist on {target}: a database object, path, secret or resource. Often a version or migration mismatch, a deleted resource, or the wrong environment's configuration.",
            FailureKind.Config => "A setting or secret is missing or empty: check the configuration (config maps, secret references, environment variables, app settings).",
            FailureKind.Throttled => $"{capitalised} is rejecting requests because of a rate or resource limit. Retries with back-off help; persistent throttling means more capacity (a higher tier, more throughput units) or fewer calls.",
            FailureKind.Capacity => "Something ran out of room: memory, CPU, disk, a quota or node capacity. Raise the limit, add capacity, or find what's using it.",
            _ => "The exception and its location are the best lead: the code around that line, and what happened just before it.",
        };
    }

    /// <summary>A short name for a kind of failure, e.g. for a summary line.</summary>
    public static string Describe(FailureKind kind) => kind switch
    {
        FailureKind.Timeout => "Timed out",
        FailureKind.Refused => "Connection refused",
        FailureKind.Dns => "Name didn't resolve",
        FailureKind.Auth => "Access denied",
        FailureKind.Tls => "Secure connection failed",
        FailureKind.NotFound => "Not found",
        FailureKind.Config => "Missing configuration",
        FailureKind.Throttled => "Throttled",
        FailureKind.Capacity => "Out of capacity",
        _ => "Failed",
    };

    private static KnownError HttpStatus(int code) => code switch
    {
        400 => new("HTTP 400", "Bad request: the caller sent something the service rejects (a malformed body, missing field or invalid parameter)."),
        401 => new("HTTP 401", "Unauthorised: no valid credentials. A missing or expired token, a wrong key, or the wrong audience or tenant."),
        403 => new("HTTP 403", "Forbidden: signed in, but not allowed. A missing role assignment or access policy, a firewall or network rule, or a policy blocking it."),
        404 => new("HTTP 404", "Not found: the URL, resource or item doesn't exist. A wrong path or name, a deleted resource, or a version mismatch between caller and service."),
        405 => new("HTTP 405", "Method not allowed: the URL exists but not for that verb (e.g. a GET to a POST-only endpoint), often a wrong route."),
        408 => new("HTTP 408", "Request timeout: the service gave up waiting for the request."),
        409 => new("HTTP 409", "Conflict: the change clashes with the current state (it already exists, or someone else changed it first)."),
        410 => new("HTTP 410", "Gone: the endpoint or item was removed on purpose (e.g. a retired API version)."),
        412 => new("HTTP 412", "Precondition failed: the item changed since it was read (an ETag mismatch)."),
        413 => new("HTTP 413", "Payload too large: the request body is over the service's limit."),
        415 => new("HTTP 415", "Unsupported media type: the request's Content-Type isn't one the service accepts."),
        422 => new("HTTP 422", "Unprocessable: the request was well-formed but failed the service's validation."),
        429 => new("HTTP 429", "Too many requests: throttled by a rate limit. Back off and retry; persistent throttling needs more capacity or fewer calls."),
        499 => new("HTTP 499", "Client closed the request: the caller gave up (timed out or cancelled) before the service answered."),
        500 => new("HTTP 500", "Internal server error: the service failed while handling the request. Its own logs and exceptions say why."),
        502 => new("HTTP 502", "Bad gateway: a proxy or gateway (ingress, load balancer, API gateway) got a bad answer or none from the service behind it, which is often down or restarting."),
        503 => new("HTTP 503", "Service unavailable: the service (or one it depends on) is down, overloaded, starting up, or reporting itself unhealthy."),
        504 => new("HTTP 504", "Gateway timeout: a proxy or gateway waited too long for the service behind it, which is slow or hung."),
        _ => new($"HTTP {code}", ""),
    };

    private static KnownError SqlError(string number) => number switch
    {
        "18456" => new("SQL 18456", "Login failed: wrong credentials, or the (managed) identity has no user in that database. With Entra auth, the identity needs a contained user (CREATE USER [name] FROM EXTERNAL PROVIDER)."),
        "40613" => new("SQL 40613", "Database not currently available: Azure SQL is reconfiguring, failing over or under maintenance. Usually brief; retries should handle it."),
        "40501" => new("SQL 40501", "Service busy: Azure SQL is throttling. Retry after 10 seconds; persistent means the tier is too small for the load."),
        "10928" or "10929" => new($"SQL {number}", "Resource limit reached (workers or sessions): too many concurrent requests for the tier. Scale up, or reduce connections and long queries."),
        "4060" => new("SQL 4060", "Cannot open database: it doesn't exist, the name is wrong, or the login has no access to it."),
        "2812" => new("SQL 2812", "Stored procedure not found: the code expects one the database doesn't have. Usually a missing migration or deployment, or the wrong database."),
        "208" => new("SQL 208", "Invalid object name: a table or view the code expects doesn't exist. Usually a missing migration, or the wrong database or schema."),
        "1205" => new("SQL 1205", "Deadlock: two transactions blocked each other and this one was chosen to fail. Retry; frequent deadlocks need query or index changes."),
        "-2" => new("SQL timeout", "The query or connection didn't finish within the command timeout: a slow query, blocking, or the database being overloaded."),
        "207" => new("SQL 207", "Invalid column name: the code expects a column the table doesn't have. Usually a migration that wasn't run, or code ahead of (or behind) the database."),
        "515" => new("SQL 515", "Cannot insert NULL: a required column was left empty."),
        "2628" or "8152" => new($"SQL {number}", "Data would be truncated: a value is longer than its column allows."),
        "1222" => new("SQL 1222", "Lock request timed out: blocked by another long transaction."),
        "40197" => new("SQL 40197", "The service hit an error processing the request (often during a failover or upgrade). Retry."),
        "40544" => new("SQL 40544", "The database has reached its size quota: it can't grow until it's scaled up or data is removed."),
        "547" => new("SQL 547", "Constraint violation (foreign key or check): the data refers to something missing, or breaks a rule."),
        "2627" or "2601" => new($"SQL {number}", "Duplicate key: a row with that unique value already exists."),
        "40615" => new("SQL 40615", "Blocked by the server firewall: the caller's IP isn't allowed. Use a private endpoint, a network rule, or a firewall rule."),
        "40532" => new("SQL 40532", "Cannot open server: the login names a server that doesn't match, usually a wrong user@server format."),
        "53" or "233" => new($"SQL {number}", "Couldn't reach the server: network path, DNS or firewall between the caller and the database."),
        _ => new($"SQL {number}", ""),
    };

    private static bool IsFramework(string method) =>
        method.StartsWith("System.", StringComparison.Ordinal) || method.StartsWith("Microsoft.", StringComparison.Ordinal)
        || method.StartsWith("StackExchange.", StringComparison.Ordinal) || method.StartsWith("Npgsql.", StringComparison.Ordinal)
        || method.StartsWith("Azure.", StringComparison.Ordinal) || method.StartsWith("Amazon.", StringComparison.Ordinal)
        || method.StartsWith("Google.", StringComparison.Ordinal) || method.StartsWith("Polly.", StringComparison.Ordinal);

    // "Contoso.Redis.RedisLockProvider.AcquireAsync(String lockKey, ...)" → "RedisLockProvider.AcquireAsync"
    private static string ShortMethod(string method)
    {
        var parts = method.Split('(')[0].Split('.');
        return parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : parts[0];
    }

    [GeneratedRegex(@"^\s*(?:Unhandled exception\.\s*|(?:fail|crit): [^\n]*?)?(?<type>[A-Z][\w]*(?:\.[A-Z][\w]*)*(?:Exception|Error)):\s(?<message>.*)$")]
    private static partial Regex ExceptionLine();

    [GeneratedRegex(@"^\s+at (?<method>.+?)(?: in (?<file>.+):line (?<line>\d+))?\s*$")]
    private static partial Regex StackFrame();

    // A host name, standing alone or after "://" in a URL, but not after a single "/" (a path segment).
    [GeneratedRegex(@"(?<![\w.@-])(?<!(?<!/)/)(?<host>(?:[a-z0-9-]+\.)+(?:net|com|io|org|local|svc|internal|on\.aws|run\.app|pkg\.dev|workers\.dev|pages\.dev))(?::(?<port>\d{2,5}))?(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex HostPattern();

    // "status code 503", "StatusCode: 503", "503 (Service Unavailable)", "statuscode: 503", "Status: 503", "HTTP 503".
    [GeneratedRegex(@"(?:status ?code[:=]?\s*|Status[:=]\s*|HTTP/?\d?\.?\d?\s+|\bresponse status code does not indicate success:\s*)(?<code>[45]\d\d)\b|\b(?<code>[45]\d\d) \((?:Bad Request|Unauthorized|Forbidden|Not Found|Conflict|Too Many Requests|Internal Server Error|Bad Gateway|Service Unavailable|Gateway Timeout)\)", RegexOptions.IgnoreCase)]
    private static partial Regex Http();
}
