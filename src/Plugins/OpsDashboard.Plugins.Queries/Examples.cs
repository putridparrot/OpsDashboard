using OpsDashboard.Core.Model;
using OpsDashboard.Core.Queries;

namespace OpsDashboard.Plugins.Queries;

/// <summary>
/// Starter queries, offered for whichever query languages are available. Application Insights queries use its own
/// table names (requests, exceptions…), so their target should be an Application Insights resource; Log Analytics
/// ones need the matching logs sent to the chosen workspace (noted in each description).
/// </summary>
internal static class Examples
{
    public const string Inventory = "Inventory";
    public const string Security = "Security posture";
    public const string Suspicious = "Suspicious calls";
    public const string Audit = "Who changed what";
    public const string Exceptions = "Exceptions and failures";
    public const string Performance = "Performance";
    public const string RedisSignalR = "Redis and SignalR";
    public const string ServiceBus = "Service Bus";
    public const string Search = "Search";

    private const string Graph = "resource-graph";
    private const string Logs = "log-analytics";

    private static SavedQuery Q(string category, string name, string kind, string description, string text,
        int hours = 24, int? alertAbove = null, Severity severity = Severity.Warning) => new()
    {
        Category = category, Name = name, Provider = "azure", Kind = kind, Description = description, Text = text.Replace("\r", ""),
        TimeRangeHours = hours, AlertWhenRowsAbove = alertAbove, AlertSeverity = severity,
    };

