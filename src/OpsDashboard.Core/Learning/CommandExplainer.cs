using System.Text;

namespace OpsDashboard.Core.Learning;

/// <summary>
/// Explains the CLI commands the app shows (<c>az</c>, <c>aws</c>, <c>gcloud</c>, <c>kubectl</c>, <c>kubelogin</c>, <c>helm</c>, <c>redis-cli</c>) piece by piece,
/// including the KQL they run and any <c>$( … )</c> or <c>&amp;&amp;</c> parts. Rule-based and offline.
/// </summary>
public static class CommandExplainer
{
    private const string AzDocs = "https://learn.microsoft.com/cli/azure/";
    private const string KubectlDocs = "https://kubernetes.io/docs/reference/kubectl/generated/";

    public static CommandExplanation Explain(string command)
    {
        var tokens = Tokenize(command.Trim());
        var chain = Split(tokens, "&&");
        if (chain.Count > 1)
        {
            return new CommandExplanation(
                $"Runs {chain.Count} commands in turn; each runs only if the one before it succeeded (that's what && means).", [])
            {
                Nested = chain.Select(c => (Join(c), ExplainTokens(c))).ToList(),
            };
        }
        return ExplainTokens(tokens);
    }

    private static CommandExplanation ExplainTokens(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
            return new CommandExplanation("Nothing to explain.", []);
        return tokens[0].ToLowerInvariant() switch
        {
            "az" => Az(tokens),
            "kubectl" => Kubectl(tokens),
            "kubelogin" => Kubelogin(tokens),
            "helm" => Helm(tokens),
            "aws" => CloudCliExplainer.Aws(tokens),
            "gcloud" => CloudCliExplainer.Gcloud(tokens),
            "redis-cli" => RedisCli(tokens),
            _ => new CommandExplanation($"Runs {tokens[0]}.", tokens.Skip(1).Select(t => new CommandPart(t, "argument")).ToList()),
        };
    }

    // ---- az ----------------------------------------------------------------------------------------------------------

    private sealed record AzCommand(string Summary, string Doc, params string[] Notes);

