using OpsDashboard.Core.Learning;

namespace OpsDashboard.Core.Tests;

public sealed class ExplainerTests
{
    [Fact]
    public void Resource_graph_command_is_explained_with_its_query()
    {
        var why = CommandExplainer.Explain("az graph query -q \"Resources | where type =~ 'microsoft.web/sites' | summarize count() by location\" --subscriptions 111 222 --first 1000");

        Assert.StartsWith("Runs a KQL query against Azure Resource Graph", why.Summary);
        Assert.Contains(why.Parts, p => p.Text == "--subscriptions 111 222" && p.Meaning.Contains("subscriptions to search"));
        Assert.Contains(why.Parts, p => p.Text == "--first 1000");
        Assert.Contains(why.Notes, n => n.Contains("az extension add --name resource-graph"));
        Assert.Single(why.Links);

        var steps = why.Query!.Steps;
        Assert.Equal(3, steps.Count);
        Assert.StartsWith("Starts from the Resources table", steps[0].Meaning);
        Assert.Contains(steps[1].Terms, t => t.StartsWith("=~"));
        Assert.StartsWith("Groups the rows by location", steps[2].Meaning);
    }

    [Fact]
    public void Kubectl_logs_flags_are_explained()
    {
        var why = CommandExplainer.Explain("kubectl --context prod -n shop logs web-1 -c api --previous --tail=50");

        Assert.Equal("kubectl logs", why.Parts[0].Text);
        Assert.Contains(why.Parts, p => p.Text == "--previous" && p.Meaning.Contains("crashed"));
        Assert.Contains(why.Parts, p => p.Text == "--tail 50");
        Assert.Contains(why.Parts, p => p.Text == "-c api" && p.Meaning.Contains("container"));
        Assert.Contains(why.Parts, p => p.Text == "--context prod");
        Assert.Contains(why.Parts, p => p.Text == "web-1");
        Assert.Empty(why.Notes);
    }

    [Theory]
    [InlineData("aws sso login --profile dev", "IAM Identity Center", "https://docs.aws.amazon.com/cli/latest/reference/sso/login.html")]
    [InlineData("aws --profile dev sts get-caller-identity", "which AWS account and role", "https://docs.aws.amazon.com/cli/latest/reference/sts/get-caller-identity.html")]
    [InlineData("aws eks update-kubeconfig --name shop --region eu-west-2", "kubectl context for the EKS cluster", "https://docs.aws.amazon.com/cli/latest/reference/eks/update-kubeconfig.html")]
    [InlineData("gcloud auth list", "accounts gcloud is signed in with", "https://cloud.google.com/sdk/gcloud/reference/auth/list")]
    [InlineData("gcloud container clusters get-credentials shop --zone europe-west2-a", "kubectl context for the GKE cluster", "https://cloud.google.com/sdk/gcloud/reference/container/clusters/get-credentials")]
    public void Aws_and_gcloud_commands_are_explained(string command, string summary, string url)
    {
        var why = CommandExplainer.Explain(command);

        Assert.Contains(summary, why.Summary);
        Assert.Equal(url, Assert.Single(why.Links).Url);
        Assert.DoesNotContain(why.Parts, p => p.Meaning == "an option for this command");
    }

    [Fact]
    public void Aws_and_gcloud_flags_and_names_are_explained()
    {
        var gcloud = CommandExplainer.Explain("gcloud container clusters get-credentials shop --project=p1 --internal-ip");
        Assert.Equal(["gcloud container clusters get-credentials", "shop", "--project p1", "--internal-ip"], gcloud.Parts.Select(p => p.Text));

        var aws = CommandExplainer.Explain("aws eks describe-cluster --name $(aws eks list-clusters --query clusters[0])");
        Assert.Contains("names of the EKS clusters", Assert.Single(aws.Nested).Explanation.Summary);
    }

    [Theory]
    [InlineData("aws s3 ls", "aws s3 ls")]
    [InlineData("gcloud run services list", "gcloud run services list")]
    [InlineData("aws", "aws")]
    public void Unknown_aws_and_gcloud_commands_are_described_generically(string command, string text)
    {
        var why = CommandExplainer.Explain(command);

        Assert.Equal(text, why.Parts[0].Text);
        Assert.Empty(why.Links);
    }

