namespace OpsDashboard.Core.Learning;

/// <summary>Explains the AWS (<c>aws</c>) and Google Cloud (<c>gcloud</c>) CLI commands, for <see cref="CommandExplainer"/>. Offline rules only.</summary>
internal static class CloudCliExplainer
{
    private sealed record Command(string Summary, params string[] Notes);

    private sealed record Cli(
        string Name, string Kind, Func<string, string> DocUrl, IReadOnlyDictionary<string, Command> Commands,
        IReadOnlyDictionary<string, string> Flags, HashSet<string> Switches);

    private static readonly Cli AwsCli = new("aws", "an AWS CLI command",
        words => $"https://docs.aws.amazon.com/cli/latest/reference/{words.Replace(' ', '/')}.html",
        new Dictionary<string, Command>(StringComparer.OrdinalIgnoreCase)
        {
            ["sso login"] = new("Signs the AWS CLI in through IAM Identity Center (opens a browser). The sign-in lasts some hours, then you run it again."),
            ["configure sso"] = new("Asks a few questions and saves an IAM Identity Center (SSO) profile: which account and role to use. No access keys are stored."),
            ["configure list-profiles"] = new("Lists the names of the profiles in your AWS config."),
            ["sts get-caller-identity"] = new("Shows which AWS account and role your sign-in is using. It works whatever permissions you have, so an error means the sign-in itself is the problem."),
            ["eks list-clusters"] = new("Lists the names of the EKS clusters in one region."),
            ["eks describe-cluster"] = new("Shows an EKS cluster's settings: version, API address, network access and how it authenticates people."),
            ["eks update-kubeconfig"] = new("Adds a kubectl context for the EKS cluster to your kubeconfig (~/.kube/config). It holds no secret: kubectl runs the aws CLI for a short-lived token each time.",
                "Needs the eks:DescribeCluster permission. Access inside the cluster is granted separately, by an access entry."),
            ["eks list-access-entries"] = new("Lists the AWS roles and users that are let in to an EKS cluster.",
                "Clusters that only use the older aws-auth config map don't have access entries."),
            ["eks list-associated-access-policies"] = new("Lists what one role or user may do inside an EKS cluster, e.g. AmazonEKSViewPolicy (read-only)."),
        },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--profile"] = "which profile in your AWS config to use (it decides the account and role)",
            ["--region"] = "the AWS region, e.g. eu-west-2",
            ["--name"] = "the cluster's name", ["--cluster-name"] = "the cluster's name",
            ["--alias"] = "what to call the context, instead of the cluster's ARN",
            ["--role-arn"] = "the role to use when getting cluster tokens",
            ["--principal-arn"] = "the role or user to look up",
            ["--output"] = "output format", ["--query"] = "a JMESPath expression that picks fields out of the JSON result",
            ["--no-cli-pager"] = "print everything at once instead of a page at a time",
        },
        ["--no-cli-pager", "--debug", "--no-browser", "--use-device-code", "--dry-run", "--verbose", "--version"]);

    private static readonly Cli GcloudCli = new("gcloud", "a Google Cloud CLI command",
        words => $"https://cloud.google.com/sdk/gcloud/reference/{words.Replace(' ', '/')}",
        new Dictionary<string, Command>(StringComparer.OrdinalIgnoreCase)
        {
            ["auth login"] = new("Signs the gcloud CLI in with your Google account (opens a browser)."),
            ["auth application-default login"] = new("Signs in for apps and libraries that use Google Cloud's default credentials. This is separate from gcloud's own sign-in."),
            ["auth list"] = new("Lists the accounts gcloud is signed in with; the active one has a star."),
            ["config list"] = new("Shows gcloud's current settings: the active account, project and region."),
            ["projects list"] = new("Lists the Google Cloud projects your sign-in can see."),
            ["projects describe"] = new("Shows one project (an error means it doesn't exist or you can't see it)."),
            ["components install"] = new("Installs an extra part of the gcloud CLI.",
                "If gcloud came from a package manager (apt, yum…), install the matching package there instead."),
            ["container clusters list"] = new("Lists the GKE clusters in a project."),
            ["container clusters describe"] = new("Shows a GKE cluster's settings: version, API address, network access and node pools."),
            ["container clusters get-credentials"] = new("Adds a kubectl context for the GKE cluster to your kubeconfig (~/.kube/config). kubectl then gets short-lived tokens from gcloud.",
                "kubectl also needs the gke-gcloud-auth-plugin: gcloud components install gke-gcloud-auth-plugin"),
        },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--project"] = "which Google Cloud project to use, instead of gcloud's current one",
            ["--region"] = "the region, for a regional cluster, e.g. europe-west2",
            ["--zone"] = "the zone, for a zonal cluster, e.g. europe-west2-a",
            ["--location"] = "the cluster's region or zone",
            ["--account"] = "which signed-in Google account to use",
            ["--internal-ip"] = "use the cluster's private address (only reachable from its network)",
            ["--dns-endpoint"] = "use the cluster's DNS address, which can work from outside its network",
            ["--filter"] = "only results that match this expression",
            ["--format"] = "output format, e.g. json, yaml or table(...)",
            ["--limit"] = "return at most this many results",
        },
        ["--internal-ip", "--dns-endpoint", "--quiet", "-q", "--no-launch-browser", "--version"]);

    public static CommandExplanation Aws(IReadOnlyList<string> tokens) => Explain(AwsCli, tokens);

    public static CommandExplanation Gcloud(IReadOnlyList<string> tokens) => Explain(GcloudCli, tokens);

    private static CommandExplanation Explain(Cli cli, IReadOnlyList<string> tokens)
    {
        // Flags may come before the command's words (aws --profile dev sts …), so each takes at most one value.
        var words = new List<string>();
        var flags = new List<(string Flag, string? Value)>();
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-'))
                words.Add(token);
            else if (token.IndexOf('=') is var equals and > 0)
                flags.Add((token[..equals], token[(equals + 1)..]));
            else if (!cli.Switches.Contains(token) && i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-'))
                flags.Add((token, tokens[++i]));
            else
                flags.Add((token, null));
        }

        var used = Enumerable.Range(1, words.Count).Reverse().FirstOrDefault(n => cli.Commands.ContainsKey(string.Join(' ', words.Take(n))));
        var known = used > 0 ? cli.Commands[string.Join(' ', words.Take(used))] : null;
        // Without a rule there's no telling the command's words from its arguments, so they're shown together.
        var name = string.Join(' ', words.Take(known is null ? words.Count : used));

        var parts = new List<CommandPart> { new($"{cli.Name} {name}".TrimEnd(), known?.Summary ?? $"{cli.Kind} (see its help for details)") };
        if (known is not null)
            parts.AddRange(words.Skip(used).Select(w => new CommandPart(w, "what to act on, by name")));

        var nested = new List<(string, CommandExplanation)>();
        foreach (var (flag, value) in flags)
        {
            var meaning = cli.Flags.GetValueOrDefault(flag, "an option for this command");
            if (value is ['$', '(', .., ')'])
            {
                var inner = value[2..^1];
                nested.Add((inner, CommandExplainer.Explain(inner)));
                meaning += "; the value comes from running the command inside $( … ) first";
            }
            parts.Add(new CommandPart(value is null ? flag : $"{flag} {value}", meaning));
        }

        return new CommandExplanation(known?.Summary ?? $"Runs {cli.Kind}.", parts)
        {
            Notes = known?.Notes ?? [],
            Links = known is null ? [] : [new DocLink($"{cli.Name} {name}", cli.DocUrl(name))],
            Nested = nested,
        };
    }
}