    private static readonly Dictionary<string, AzCommand> AzCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["graph query"] = new("Runs a KQL query against Azure Resource Graph: an index of all your Azure resources that answers in seconds, across subscriptions.",
            "graph#az-graph-query", "Needs the Resource Graph extension once: az extension add --name resource-graph",
            "Returns at most 1000 rows per call (--first); larger results come in pages."),
        ["account show"] = new("Shows the subscription the Azure CLI is using (or the one given by --subscription) and who is signed in.", "account#az-account-show"),
        ["account list"] = new("Lists the subscriptions your sign-in can see.", "account#az-account-list"),
        ["login"] = new("Signs the Azure CLI in with your account (opens a browser). This app reads Azure with that same sign-in.", "reference-index#az-login"),
        ["version"] = new("Prints the Azure CLI's version, which also proves it's installed.", "reference-index#az-version"),
        ["group show"] = new("Shows one resource group (an error means it doesn't exist or you can't see it).", "group#az-group-show"),
        ["aks get-credentials"] = new("Adds a kubectl context for the AKS cluster to your kubeconfig (~/.kube/config). For Entra-enabled clusters it holds no secret.",
            "aks#az-aks-get-credentials", "Needs the Azure Kubernetes Service Cluster User Role on the cluster."),
        ["vm list-usage"] = new("Lists the compute quotas (vCPUs by VM family, VMs, disks) in a region, and how much of each is used.", "vm#az-vm-list-usage"),
        ["network list-usages"] = new("Lists the network quotas (public IPs, virtual networks, load balancers…) in a region, and how much of each is used.", "network#az-network-list-usages"),
        ["servicebus queue list"] = new("Lists a Service Bus namespace's queues with their settings and message counts. No messages are read.", "servicebus/queue#az-servicebus-queue-list"),
        ["aks show"] = new("Shows an AKS cluster's settings.", "aks#az-aks-show"),
        ["role assignment list"] = new("Lists role assignments: who has which role, on what.", "role/assignment#az-role-assignment-list"),
        ["ad signed-in-user show"] = new("Shows the Entra ID user you're signed in as.", "ad/signed-in-user#az-ad-signed-in-user-show"),
        ["monitor log-analytics query"] = new("Runs a KQL query against a Log Analytics workspace.", "monitor/log-analytics#az-monitor-log-analytics-query",
            "The workspace is identified by its customer id (a GUID), not its name."),
        ["monitor log-analytics workspace show"] = new("Shows a Log Analytics workspace's details.", "monitor/log-analytics/workspace#az-monitor-log-analytics-workspace-show"),
        ["monitor app-insights query"] = new("Runs a KQL query against an Application Insights resource.", "monitor/app-insights#az-monitor-app-insights-query",
            "Needs the Application Insights extension once: az extension add --name application-insights"),
        ["rest"] = new("Calls an Azure REST API directly, using your sign-in.", "reference-index#az-rest"),
        ["redis show"] = new("Shows an Azure Cache for Redis: tier, version, ports, TLS, network access and settings such as the eviction policy.", "redis#az-redis-show",
            "Access keys aren't included; reading them needs more than Reader."),
        ["redis list"] = new("Lists the Azure Cache for Redis instances in a subscription or resource group.", "redis#az-redis-list"),
        ["redisenterprise show"] = new("Shows an Azure Managed Redis (or Redis Enterprise) cluster and its databases.", "redisenterprise#az-redisenterprise-show",
            "Needs the redisenterprise extension once: az extension add --name redisenterprise"),
        ["storage container list"] = new("Lists a storage account's containers.", "storage/container#az-storage-container-list",
            "--auth-mode login uses your own sign-in, which needs Storage Blob Data Reader. Without it the CLI looks for the account's key."),
        ["storage blob list"] = new("Lists the files (blobs) in a container, with their size and when they changed. No contents are read.", "storage/blob#az-storage-blob-list",
            "--auth-mode login uses your own sign-in, which needs Storage Blob Data Reader. Without it the CLI looks for the account's key."),
        ["search service show"] = new("Shows an Azure AI Search service: tier, replicas, partitions, network access and whether it accepts Entra sign-in.", "search/service#az-search-service-show"),
        ["signalr show"] = new("Shows an Azure SignalR Service: tier, units, service mode, network access and upstream settings.", "signalr#az-signalr-show"),
        ["signalr list"] = new("Lists the Azure SignalR Services in a subscription or resource group.", "signalr#az-signalr-list"),
        ["monitor metrics list"] = new("Reads a resource's Azure Monitor metrics (numbers sampled every minute or so) over a time range.", "monitor/metrics#az-monitor-metrics-list",
            "Use az monitor metrics list-definitions --resource <id> to see every metric a resource has."),
    };

    private static readonly Dictionary<string, string> AzFlags = new(StringComparer.Ordinal)
    {
        ["--subscription"] = "which subscription to use (name or id) instead of the CLI's current one",
        ["-s"] = "which subscription to use",
        ["--subscriptions"] = "the subscriptions to search (space-separated ids)",
        ["-g"] = "the resource group", ["--resource-group"] = "the resource group",
        ["-n"] = "the resource's name", ["--name"] = "the resource's name",
        ["-q"] = "the KQL query to run (explained below)", ["--graph-query"] = "the KQL query to run (explained below)",
        ["--analytics-query"] = "the KQL query to run (explained below)",
        ["--first"] = "return at most this many rows (1000 is the maximum per call)",
        ["--skip-token"] = "continue from where the previous page of results stopped",
        ["-o"] = "output format", ["--output"] = "output format",
        ["--query"] = "a JMESPath expression that picks fields out of the JSON result",
        ["--all"] = "include everything, not just the default set",
        ["--assignee"] = "whose role assignments: a user, group or service principal",
        ["--ids"] = "the full Azure resource id (instead of name + resource group)",
        ["-w"] = "the workspace's customer id (GUID)", ["--workspace"] = "the workspace's customer id (GUID)",
        ["--timespan"] = "the time range, as an ISO 8601 duration",
        ["--offset"] = "how far back to look, e.g. 24h or 7d",
        ["--location"] = "the Azure region, e.g. uksouth", ["--namespace-name"] = "the Service Bus namespace's name",
        ["--tenant"] = "which Entra ID tenant to sign in to", ["-t"] = "which Entra ID tenant to sign in to",
        ["--scope"] = "what the sign-in token is for (here Azure Resource Manager, so MFA is asked for it)",
        ["--method"] = "the HTTP method", ["--url"] = "the API address", ["--body"] = "the request body (JSON)",
        ["--cluster-name"] = "the Managed Redis cluster's name",
        ["--resource"] = "for az monitor, the full Azure resource id to read; for az rest, the service to get a sign-in token for (499b84ac-… is Azure DevOps, https://search.azure.com is AI Search)",
        ["--metric"] = "which metrics (space-separated names)", ["--metrics"] = "which metrics (space-separated names)",
        ["--interval"] = "the time grain: one value per this period (ISO 8601, e.g. PT5M = 5 minutes)",
        ["--aggregation"] = "how values in each grain are combined: Average, Maximum, Total…",
        ["--account-name"] = "the storage account's name", ["--container-name"] = "the container's name",
        ["--prefix"] = "only names that start with this (a folder)", ["--auth-mode"] = "login: use your own sign-in instead of the account's key",
        ["--filter"] = "split or filter by a dimension, e.g. ConnectionCloseCategory eq '*'",
    };

    private static readonly HashSet<string> AzSwitches = ["--all", "--only-show-errors", "--debug", "--verbose", "--overwrite-existing", "--admin"];

    private static CommandExplanation Az(IReadOnlyList<string> tokens)
    {
        var words = tokens.Skip(1).TakeWhile(t => !t.StartsWith('-')).ToList();
        AzCommand? command = null;
        var used = 0;
        for (var n = words.Count; n > 0 && command is null; n--)
        {
            if (AzCommands.TryGetValue(string.Join(' ', words.Take(n)), out var found))
            {
                command = found;
                used = n;
            }
        }

        var parts = new List<CommandPart>
        {
            new("az " + string.Join(' ', words.Take(Math.Max(used, words.Count))),
                command?.Summary ?? "an Azure CLI command (see its --help for details)"),
        };

        var nested = new List<(string, CommandExplanation)>();
        KqlExplanation? query = null;
        var notes = new List<string>(command?.Notes ?? []);

        foreach (var (flag, value) in Flags(tokens.Skip(1 + words.Count).ToList(), AzSwitches))
        {
            var meaning = AzFlags.GetValueOrDefault(flag, "an option for this command");
            if (flag is "-q" or "--graph-query" or "--analytics-query" && value is not null)
                query = KqlExplainer.Explain(value);
            else if (flag is "-o" or "--output" && value is not null)
                meaning = $"output format: {OutputFormat(value)}";
            else if (flag == "--query" && value is not null)
                meaning = $"a JMESPath expression that picks fields out of the JSON result: {JmesPath(value)}";
            else if (flag == "--timespan" && value is not null)
                meaning = $"the time range: {Duration(value)} (ISO 8601: P = period, T = time part, H hours, D days)";
            else if (flag == "--assignee" && value?.StartsWith("$(", StringComparison.Ordinal) == true)
                meaning = "whose role assignments: yours (the id comes from the command inside $( … ))";

            if (value?.StartsWith("$(", StringComparison.Ordinal) == true)
            {
                var inner = value[2..^1];
                nested.Add((inner, Explain(inner)));
                meaning += "; the value comes from running the command inside $( … ) first";
            }
            parts.Add(new CommandPart(value is null ? flag : $"{flag} {Shorten(value)}", meaning));
        }

        return new CommandExplanation(command?.Summary ?? "Runs an Azure CLI command.", parts)
        {
            Notes = notes,
            Links = command is null ? [] : [new DocLink($"az {string.Join(' ', words.Take(used))}", AzDocs + command.Doc)],
            Query = query,
            Nested = nested,
        };
    }

    private static string OutputFormat(string format) => format.ToLowerInvariant() switch
    {
        "table" => "table, easy to read",
        "tsv" => "tsv, plain values with no quotes, ideal for using in another command",
        "json" => "json, the full detail (the default)",
        "jsonc" => "coloured JSON",
        "yaml" => "YAML",
        _ => format,
    };

    private static string JmesPath(string expression) => expression switch
    {
        _ when expression.StartsWith("[].{", StringComparison.Ordinal) => $"for every item, keep only {expression[4..].TrimEnd('}')}",
        _ when expression.StartsWith("length(", StringComparison.Ordinal) => "count the items",
        _ when !expression.Contains('[') && !expression.Contains('{') => $"just the \"{expression}\" field",
        _ => expression,
    };

    private static string Duration(string iso) =>
        System.Text.RegularExpressions.Regex.Match(iso, @"^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m
            ? string.Join(" ", new[] { (m.Groups[1].Value, "day"), (m.Groups[2].Value, "hour"), (m.Groups[3].Value, "minute") }
                .Where(x => x.Item1.Length > 0).Select(x => $"{x.Item1} {x.Item2}{(x.Item1 == "1" ? "" : "s")}")) + $" ({iso})"
            : iso;

    // ---- kubectl -----------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, (string Summary, string Doc)> KubectlVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["get"] = ("Lists objects of a kind, one line each.", "kubectl_get"),
        ["describe"] = ("Shows an object in detail, with its recent events at the bottom: usually the quickest way to see why something's wrong.", "kubectl_describe"),
        ["logs"] = ("Prints a container's log output.", "kubectl_logs"),
        ["rollout status"] = ("Reports (and waits for) a workload's rollout progress.", "kubectl_rollout/kubectl_rollout_status"),
        ["rollout history"] = ("Lists a workload's previous revisions, so you can see what changed and roll back.", "kubectl_rollout/kubectl_rollout_history"),
        ["auth can-i"] = ("Asks the API server whether you're allowed to do something; with --list, everything you're allowed to do.", "kubectl_auth/kubectl_auth_can-i"),
        ["config get-contexts"] = ("Lists the clusters (contexts) in your kubeconfig.", "kubectl_config/kubectl_config_get-contexts"),
        ["config view"] = ("Prints your kubeconfig (secrets are redacted).", "kubectl_config/kubectl_config_view"),
        ["cluster-info"] = ("Shows the cluster's API server address: a quick \"can I reach it?\" check.", "kubectl_cluster-info"),
        ["top"] = ("Shows current CPU and memory use (needs metrics-server).", "kubectl_top"),
    };

    private static readonly Dictionary<string, string> KubectlFlags = new(StringComparer.Ordinal)
    {
        ["--context"] = "which cluster to talk to (a context in your kubeconfig)",
        ["-n"] = "the namespace", ["--namespace"] = "the namespace",
        ["-A"] = "all namespaces", ["--all-namespaces"] = "all namespaces",
        ["-c"] = "which container in the pod", ["--container"] = "which container in the pod",
        ["--previous"] = "the previous run of the container, i.e. the one that crashed (the current run often has nothing useful yet)",
        ["-p"] = "the previous run of the container",
        ["--tail"] = "only the last N lines",
        ["-f"] = "keep following new lines until you press Ctrl+C", ["--follow"] = "keep following new lines",
        ["-o"] = "output format", ["--output"] = "output format",
        ["--field-selector"] = "only objects whose fields match, e.g. status.phase==Failed",
        ["-l"] = "only objects with these labels", ["--selector"] = "only objects with these labels",
        ["--sort-by"] = "sort by a field (a JSONPath), e.g. .lastTimestamp for newest last",
        ["--minify"] = "only the current (or given) context",
        ["--list"] = "list everything you're allowed to do",
        ["--all-containers"] = "every container in the pod",
        ["--prefix"] = "start each line with the pod and container it came from",
        ["--max-log-requests"] = "how many log streams kubectl may open at once",
        ["-w"] = "keep watching for changes", ["--watch"] = "keep watching for changes",
    };

    private static readonly HashSet<string> KubectlSwitches =
        ["-A", "--all-namespaces", "--previous", "-p", "-f", "--follow", "--minify", "--list", "--all-containers", "--prefix", "-w", "--watch"];

    private static readonly Dictionary<string, string> KubernetesKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pod"] = "pod: one running instance of your containers", ["pods"] = "pods: running instances of your containers",
        ["deployment"] = "deployment: keeps a set of identical pods running and rolls out new versions",
        ["statefulset"] = "stateful set: pods with stable names and storage", ["daemonset"] = "daemon set: one pod per node",
        ["cronjob"] = "cron job: runs a job on a schedule", ["job"] = "job: runs pods to completion",
        ["node"] = "node: a machine in the cluster", ["nodes"] = "nodes: the machines in the cluster",
        ["hpa"] = "horizontal pod autoscaler: adds and removes pods with load",
        ["events"] = "events: what Kubernetes did and why, kept for about an hour",
        ["ingress"] = "ingress: routes HTTP traffic from outside to services", ["httproute"] = "HTTPRoute: Gateway API routing",
        ["service"] = "service: a stable address in front of pods", ["svc"] = "service: a stable address in front of pods",
        ["endpointslices"] = "endpoint slices: which pod addresses a service sends traffic to",
        ["secrets"] = "secrets (the default table output shows names only, not contents)",
        ["namespaces"] = "namespaces: the cluster's folders",
        ["deployments"] = "deployments", ["statefulsets"] = "stateful sets", ["daemonsets"] = "daemon sets", ["cronjobs"] = "cron jobs",
        ["jobs"] = "jobs", ["services"] = "services", ["ingresses"] = "ingresses", ["httproutes"] = "Gateway API HTTPRoutes",
    };

    private static CommandExplanation Kubectl(IReadOnlyList<string> tokens)
    {
        var args = tokens.Skip(1).ToList();
        var positional = new List<string>();
        var flags = new List<(string, string?)>();
        for (var i = 0; i < args.Count; i++)
        {
            var t = args[i];
            if (!t.StartsWith('-'))
            {
                positional.Add(t);
                continue;
            }
            var (flag, inline) = t.Contains('=') ? (t[..t.IndexOf('=')], t[(t.IndexOf('=') + 1)..]) : (t, null);
            if (inline is null && !KubectlSwitches.Contains(flag) && i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                inline = args[++i];
            flags.Add((flag, inline));
        }

        var verbKey = positional.Count > 1 && KubectlVerbs.ContainsKey($"{positional[0]} {positional[1]}") ? $"{positional[0]} {positional[1]}" : positional.FirstOrDefault() ?? "";
        var verb = KubectlVerbs.GetValueOrDefault(verbKey);
        var parts = new List<CommandPart> { new($"kubectl {verbKey}", verb.Summary ?? "a kubectl command (see kubectl help)") };

        foreach (var arg in positional.Skip(verbKey.Split(' ').Length))
            parts.Add(new CommandPart(arg, Target(arg)));

        foreach (var (flag, value) in flags)
        {
            var meaning = KubectlFlags.GetValueOrDefault(flag, "an option for this command");
            if (flag is "-o" or "--output" && value is not null)
                meaning = value switch { "wide" => "output format: wide, with extra columns (node, IP…)", "yaml" => "output format: the full object as YAML", "json" => "output format: the full object as JSON", "tsv" => "tab-separated values", _ => $"output format: {value}" };
            parts.Add(new CommandPart(value is null ? flag : $"{flag} {value}", meaning));
        }

        var notes = new List<string>();
        if (!flags.Any(f => f.Item1 == "--context"))
            notes.Add("Without --context, kubectl uses your current context (kubectl config current-context).");
        return new CommandExplanation(verb.Summary ?? "Runs a kubectl command.", parts)
        {
            Notes = notes,
            Links = verb.Doc is null ? [] : [new DocLink($"kubectl {verbKey}", $"{KubectlDocs}{verb.Doc}/")],
        };
    }

    /// <summary>"pod/web-1", "deployment/web", "pods", "web-1"…</summary>
    private static string Target(string arg)
    {
        if (arg.Contains('/'))
        {
            var kind = arg[..arg.IndexOf('/')];
            return $"the {KubernetesKinds.GetValueOrDefault(kind, kind).Split(':')[0]} named {arg[(arg.IndexOf('/') + 1)..]}";
        }
        var kinds = arg.Split(',');
        return kinds.All(KubernetesKinds.ContainsKey)
            ? "what to list: " + string.Join("; ", kinds.Select(k => KubernetesKinds[k]))
            : $"the name (or kind) \"{arg}\"";
    }

    // ---- kubelogin / helm --------------------------------------------------------------------------------------------

    private static CommandExplanation Kubelogin(IReadOnlyList<string> tokens) =>
        new("Changes your kubeconfig so kubectl gets cluster tokens from your Azure CLI sign-in (no separate login prompt).",
            [new CommandPart(Join(tokens), "kubelogin convert-kubeconfig -l azurecli: use the Azure CLI's token for Entra-enabled AKS clusters")])
        {
            Notes = ["kubelogin is a separate install: az aks install-cli installs both kubectl and kubelogin."],
            Links = [new DocLink("kubelogin", "https://azure.github.io/kubelogin/")],
        };

    private static CommandExplanation Helm(IReadOnlyList<string> tokens) =>
        new($"Runs Helm (the Kubernetes package manager): {string.Join(' ', tokens.Skip(1))}.",
            tokens.Skip(1).Select(t => new CommandPart(t, t switch
            {
                "list" or "ls" => "list releases",
                "history" => "a release's revisions",
                "-A" or "--all-namespaces" => "in all namespaces",
                "--kube-context" => "which cluster (kubeconfig context) to use",
                _ when tokens.SkipWhile(x => x != "--kube-context").Skip(1).FirstOrDefault() == t => "the context name",
                _ => "argument",
            })).ToList())
        {
            Links = [new DocLink("helm", "https://helm.sh/docs/helm/")],
        };

    // ---- redis-cli ---------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, string> RedisCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INFO"] = "server facts: version, memory, clients, hits and misses, replication, keys per database",
        ["SLOWLOG"] = "the slow-command log (GET n: the latest n entries, with how long each took in microseconds)",
        ["CLIENT"] = "connected clients (LIST: one line per connection, with its address, name, age and last command)",
        ["LATENCY"] = "latency spikes Redis noticed (LATEST: the latest and worst per event)",
        ["PUBSUB"] = "pub/sub channels (CHANNELS: names; NUMSUB: subscribers per channel). A SignalR Redis backplane shows here",
        ["PING"] = "checks the connection: Redis answers PONG",
        ["DBSIZE"] = "how many keys the database holds",
        ["MEMORY"] = "memory use (USAGE key: bytes used by one key)",
        ["CONFIG"] = "server settings (GET name: read one; managed services often block this)",
    };

    private static CommandExplanation RedisCli(IReadOnlyList<string> tokens)
    {
        var parts = new List<CommandPart> { new("redis-cli", "the Redis command-line client") };
        var i = 1;
        while (i < tokens.Count && tokens[i].StartsWith('-'))
        {
            var flag = tokens[i];
            var (meaning, takesValue) = flag switch
            {
                "-h" => ("the Redis host", true),
                "-p" => ("the port (Azure Cache for Redis: 6380 with TLS; Azure Managed Redis: 10000)", true),
                "--tls" => ("connect with TLS (encrypted)", false),
                "--user" => ("the ACL user to sign in as (\"default\" unless ACLs are used)", true),
                "--askpass" => ("ask for the password at a prompt, so it isn't saved in your shell history", false),
                "-a" => ("the password on the command line: avoid, it ends up in your shell history", true),
                "--scan" => ("list keys with SCAN, a batch at a time, without blocking the server (unlike KEYS)", false),
                "--count" => ("how many keys SCAN looks at per batch", true),
                "--pattern" => ("only keys matching this glob, e.g. session:*", true),
                "--bigkeys" => ("sample keys to find the biggest of each type", false),
                "--latency" => ("measure round-trip time continuously", false),
                _ => ("an option", false),
            };
            parts.Add(new CommandPart(takesValue && i + 1 < tokens.Count ? $"{flag} {tokens[i + 1]}" : flag, meaning));
            i += takesValue ? 2 : 1;
        }

        var rest = tokens.Skip(i).ToList();
        if (rest.Count > 0)
        {
            var pipe = rest.IndexOf("|");
            var command = pipe < 0 ? rest : rest.Take(pipe).ToList();
            if (command.Count > 0)
                parts.Add(new CommandPart(string.Join(' ', command), RedisCommands.GetValueOrDefault(command[0], "a Redis command")));
            if (pipe >= 0)
                parts.Add(new CommandPart(string.Join(' ', rest.Skip(pipe)), "passes the output to another program (e.g. head -1000 keeps the first 1000 lines)"));
        }

        return new CommandExplanation("Connects to a Redis server and runs one command (or a built-in tool such as --scan).", parts)
        {
            Notes = ["The commands this app shows only read: none of them change data or settings."],
            Links = [new DocLink("redis-cli", "https://redis.io/docs/latest/develop/tools/cli/")],
        };
    }

    // ---- Tokenising --------------------------------------------------------------------------------------------------

    /// <summary>(flag, value) pairs; a flag takes the next token as its value unless it's a known switch.</summary>
    private static IEnumerable<(string Flag, string? Value)> Flags(List<string> tokens, HashSet<string> switches)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!t.StartsWith('-'))
                continue;
            if (t.Contains('=') && t.StartsWith("--", StringComparison.Ordinal))
            {
                yield return (t[..t.IndexOf('=')], t[(t.IndexOf('=') + 1)..]);
                continue;
            }
            var values = new List<string>();
            while (!switches.Contains(t) && i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-'))
                values.Add(tokens[++i]);
            yield return (t, values.Count == 0 ? null : string.Join(' ', values));
        }
    }

    /// <summary>Splits a command line like a shell: quotes group words, <c>$( … )</c> stays one token.</summary>
    internal static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }
            inToken = true;
            if (c == '$' && i + 1 < line.Length && line[i + 1] == '(')
            {
                var end = ClosingParen(line, i + 1);
                current.Append(line, i, end - i + 1);
                i = end;
            }
            else if (c == '"')
            {
                for (i++; i < line.Length && line[i] != '"'; i++)
                {
                    if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\')
                        current.Append(line[++i]);
                    else if (line[i] == '$' && i + 1 < line.Length && line[i + 1] == '(')
                    {
                        var end = ClosingParen(line, i + 1);
                        current.Append(line, i, end - i + 1);
                        i = end;
                    }
                    else
                        current.Append(line[i]);
                }
            }
            else if (c == '\'')
            {
                for (i++; i < line.Length && line[i] != '\''; i++)
                    current.Append(line[i]);
            }
            else
            {
                current.Append(c);
            }
        }
        if (inToken)
            tokens.Add(current.ToString());
        return tokens;
    }

    private static int ClosingParen(string text, int open)
    {
        var depth = 0;
        char? quote = null;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is { } q) { if (c == q) quote = null; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
        }
        return text.Length - 1;
    }

    private static List<List<string>> Split(IReadOnlyList<string> tokens, string separator)
    {
        var parts = new List<List<string>> { new() };
        foreach (var t in tokens)
        {
            if (t == separator)
                parts.Add([]);
            else
                parts[^1].Add(t);
        }
        return parts.Where(p => p.Count > 0).ToList();
    }

    private static string Join(IEnumerable<string> tokens) => string.Join(' ', tokens.Select(t => t.Contains(' ') && !t.StartsWith("$(", StringComparison.Ordinal) ? $"\"{t}\"" : t));

    private static string Shorten(string text) => text.Length <= 70 ? text : text[..69] + "…";
}