    [Fact]
    public void Kubectl_kinds_and_type_name_targets_are_described()
    {
        Assert.Contains("the deployment named web", CommandExplainer.Explain("kubectl rollout status deployment/web").Parts[1].Meaning);
        Assert.Contains("pods: running instances", CommandExplainer.Explain("kubectl get pods -A").Parts[1].Meaning);
    }

    [Fact]
    public void Command_substitutions_are_explained_too()
    {
        var why = CommandExplainer.Explain("az role assignment list --assignee $(az ad signed-in-user show --query id -o tsv) --all -o table");

        var (inner, explained) = Assert.Single(why.Nested);
        Assert.Equal("az ad signed-in-user show --query id -o tsv", inner);
        Assert.Contains(explained.Parts, p => p.Text == "-o tsv" && p.Meaning.Contains("plain values"));
        Assert.Contains(explained.Parts, p => p.Text == "--query id" && p.Meaning.Contains("just the \"id\" field"));
        Assert.Contains(why.Parts, p => p.Text == "--all");
    }

    [Fact]
    public void Chains_explain_each_command()
    {
        var why = CommandExplainer.Explain("az aks get-credentials --subscription s -g rg -n prod && kubelogin convert-kubeconfig -l azurecli");

        Assert.Equal(2, why.Nested.Count);
        Assert.StartsWith("Adds a kubectl context", why.Nested[0].Explanation.Summary);
        Assert.StartsWith("Changes your kubeconfig", why.Nested[1].Explanation.Summary);
    }

    [Fact]
    public void Iso_durations_are_read_out()
    {
        var why = CommandExplainer.Explain("az monitor log-analytics query -w abc --analytics-query \"requests | take 5\" --timespan PT24H");

        Assert.Contains(why.Parts, p => p.Meaning.StartsWith("the time range: 24 hours"));
    }

    [Fact]
    public void Pipes_inside_strings_do_not_split_the_query()
    {
        var steps = KqlExplainer.Explain("requests | where url has 'a|b' | take 10").Steps;

        Assert.Equal(3, steps.Count);
        Assert.Contains("'a|b'", steps[1].Text);
        Assert.Contains("not the first or best", steps[2].Meaning);
    }

    [Fact]
    public void Let_sub_queries_and_anti_joins_are_explained()
    {
        const string kql = """
            let before = exceptions | where timestamp <= ago(1d) | distinct problemId;
            exceptions
            | where timestamp > ago(1d)
            | join kind=leftanti before on problemId
            """;

        var steps = KqlExplainer.Explain(kql).Steps;

        Assert.StartsWith("Names a sub-query \"before\"", steps[0].Meaning);
        Assert.Equal(1, steps[1].Depth);
        Assert.Contains(steps[2].Terms, t => t.StartsWith("ago()"));
        Assert.Contains("no match on the right", steps[^1].Meaning);
        Assert.Equal(0, steps[^1].Depth);
    }

    [Fact]
    public void Overlapping_operators_are_reported_once_each()
    {
        var terms = KqlExplainer.Explain("T | where a has_any ('x') and b !in~ ('y')").Steps[1].Terms;

        Assert.Contains(terms, t => t.StartsWith("has_any"));
        Assert.DoesNotContain(terms, t => t.StartsWith("has contains"));
        Assert.Contains(terms, t => t.StartsWith("!in~"));
        Assert.DoesNotContain(terms, t => t.StartsWith("in~"));
    }

    [Fact]
    public void Comments_are_ignored()
    {
        var steps = KqlExplainer.Explain("Resources // all of them\n| count").Steps;

        Assert.Equal(2, steps.Count);
        Assert.Equal("Resources", steps[0].Text);
    }
}

public sealed class ExplainerSourceTests
{
    [Fact]
    public void A_pipeline_starting_from_a_let_name_says_so() =>
        Assert.StartsWith("Starts from the rows of \"recent\"",
            KqlExplainer.Explain("let recent = T | take 5;\nrecent | count").Steps.First(s => s.Text == "recent").Meaning);
}
