using System.Text.RegularExpressions;
using OpsDashboard.Core.Explanations;

namespace OpsDashboard.Plugins.Azure;

/// <summary>
/// What Data Factory and Logic Apps error codes, Key Vault refusals and TLS "couldn't check" errors mean, for the "Why?"
/// on background jobs, expiry and alerts. Pure, so unit tested.
/// </summary>
public sealed class AzureHealthKnowledge : IErrorKnowledge
{
    public Dependency? Describe(string host, int? port) => null;

    public bool IsNoise(string host) => false;

    public IEnumerable<KnownError> Known(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : Rules.SelectMany(r => r.Pattern.Matches(text).Select(r.Explain))
                .Where(k => k.Code.Length > 0 && k.Meaning.Length > 0)
                .DistinctBy(k => k.Code)
                .Take(8);

    private static readonly (Regex Pattern, Func<Match, KnownError> Explain)[] Rules =
    [
        // ---------- Data Factory ----------
        (new(@"Operation on target (?<a>.+?) failed", RegexOptions.IgnoreCase),
            m => new("Failing activity", $"The pipeline failed because its activity '{m.Groups["a"].Value.Trim()}' failed. That activity's own error code and message (below, or in the run's activity list in Data Factory Studio) is the root cause; the pipeline message only wraps it.")),
        (new(@"error ?code[:=]?\s*'?(?<n>\d{4})\b", RegexOptions.IgnoreCase), m => AdfCode(m.Groups["n"].Value)),
        (new(@"\b(?<c>UserErrorFailedToConnectToSqlServer|SqlFailedToConnect)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "The copy couldn't connect to SQL Server or Azure SQL: the server's firewall or private endpoint doesn't let the integration runtime in, the server name or credentials in the linked service are wrong, or the identity has no user in that database. Test the linked service's connection from Data Factory Studio.")),
        (new(@"\b(?<c>UserErrorSqlOperationFailed|SqlOperationFailed)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "Connected to SQL, but the statement failed: a missing table or column, a type or length mismatch, a constraint, or a timeout. The SQL error number in the message says which.")),
        (new(@"\b(?<c>UserErrorInvalidColumnMapping\w*|ColumnNameNotFound|UserErrorColumnNameNotFound\w*|ColumnNotFound)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "A column in the copy's mapping isn't in the source or sink: the schema changed (a renamed or dropped column). Re-import the schema or fix the mapping.")),
        (new(@"\b(?<c>UserErrorTypeConversion\w*|TypeConversionFailure|TypeConversionError)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "A value couldn't be converted to the sink column's type (text into a number or date, a value too long). Usually new or bad data in the source; enable fault tolerance to skip and log such rows, or fix the mapping's types.")),
        (new(@"\b(?<c>UserErrorSourceBlobNotExist\w*|UserErrorFileNotFound|PathNotFound|FileNotFound|UserErrorSourceNotExist)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "The file or folder the activity reads doesn't exist: the upstream job that writes it didn't run or wrote it elsewhere, or the path or date expression is wrong.")),
        (new(@"\b(?<c>AzureBlobOperationFailed|AdlsGen2OperationFailed|UserErrorAdlsGen2\w*)\b", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Value, "A storage call failed. A 403 inside the message means the factory's identity lacks a Storage Blob Data role, or the account's firewall doesn't allow the integration runtime; a 404 means the container or path is missing.")),
        (new(@"\b(?<c>UserErrorJreNotFound|JreNotFound|JavaNotFound)\b|Java Runtime Environment cannot be found", RegexOptions.IgnoreCase),
            m => new(m.Groups["c"].Success ? m.Groups["c"].Value : "JRE not found", "Parquet or ORC on a self-hosted integration runtime needs Java on that machine: install a 64-bit JRE (or OpenJDK) there.")),
        (new(@"Self-?hosted (?:Integration Runtime|IR)[^.\n]*(?:offline|not online|unavailable)|integration runtime[^.\n]*is offline|\b(?<c>UserErrorSelfHostedIr\w*|SelfHostedIntegrationRuntimeOffline)\b", RegexOptions.IgnoreCase),
            _ => new("Self-hosted IR offline", "The self-hosted integration runtime the linked service uses isn't connected: its machine is off or asleep, the IR service stopped, its key was regenerated, or it can't reach Azure (proxy or outbound firewall). Check its status in Data Factory Studio under Manage > Integration runtimes, and on the machine itself.")),
        (new(@"failure ?type[:=]?\s*\(?(?<t>UserError|SystemError)\b|\((?<t>UserError|SystemError)\)", RegexOptions.IgnoreCase),
            m => m.Groups["t"].Value.Equals("UserError", StringComparison.OrdinalIgnoreCase)
                ? new("UserError", "Data Factory puts the fault on the pipeline's side, not the platform: its settings, the data, credentials or permissions, or a service it calls. Retrying won't help until that is fixed.")
                : new("SystemError", "Data Factory reports a fault on its own side or in the integration runtime. Often transient: a retry policy on the activity helps; if it persists, check Azure status for Data Factory in the region.")),
        (new(@"\b(?<c>UserError\w+)\b"),
            m => new(m.Groups["c"].Value, "A Data Factory user error: something in the pipeline's settings, data or permissions rather than the platform. The rest of the message says what.")),

        // ---------- Logic Apps ----------
        (new(@"\bActionFailed\b"),
            _ => new("ActionFailed", "An action inside the run failed, and the run failed because of it (a scope or condition reports this when something inside it failed). The failed action's own code and message, below or in the run history, is the root cause.")),
        (new(@"\bInvalidTemplate\b"),
            _ => new("InvalidTemplate", "An expression in the workflow couldn't be evaluated: it read a property that isn't in the input (e.g. a missing JSON field or a null), or a type didn't match. The message names the action and expression. Use ? (safe navigation) or coalesce() for optional fields.")),
        (new(@"\bExpressionEvaluationFailed\b"),
            _ => new("ExpressionEvaluationFailed", "An expression failed at run time, usually a missing property, a null or a bad type in the action's input.")),
        (new(@"\b(?<c>ActionResponseTimedOut|ActionTimedOut|WorkflowRunTimedOut)\b|\bcode[:=]?\s*'?(?<c>GatewayTimeout)\b"),
            m => new(m.Groups["c"].Value, "The action (or the run) went past its time limit: the service it calls is slow or hung. HTTP calls time out after about 2 minutes unless they use the async pattern; long work belongs in an async or polling call.")),
        (new(@"\bcode[:=]?\s*'?(?<c>Unauthorized)\b"),
            _ => new("Unauthorized", "The action's connection or credentials were rejected: an expired or revoked API connection (re-authorise it in the Logic App's API connections), a changed key, or a managed identity without access to the target.")),
        (new(@"\bcode[:=]?\s*'?(?<c>Forbidden)\b"),
            _ => new("Forbidden", "Signed in, but not allowed: the connection's account or the Logic App's managed identity lacks a role on the target, or a firewall or network rule blocks it.")),
        (new(@"\bcode[:=]?\s*'?(?<c>BadRequest)\b"),
            _ => new("BadRequest", "The target rejected what the action sent: a malformed body, a missing or invalid field, often after the data or the target's API changed. Compare the failed run's inputs with a good run's in the run history.")),
        (new(@"\bcode[:=]?\s*'?(?<c>NotFound)\b"),
            _ => new("NotFound", "What the action points at doesn't exist: a file, row, queue, URL or resource that was deleted, renamed, or is in another environment.")),
        (new(@"\bcode[:=]?\s*'?(?<c>TooManyRequests|429)\b"),
            _ => new("Throttled (429)", "The connector or the target is throttling the Logic App. Lower its concurrency (trigger or for-each), add a retry policy with back-off, or spread the load; connectors have per-connection limits.")),
        (new(@"\bcode[:=]?\s*'?(?<c>ServiceUnavailable|BadGateway|InternalServerError)\b"),
            m => new(m.Groups["c"].Value, "The target service failed or was unavailable when the action called it. Usually its own problem: its logs say why. A retry policy covers short outages.")),
        (new(@"\bcode[:=]?\s*'?(?<c>Terminated)\b"),
            _ => new("Terminated", "A Terminate action ended the run on purpose, with the status and message the workflow chose. The workflow's own logic decided to fail; the message says why.")),

        // ---------- Key Vault ----------
        (new(@"\bForbiddenByFirewall\b|Client address is not authori[sz]ed", RegexOptions.IgnoreCase),
            _ => new("ForbiddenByFirewall", "The vault's firewall doesn't allow this machine's address: it allows only selected networks or private endpoints. Connect to the VPN or a network it allows, or check its Networking settings. Your role on the vault isn't the problem.")),
        (new(@"\bForbiddenByConnection\b|Public network access is disabled", RegexOptions.IgnoreCase),
            _ => new("Public access off", "The vault only accepts private endpoint traffic: reach it from inside the network (VPN) with its private DNS zone resolving.")),

        // ---------- Microsoft Graph ----------
        (new(@"\bAuthorization_RequestDenied\b|Insufficient privileges to complete the operation", RegexOptions.IgnoreCase),
            _ => new("Graph: insufficient privileges", "Microsoft Graph refused your sign-in for listing owned applications: the tenant hasn't consented to that permission for this app, or policy blocks it. An admin can grant consent; expiry for the vaults and TLS hosts still works.")),

        // ---------- TLS / network ----------
        (new(@"no answer within 10 seconds|did not properly respond after a period of time|connected host has failed to respond", RegexOptions.IgnoreCase),
            _ => new("No answer", "Nothing answered on that host and port in time: a firewall dropping the traffic, a host only reachable on the VPN or a private network, or the wrong port.")),
        (new(@"forcibly closed by the remote host|Connection reset by peer|unexpected EOF|0 bytes from the transport stream|remote party has closed the transport stream", RegexOptions.IgnoreCase),
            _ => new("Handshake cut off", "The host accepted the connection but dropped it during the TLS handshake: it may not serve that host name (SNI), need a newer TLS version, or sit behind a proxy or WAF that blocks this client.")),
        (new(@"frame size|corrupted frame|wrong version number", RegexOptions.IgnoreCase),
            _ => new("Not TLS on that port", "Something answered but it doesn't speak TLS on that port: plain HTTP, or another service. Check the port.")),
        (new(@"RemoteCertificateNameMismatch|certificate isn't valid for", RegexOptions.IgnoreCase),
            _ => new("Name mismatch", "The certificate presented doesn't cover this host name: a missing name in the certificate's SANs, or the request reached a different site (a default certificate on a shared front end).")),
        (new(@"RemoteCertificateChainErrors|certificate isn't trusted|UntrustedRoot|PartialChain", RegexOptions.IgnoreCase),
            _ => new("Untrusted chain", "The certificate doesn't chain to a trusted root from this machine: a self-signed or private-CA certificate, or the server isn't sending its intermediate certificates.")),
    ];

    // Data Factory's numeric activity error codes (Troubleshoot activities, in the Data Factory docs).
    public static KnownError AdfCode(string code) => code switch
    {
        "2200" => new("ADF 2200", "Copy activity user error: the copy itself failed on the source or sink (connection, credentials, permissions, a missing file or table, or a schema or type mismatch). The text after the code names which side and why."),
        "2001" or "2002" => new($"ADF {code}", "The activity's output or settings are too large for Data Factory's limit (about 4 MB): return less from the activity, or write the result to storage and pass a reference."),
        "2010" => new("ADF 2010", "The self-hosted integration runtime is offline or unreachable: check its machine and service, and that it can reach Azure."),
        "2011" => new("ADF 2011", "The activity failed in what it runs (a function, notebook, stored procedure or script), or a value passed to it was empty or the wrong type. The message after the code is that code's own error."),
        "2103" or "2104" or "2105" => new($"ADF {code}", "A required property or parameter is missing, empty or the wrong type, often an expression that evaluated to null. Check the activity's settings and the pipeline parameters it uses."),
        "2108" => new("ADF 2108", "Web activity: calling the endpoint failed or it answered with an error status. The status code in the message says which: 401 or 403 is the activity's authentication (managed identity or key), 404 a wrong URL, 5xx the endpoint's own fault, a timeout a slow endpoint (web activities wait about 1 minute)."),
        "2109" => new("ADF 2109", "Web activity: the endpoint's response couldn't be used (not valid JSON, or too large). Check what the endpoint returns."),
        "2709" => new("ADF 2709", "The access token for the activity couldn't be got or was rejected: check the factory's managed identity has access to the target, and the resource (audience) in the activity's authentication."),
        "3602" or "3603" or "3608" => new($"ADF {code}", "Azure Function activity: the function call failed or returned something that isn't a JSON object. Check the function's own logs (Application Insights) for that invocation."),
        "4121" or "4122" or "4123" => new($"ADF {code}", "The credentials in the linked service were rejected or have expired: update the key, SAS token or secret (or its Key Vault reference)."),
        _ => new($"ADF {code}", ""),
    };
}