    public static IReadOnlyList<SavedQuery> All { get; } =
    [
        // ---- Inventory (Resource Graph) ---------------------------------------------------------------------------
        Q(Inventory, "Resources by type", Graph,
            "How many of each resource type you have.",
            """
            Resources
            | summarize count() by type
            | order by count_ desc
            """),

        Q(Inventory, "VMs not running", Graph,
            "Virtual machines that are stopped or deallocated. Pinned with an alert above 0, it tells you when one stops.",
            """
            Resources
            | where type =~ 'microsoft.compute/virtualmachines'
            | extend state = tostring(properties.extended.instanceView.powerState.code)
            | where state !~ 'PowerState/running'
            | project name, resourceGroup, location, state
            """, alertAbove: 0),

        Q(Inventory, "Changes in the last day", Graph,
            "Every resource change Azure recorded in the last 24 hours: what changed and how.",
            """
            resourcechanges
            | extend changeTime = todatetime(properties.changeAttributes.timestamp)
            | where changeTime > ago(1d)
            | project changeTime, changeType = tostring(properties.changeType),
                changedBy = tostring(properties.changeAttributes.changedBy), resource = tostring(properties.targetResourceId)
            | order by changeTime desc
            """),

        Q(Inventory, "Public IP addresses", Graph,
            "Every public IP and what it's attached to: the ways in from the internet.",
            """
            Resources
            | where type =~ 'microsoft.network/publicipaddresses'
            | project name, resourceGroup, ip = tostring(properties.ipAddress),
                attachedTo = tostring(split(tostring(properties.ipConfiguration.id), '/providers/')[1])
            """),

        // ---- Security posture (Resource Graph) ---------------------------------------------------------------------
        Q(Security, "Defender for Cloud alerts (7 days)", Graph,
            "Security alerts Microsoft Defender for Cloud raised in the last 7 days (needs Defender plans on the subscription).",
            """
            securityresources
            | where type =~ 'microsoft.security/locations/alerts'
            | extend p = properties
            | where todatetime(p.timeGeneratedUtc) > ago(7d)
            | project generatedAt = todatetime(p.timeGeneratedUtc), severity = tostring(p.severity), alert = tostring(p.alertDisplayName),
                status = tostring(p.status), entity = tostring(p.compromisedEntity), resourceGroup
            | order by generatedAt desc
            """, alertAbove: 0, severity: Severity.Error),

        Q(Security, "High-severity security recommendations", Graph,
            "Defender for Cloud recommendations of high severity that some of your resources fail, and how many fail each.",
            """
            securityresources
            | where type =~ 'microsoft.security/assessments'
            | extend p = properties
            | where tostring(p.status.code) =~ 'Unhealthy' and tostring(p.metadata.severity) =~ 'High'
            | summarize resources = count() by recommendation = tostring(p.displayName)
            | order by resources desc
            """),

        Q(Security, "Admin ports open to the internet", Graph,
            "Network security group rules that allow inbound traffic from anywhere to SSH, RDP, database or WinRM ports (or all ports).",
            """
            Resources
            | where type =~ 'microsoft.network/networksecuritygroups'
            | mv-expand rule = properties.securityRules
            | extend access = tostring(rule.properties.access), direction = tostring(rule.properties.direction),
                source = tostring(rule.properties.sourceAddressPrefix), port = tostring(rule.properties.destinationPortRange)
            | where access =~ 'Allow' and direction =~ 'Inbound' and source in ('*', 'Internet', '0.0.0.0/0')
            | where port in ('*', '22', '3389', '1433', '3306', '5432', '5985', '5986', '6379', '27017')
            | project nsg = name, resourceGroup, rule = tostring(rule.name), port, source
            """, alertAbove: 0, severity: Severity.Error),

        Q(Security, "Storage accounts with risky settings", Graph,
            "Storage accounts that allow anonymous blob access, accept plain HTTP, or allow TLS 1.0/1.1.",
            """
            Resources
            | where type =~ 'microsoft.storage/storageaccounts'
            | extend anonymousBlobs = tobool(properties.allowBlobPublicAccess), httpsOnly = tobool(properties.supportsHttpsTrafficOnly),
                minTls = tostring(properties.minimumTlsVersion), publicNetwork = tostring(properties.publicNetworkAccess)
            | where anonymousBlobs == true or httpsOnly == false or minTls in~ ('TLS1_0', 'TLS1_1')
            | project name, resourceGroup, anonymousBlobs, httpsOnly, minTls, publicNetwork
            """, alertAbove: 0),

        Q(Security, "Key vaults open to all networks or without purge protection", Graph,
            "Key vaults whose firewall allows every network, or that could be purged (deleted for good) by mistake or on purpose.",
            """
            Resources
            | where type =~ 'microsoft.keyvault/vaults'
            | extend purgeProtection = tobool(properties.enablePurgeProtection), networkDefault = tostring(properties.networkAcls.defaultAction),
                rbac = tobool(properties.enableRbacAuthorization)
            | where purgeProtection != true or networkDefault !~ 'Deny'
            | project name, resourceGroup, purgeProtection, networkDefault, rbac
            """),

        Q(Security, "SQL servers reachable from public networks", Graph,
            "Azure SQL servers with public network access on, and their minimum TLS version.",
            """
            Resources
            | where type =~ 'microsoft.sql/servers'
            | extend publicNetwork = tostring(properties.publicNetworkAccess), minTls = tostring(properties.minimalTlsVersion)
            | where publicNetwork =~ 'Enabled'
            | project name, resourceGroup, publicNetwork, minTls
            """),

        Q(Security, "Web apps that allow plain HTTP", Graph,
            "App Service apps without HTTPS Only, so traffic (and cookies) can go unencrypted.",
            """
            Resources
            | where type =~ 'microsoft.web/sites'
            | where tobool(properties.httpsOnly) != true
            | project name, resourceGroup, kind, defaultHostName = tostring(properties.defaultHostName)
            """, alertAbove: 0),

        // ---- Suspicious calls (Application Insights / App Service logs) --------------------------------------------
        Q(Suspicious, "Probing for exploit paths", Logs,
            "Requests for paths attackers scan for (WordPress, .env, .git, phpMyAdmin, path traversal…), grouped by client. Target: an Application Insights resource. Client IPs are masked to 0.0.0.0 unless IP collection is enabled, but country still shows.",
            """
            requests
            | where url has_any ('wp-admin', 'wp-login', 'xmlrpc.php', '/.env', '/.git', 'phpmyadmin', '/etc/passwd', 'cgi-bin', '/actuator', 'server-status', '../', '..%2f')
            | summarize hits = count(), paths = make_set(name, 10), firstSeen = min(timestamp), lastSeen = max(timestamp)
                by client_IP, client_CountryOrRegion
            | order by hits desc
            """),

        Q(Suspicious, "Injection attempts in URLs", Logs,
            "Requests whose (decoded) URL looks like SQL injection, cross-site scripting, Log4Shell or command injection. Target: an Application Insights resource.",
            """
            requests
            | extend decoded = url_decode(url)
            | where decoded matches regex @"(?i)(union\s+(all\s+)?select|'\s*or\s+'?1'?\s*=\s*'?1|<script|javascript:|sleep\(\d|benchmark\(|\$\{jndi:|;\s*(cat|wget|curl|bash)\s)"
            | project timestamp, name, resultCode, client_IP, client_CountryOrRegion, decoded
            | order by timestamp desc
            """, alertAbove: 0),

        Q(Suspicious, "Many 401/403s from one client (brute force?)", Logs,
            "Clients getting lots of 'unauthorised' or 'forbidden' answers in 5-minute windows: password guessing, token stuffing or a broken client. Target: an Application Insights resource.",
            """
            requests
            | where resultCode in ('401', '403')
            | summarize failures = count(), operations = make_set(name, 5) by client_IP, client_CountryOrRegion, bin(timestamp, 5m)
            | where failures > 20
            | order by failures desc
            """, alertAbove: 0),

        Q(Suspicious, "Request floods from one client", Logs,
            "Clients making more than 300 requests in a minute: scrapers, scanners or a runaway script. Target: an Application Insights resource.",
            """
            requests
            | summarize requests = count(), operations = dcount(name) by client_IP, client_CountryOrRegion, bin(timestamp, 1m)
            | where requests > 300
            | order by requests desc
            """),

        Q(Suspicious, "Scanner and script user agents", Logs,
            "Calls from security scanners and scripting tools (sqlmap, nikto, nuclei, curl, python-requests…). Target: a Log Analytics workspace receiving App Service HTTP logs (AppServiceHTTPLogs).",
            """
            AppServiceHTTPLogs
            | where UserAgent has_any ('sqlmap', 'nikto', 'nmap', 'masscan', 'zgrab', 'gobuster', 'dirbuster', 'wpscan', 'nuclei', 'python-requests', 'curl/', 'Go-http-client')
            | summarize hits = count(), paths = make_set(CsUriStem, 10), statuses = make_set(ScStatus, 5) by CIp, UserAgent
            | order by hits desc
            """),

        Q(Suspicious, "Unusual HTTP methods", Logs,
            "Requests using methods most apps never expect (TRACE, PROPFIND, CONNECT…), a common sign of probing. Target: an Application Insights resource.",
            """
            requests
            | extend method = tostring(split(name, ' ')[0])
            | where method !in ('GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'OPTIONS')
            | summarize hits = count(), paths = make_set(name, 10) by method, client_IP, client_CountryOrRegion
            | order by hits desc
            """),

        // ---- Who changed what (Log Analytics) ----------------------------------------------------------------------
        Q(Audit, "Role assignment and policy changes", Logs,
            "Who granted or removed access, or changed policy assignments. Target: a Log Analytics workspace receiving the subscription's Activity log (AzureActivity).",
            """
            AzureActivity
            | where OperationNameValue has_any ('Microsoft.Authorization/roleAssignments/write', 'Microsoft.Authorization/roleAssignments/delete', 'Microsoft.Authorization/policyAssignments/write')
            | where ActivityStatusValue =~ 'Success'
            | project TimeGenerated, Caller, CallerIpAddress, OperationNameValue, ResourceGroup, _ResourceId
            | order by TimeGenerated desc
            """, hours: 168),

        Q(Audit, "Deletions by caller", Logs,
            "Who deleted what, and from which IP address. A burst from one caller is worth a look. Target: a Log Analytics workspace receiving AzureActivity.",
            """
            AzureActivity
            | where OperationNameValue endswith '/delete' and ActivityStatusValue =~ 'Success'
            | summarize deletions = count(), resources = make_set(_ResourceId, 10) by Caller, CallerIpAddress
            | order by deletions desc
            """, hours: 168),

        Q(Audit, "Key Vault secret and key use by caller", Logs,
            "Who read secrets or used keys, how often and from where. Target: a Log Analytics workspace receiving Key Vault diagnostic logs (AzureDiagnostics).",
            """
            AzureDiagnostics
            | where ResourceProvider =~ 'MICROSOFT.KEYVAULT'
            | where OperationName in~ ('SecretGet', 'SecretList', 'KeyDecrypt', 'KeySign', 'KeyUnwrap')
            | extend caller = coalesce(tostring(column_ifexists("identity_claim_upn_s", "")), tostring(column_ifexists("identity_claim_appid_g", "")),
                tostring(column_ifexists("identity_claim_oid_g", "")))
            | summarize calls = count(), vaults = make_set(Resource, 5) by OperationName, caller, CallerIPAddress
            | order by calls desc
            """),

        Q(Audit, "Key Vault access denied", Logs,
            "Requests Key Vault refused: misconfigured apps, or someone trying what they shouldn't. Target: a Log Analytics workspace receiving Key Vault diagnostic logs.",
            """
            AzureDiagnostics
            | where ResourceProvider =~ 'MICROSOFT.KEYVAULT'
            | where toint(column_ifexists("httpStatusCode_d", 0.0)) in (401, 403)
            | extend caller = coalesce(tostring(column_ifexists("identity_claim_upn_s", "")), tostring(column_ifexists("identity_claim_appid_g", "")))
            | project TimeGenerated, Resource, OperationName, CallerIPAddress, caller, ResultSignature
            | order by TimeGenerated desc
            """, alertAbove: 0),

        Q(Audit, "Repeated failed sign-ins", Logs,
            "Accounts with 5 or more failed Entra ID sign-ins from one IP address. Target: a Log Analytics workspace receiving Entra ID sign-in logs (SigninLogs).",
            """
            SigninLogs
            | where ResultType != '0'
            | summarize failures = count(), reasons = make_set(ResultDescription, 3), apps = make_set(AppDisplayName, 5)
                by UserPrincipalName, IPAddress, Location
            | where failures >= 5
            | order by failures desc
            """, alertAbove: 0),

        // ---- Exceptions and failures (Application Insights) --------------------------------------------------------
        Q(Exceptions, "Exceptions by problem", Logs,
            "Exceptions grouped the way Application Insights groups them (problemId), per service, with how many users hit each and when it last happened.",
            """
            exceptions
            | summarize count = count(), users = dcount(user_Id), lastSeen = max(timestamp), sampleOperation = take_any(operation_Id)
                by problemId, type, cloud_RoleName
            | order by count desc
            """),

        Q(Exceptions, "New exceptions (not seen in the 6 days before)", Logs,
            "Problems that appeared in the last 24 hours and weren't seen in the 6 days before: usually the result of a recent change. Uses the 7-day time range.",
            """
            let recent = exceptions
                | where timestamp > ago(1d)
                | summarize count = count(), firstSeen = min(timestamp), sampleOperation = take_any(operation_Id) by problemId, type, outerMessage;
            let before = exceptions
                | where timestamp <= ago(1d)
                | distinct problemId;
            recent
            | join kind=leftanti before on problemId
            | order by count desc
            """, hours: 168, alertAbove: 0),

        Q(Exceptions, "Exceptions by release version", Logs,
            "Which exceptions each version of your app throws: spot regressions after a deployment.",
            """
            exceptions
            | summarize count = count() by application_Version, type, cloud_RoleName
            | order by application_Version desc, count desc
            """, hours: 168),

        Q(Exceptions, "Exception messages and where they're thrown", Logs,
            "The outer and innermost messages and the method that threw, with a sample operation id to trace.",
            """
            exceptions
            | summarize count = count(), lastSeen = max(timestamp), sampleOperation = take_any(operation_Id)
                by problemId, outerMessage, innermostMessage, method
            | order by count desc
            """),

        Q(Exceptions, "Failed requests and the exceptions behind them", Logs,
            "Failing operations with their status codes and the exception types thrown while handling them.",
            """
            requests
            | where success == false
            | join kind=leftouter (exceptions | project operation_Id, exceptionType = type, outerMessage) on operation_Id
            | summarize failures = count(), exceptionTypes = make_set(exceptionType, 5), sampleMessage = take_any(outerMessage)
                by name, resultCode, cloud_RoleName
            | order by failures desc
            """),

        Q(Exceptions, "Failing dependencies", Logs,
            "Calls your app makes (HTTP, SQL, storage, queues…) that fail: often the real cause behind your own errors.",
            """
            dependencies
            | where success == false
            | summarize failures = count(), resultCodes = make_set(resultCode, 5), avgMs = round(avg(duration), 0)
                by type, target, name, cloud_RoleName
            | order by failures desc
            """),

        Q(Exceptions, "Trace one operation end to end", Logs,
            "Everything recorded for one operation, in order: request, dependencies, exceptions and log lines. Paste an operation id (from 'sampleOperation' in the queries above) into the first line.",
            """
            let opId = 'paste-an-operation_Id-here';
            union isfuzzy=true requests, dependencies, exceptions, traces
            | where operation_Id == opId
            | project timestamp, itemType, cloud_RoleName, name, type, resultCode, success, duration, message, outerMessage
            | order by timestamp asc
            """),

        Q(Exceptions, "Error and critical log lines", Logs,
            "Your app's own error and critical log messages, grouped by message, with a sample operation to trace.",
            """
            traces
            | where severityLevel >= 3
            | summarize count = count(), lastSeen = max(timestamp), sampleOperation = take_any(operation_Id)
                by message = substring(message, 0, 200), cloud_RoleName
            | order by count desc
            """),

        // ---- Performance (Application Insights) --------------------------------------------------------------------
        Q(Performance, "Slowest operations (95th percentile)", Logs,
            "Operations by their 95th-percentile duration, with volume and failures.",
            """
            requests
            | summarize requests = count(), p95ms = round(percentile(duration, 95), 0), failures = countif(success == false)
                by name, cloud_RoleName
            | order by p95ms desc
            """),

        Q(Performance, "Failure rate by hour", Logs,
            "Requests and failed-request percentage per hour: when things got worse.",
            """
            requests
            | summarize requests = count(), failed = countif(success == false) by bin(timestamp, 1h)
            | extend failedPercent = round(100.0 * failed / requests, 1)
            | order by timestamp asc
            """),

        Q(Performance, "Failure spike against the week", Logs,
            "Anomaly detection on failed requests: 15-minute buckets against the last 7 days, so there's no fixed threshold to tune. Rows are spikes in the last hour; pinned with an alert above 0, it tells you when failures jump.",
            """
            requests
            | make-series failures = countif(success == false) default = 0 on timestamp from ago(7d) to now() step 15m
            | extend (anomalies, score, baseline) = series_decompose_anomalies(failures, 2.5, -1, 'linefit')
            | mv-expand timestamp to typeof(datetime), failures to typeof(long), anomalies to typeof(int), baseline to typeof(double)
            | where timestamp > ago(1h) and anomalies > 0
            | project timestamp, failures, baseline = round(baseline, 1)
            """, hours: 24 * 7, alertAbove: 0),

        Q(Performance, "Operations failing more than 5%", Logs,
            "Operations where more than 1 in 20 requests failed, worst first.",
            """
            requests
            | summarize total = count(), failed = countif(success == false) by operation_Name, cloud_RoleName
            | extend failureRate = round(100.0 * failed / total, 2)
            | where total >= 20 and failureRate > 5
            | order by failed desc
            """, hours: 1, alertAbove: 0),

        Q(Performance, "Slow dependencies (P95 over 2 s)", Logs,
            "Dependencies whose 95th-percentile duration is over 2 seconds, with volume and failures.",
            """
            dependencies
            | summarize calls = count(), p95 = round(percentile(duration, 95), 0), failed = countif(success == false) by target, type, cloud_RoleName
            | where calls > 10 and p95 > 2000
            | order by p95 desc
            """, hours: 1, alertAbove: 0),

        Q(Performance, "Silent service (no requests)", Logs,
            "A row when no requests at all were recorded in the last 15 minutes: catches outages that produce no errors. Pin it with an alert above 0.",
            """
            requests
            | where timestamp > ago(15m)
            | summarize requests = count()
            | where requests == 0
            """, hours: 1, alertAbove: 0, severity: Severity.Critical),

        Q(Suspicious, "Traffic from a new country", Logs,
            "Countries sending requests in the last day that sent none in the 30 days before. client_IP is 0.0.0.0 unless IP masking is off, so it groups by country.",
            """
            let window = 1d;
            requests
            | where isnotempty(client_CountryOrRegion)
            | summarize firstSeen = min(timestamp), requests = countif(timestamp > ago(window)),
                        clients = dcountif(client_IP, timestamp > ago(window)),
                        users = make_set_if(user_AuthenticatedId, timestamp > ago(window) and isnotempty(user_AuthenticatedId), 10),
                        operations = make_set_if(name, timestamp > ago(window), 10)
                        by client_CountryOrRegion
            | where firstSeen > ago(window)
            | order by requests desc
            """, hours: 24 * 30, alertAbove: 0),

        Q(Suspicious, "Signed-in user from a new country", Logs,
            "Existing users appearing from a country they haven't used in 30 days: possible account takeover. Needs the app to set the authenticated user id.",
            """
            let window = 1d;
            let known = requests
                | where timestamp < ago(window) and isnotempty(user_AuthenticatedId)
                | distinct user_AuthenticatedId;
            requests
            | where isnotempty(user_AuthenticatedId) and isnotempty(client_CountryOrRegion)
            | summarize firstSeen = min(timestamp), requests = countif(timestamp > ago(window)),
                        client_IP = take_anyif(client_IP, timestamp > ago(window)),
                        operation_Id = take_anyif(operation_Id, timestamp > ago(window))
                        by user_AuthenticatedId, client_CountryOrRegion
            | where firstSeen > ago(window)
            | join kind=inner known on user_AuthenticatedId
            | project-away user_AuthenticatedId1
            | order by firstSeen desc
            """, hours: 24 * 30, alertAbove: 0, severity: Severity.Error),

        Q(Suspicious, "Everything from an IP address", Logs,
            "Every request one client IP made, newest first. Paste the IP into the first line. Needs IP masking turned off on the Application Insights resource.",
            """
            let ip = 'paste-an-IP-here';
            requests
            | where client_IP == ip
            | project timestamp, name, url, resultCode, success, duration, user_AuthenticatedId, client_CountryOrRegion, operation_Id
            | order by timestamp desc
            | take 1000
            """, hours: 24 * 7),

        // ---- Service Bus (Application Insights, apps using Azure.Messaging.ServiceBus) ---------------------------------
        Q(ServiceBus, "Failed sends and receives", Logs,
            "Calls to Service Bus that failed, per entity and operation: throttling, quota exceeded (entity full), auth or connection problems.",
            """
            dependencies
            | where type has "Service Bus"
            | extend entity = coalesce(tostring(customDimensions["message_bus.destination"]), tostring(customDimensions["messaging.destination.name"]), target)
            | summarize calls = count(), failed = countif(success == false), resultCodes = make_set_if(resultCode, success == false, 5),
                        operation_Id = take_anyif(operation_Id, success == false) by cloud_RoleName, entity, name
            | where failed > 0
            | order by failed desc
            """, hours: 1, alertAbove: 0),

        Q(ServiceBus, "Message handling failures", Logs,
            "Messages whose handler failed, per service and entity. Each failure counts towards the delivery limit (10 by default); after that the message is dead-lettered.",
            """
            requests
            | where name has "ServiceBus" or name has "ProcessMessage" or name has "ProcessSessionMessage"
            | extend entity = coalesce(tostring(customDimensions["message_bus.destination"]), tostring(customDimensions["messaging.destination.name"]), source)
            | summarize handled = count(), failed = countif(success == false), failureRate = round(100.0 * countif(success == false) / count(), 1),
                        operation_Id = take_anyif(operation_Id, success == false) by cloud_RoleName, entity, name
            | where failed > 0
            | order by failed desc
            """, hours: 1, alertAbove: 0),

        Q(ServiceBus, "Errors that lead to dead letters", Logs,
            "Exceptions while sending or handling messages, by type: lock lost (the handler took longer than the lock), quota exceeded, entity not found, and handler errors.",
            """
            exceptions
            | where type has "ServiceBus" or outerType has "ServiceBus" or outerMessage has_any ("MessageLockLost", "SessionLockLost", "QuotaExceeded", "MessagingEntityNotFound", "dead-letter", "deadletter", "MaxDeliveryCount")
                or operation_Name has "ProcessMessage"
            | summarize occurrences = count(), services = make_set(cloud_RoleName, 5), message = take_any(outerMessage), operation_Id = take_any(operation_Id)
                        by problemId, type
            | order by occurrences desc
            """, hours: 1),

        Q(ServiceBus, "Slow message handlers", Logs,
            "Handlers whose 95th percentile is over 30 seconds. Close to the lock duration (60 s by default) the lock is lost, the message is retried and can end up dead-lettered.",
            """
            requests
            | where name has "ServiceBus" or name has "ProcessMessage" or name has "ProcessSessionMessage"
            | extend entity = coalesce(tostring(customDimensions["message_bus.destination"]), tostring(customDimensions["messaging.destination.name"]), source)
            | summarize handled = count(), p50 = percentile(duration, 50), p95 = percentile(duration, 95), slowest = max(duration) by cloud_RoleName, entity
            | where p95 > 30000
            | order by p95 desc
            """, hours: 1, alertAbove: 0),

        Q(ServiceBus, "Message flow over time", Logs,
            "Messages sent and handled per 15 minutes, with failures, per entity: whether consumers keep up and when failures started.",
            """
            union
                (dependencies | where type has "Service Bus" | extend direction = "sent", entity = coalesce(tostring(customDimensions["message_bus.destination"]), target)),
                (requests | where name has "ServiceBus" or name has "ProcessMessage" | extend direction = "handled", entity = coalesce(tostring(customDimensions["message_bus.destination"]), source))
            | summarize messages = count(), failed = countif(success == false) by bin(timestamp, 15m), direction, entity
            | order by timestamp asc
            """),

        Q(ServiceBus, "Dead letters and errors per namespace", Logs,
            "Dead-lettered messages, throttling and server errors per namespace, in 15-minute buckets. Needs the namespace's metrics (AllMetrics) sent to the Log Analytics workspace you run it against.",
            """
            AzureMetrics
            | where ResourceProvider == "MICROSOFT.SERVICEBUS"
                and MetricName in ("DeadletteredMessages", "ThrottledRequests", "ServerErrors", "UserErrors")
            | summarize value = max(Maximum), total = sum(Total) by bin(TimeGenerated, 15m), Resource, MetricName
            | order by TimeGenerated asc
            """),

        // ---- Azure AI Search (Log Analytics: needs the service's OperationLogs sent to the workspace) ---------------
        Q(Search, "Search query volume and latency", Logs,
            "Azure AI Search queries per 15 minutes with latency and failures, per service. Needs the search service's diagnostic logs in the workspace you run it against.",
            """
            AzureDiagnostics
            | where ResourceProvider == "MICROSOFT.SEARCH" and OperationName == "Query.Search"
            | summarize queries = count(), p50 = percentile(DurationMs, 50), p95 = percentile(DurationMs, 95),
                        failed = countif(toint(resultSignature_d) >= 400) by bin(TimeGenerated, 15m), Resource
            | order by TimeGenerated asc
            """),

        Q(Search, "Search throttling and failed queries", Logs,
            "Search requests that failed: 503 means the service is throttling (it needs more replicas or partitions); 4xx usually means a bad query or filter.",
            """
            AzureDiagnostics
            | where ResourceProvider == "MICROSOFT.SEARCH" and toint(resultSignature_d) >= 400
            | summarize requests = count(), lastSeen = max(TimeGenerated), example = take_any(Query_s)
                        by Resource, status = toint(resultSignature_d), OperationName, IndexName_s
            | order by requests desc
            """, hours: 1, alertAbove: 0),

        Q(Search, "Slowest search queries", Logs,
            "The 50 slowest search queries, with the query text and index, to find what needs tuning.",
            """
            AzureDiagnostics
            | where ResourceProvider == "MICROSOFT.SEARCH" and OperationName == "Query.Search"
            | top 50 by DurationMs desc
            | project TimeGenerated, Resource, IndexName_s, DurationMs, Documents_d, Query_s
            """),

        // ---- Redis and SignalR -----------------------------------------------------------------------------------
        Q(RedisSignalR, "Redis caches and risky settings", Graph,
            "Every Azure Cache for Redis with its tier, version, TLS and network settings.",
            """
            Resources
            | where type =~ 'microsoft.cache/redis'
            | project name, resourceGroup, location,
                sku = strcat(tostring(properties.sku.name), ' ', tostring(properties.sku.family), tostring(properties.sku.capacity)),
                version = tostring(properties.redisVersion), nonTlsPortOpen = tobool(properties.enableNonSslPort),
                minimumTls = tostring(properties.minimumTlsVersion), publicAccess = tostring(properties.publicNetworkAccess)
            | order by name asc
            """),

        Q(RedisSignalR, "SignalR services and their mode", Graph,
            "Every Azure SignalR Service with its tier, units and service mode (Default needs app servers connected; Serverless doesn't).",
            """
            Resources
            | where type =~ 'microsoft.signalrservice/signalr'
            | mv-expand feature = properties.features
            | where tostring(feature.flag) == 'ServiceMode'
            | project name, resourceGroup, location, sku = tostring(sku.name), units = toint(sku.capacity),
                mode = tostring(feature.value), publicAccess = tostring(properties.publicNetworkAccess)
            | order by name asc
            """),

        Q(RedisSignalR, "Redis calls from your apps", Logs,
            "Redis calls recorded as dependencies (Application Insights), by cache and calling service, with failures and p95.",
            """
            dependencies
            | where type =~ 'Redis'
            | summarize calls = count(), failed = countif(success == false), p95ms = round(percentile(duration, 95), 1)
                by target, cloud_RoleName
            | order by failed desc, calls desc
            """),

        Q(RedisSignalR, "Redis errors in your apps", Logs,
            "Exceptions from Redis clients (timeouts, connection failures, NOAUTH, OOM…), by type and service, with a sample message.",
            """
            exceptions
            | where type has 'Redis' or outerMessage has 'Redis' or innermostMessage has_any ('NOAUTH', 'WRONGPASS', 'OOM command', 'CLUSTERDOWN')
            | summarize occurrences = count(), lastSeen = max(timestamp), sampleMessage = take_any(innermostMessage)
                by type, cloud_RoleName
            | order by occurrences desc
            """, alertAbove: 0),

        Q(RedisSignalR, "SignalR negotiate failures", Logs,
            "Every SignalR client starts with POST …/negotiate. Failures by hub and status: 401/403 token refused, 404 wrong URL, 429/503 out of capacity.",
            """
            requests
            | where url has '/negotiate'
            | extend hub = extract(@'/([^/?]+)/negotiate', 1, url)
            | summarize requests = count(), failed = countif(success == false), p95ms = round(percentile(duration, 95), 0),
                failureCodes = make_set_if(resultCode, success == false)
                by cloud_RoleName, hub
            | order by failed desc
            """),

        Q(RedisSignalR, "SignalR Service connectivity logs", Logs,
            "Azure SignalR Service resource logs (connections, messages, errors). Needs a diagnostic setting sending the service's logs to this workspace.",
            """
            AzureDiagnostics
            | where ResourceProvider == 'MICROSOFT.SIGNALRSERVICE'
            | project TimeGenerated, Resource, Category, OperationName, level = column_ifexists('Level', ''),
                message = column_ifexists('message_s', column_ifexists('Message', ''))
            | order by TimeGenerated desc
            """),
    ];

    public static IEnumerable<SavedQuery> For(IReadOnlyList<QueryKind> kinds) =>
        All.Where(e => kinds.Any(k => k.Provider == e.Provider && k.Kind == e.Kind));

    /// <summary>A fresh copy (with its own id) to put in the library.</summary>
    public static SavedQuery Copy(SavedQuery e) => new()
    {
        Category = e.Category, Name = e.Name, Description = e.Description, Provider = e.Provider, Kind = e.Kind, Text = e.Text,
        TimeRangeHours = e.TimeRangeHours, AlertWhenRowsAbove = e.AlertWhenRowsAbove, AlertSeverity = e.AlertSeverity,
    };
}
