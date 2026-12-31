using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Plugins.Kubernetes.Analysis;
using OpsDashboard.Plugins.Kubernetes.Logs;
using OpsDashboard.Plugins.Kubernetes.Snapshots;
using static OpsDashboard.Plugins.Kubernetes.Tests.K;

namespace OpsDashboard.Plugins.Kubernetes.Tests;

public sealed class ViewTests
{
    [Fact]
    public void Pods_resolve_to_their_deployment_and_cron_job()
    {
        var job = new V1Job { Metadata = Meta("report-1", "report", "CronJob") };
        var owners = new Owners(Snapshot(replicaSets: [ReplicaSet("web-rs", "web")], jobs: [job]));

        Assert.Equal(new WorkloadRef("Deployment", Ns, "web"), owners.WorkloadOf(Pod("web-1", "web-rs")));
        Assert.Equal(new WorkloadRef("CronJob", Ns, "report"), owners.WorkloadOf(new V1Pod { Metadata = Meta("report-1-x", "report-1", "Job") }));
        Assert.Equal(new WorkloadRef("Pod", Ns, "loose"), owners.WorkloadOf(Pod("loose", owner: null)));
    }

    [Fact]
    public void Workload_health_follows_its_problems_and_readiness()
    {
        var crashing = Pod("api-1", "api-rs", statuses: Waiting("CrashLoopBackOff", last: Terminated(1)));
        var s = Snapshot(
            pods: [Pod("web-1", "web-rs"), crashing],
            replicaSets: [ReplicaSet("web-rs", "web"), ReplicaSet("api-rs", "api")],
            deployments: [Deployment("web", 1), Deployment("api", 1, st => st.ReadyReplicas = 0), Deployment("idle", 0)]);

        var rows = Workloads.Build(s, KubeAnalyzer.Analyze(s, Now)).ToDictionary(r => r.Ref.Name);

        Assert.Equal(Health.Healthy, rows["web"].Health);
        Assert.Equal(Health.Failing, rows["api"].Health);
        Assert.Equal(4, rows["api"].Restarts);
        Assert.Equal(Health.Idle, rows["idle"].Health);
    }

    [Fact]
    public void Helm_release_is_read_from_labels_and_annotations()
    {
        var meta = new V1ObjectMeta
        {
            Annotations = new Dictionary<string, string> { ["meta.helm.sh/release-name"] = "shop" },
            Labels = new Dictionary<string, string> { ["helm.sh/chart"] = "shop-1.4.2" },
        };

        Assert.Equal("shop", Helm.ReleaseOf(meta));
        Assert.Equal("shop-1.4.2", Helm.ChartOf(meta));
    }

    [Fact]
    public void Routes_are_red_when_the_service_is_missing_or_nothing_is_ready()
    {
        var ingress = new V1Ingress
        {
            Metadata = Meta("shop"),
            Spec = new V1IngressSpec
            {
                Rules =
                [
                    new V1IngressRule
                    {
                        Host = "shop.example",
                        Http = new V1HTTPIngressRuleValue { Paths = [
                            Path("/", "web"),
                            Path("/api", "api"),
                            Path("/admin", "missing"),
                        ] },
                    },
                ],
            },
        };
        var services = new[] { new V1Service { Metadata = Meta("web") }, new V1Service { Metadata = Meta("api") } };
        var slices = new[] { Slice("web", ready: true), Slice("api", ready: false) };

        var rows = Routes.Build(Snapshot(ingresses: [ingress], services: services, slices: slices)).ToDictionary(r => r.Path);

        Assert.Null(rows["/"].Problem);
        Assert.Equal(["web-1"], rows["/"].Pods);
        Assert.Equal("None of its pods are ready", rows["/api"].Problem);
        Assert.Equal("Service missing doesn't exist", rows["/admin"].Problem);
    }

    [Fact]
    public void Describe_never_shows_environment_values()
    {
        var pod = Pod("web-1");
        pod.Spec.Containers[0].Env =
        [
            new V1EnvVar { Name = "API_KEY", Value = "super-secret-value" },
            new V1EnvVar { Name = "DB_PASSWORD", ValueFrom = new V1EnvVarSource { SecretKeyRef = new V1SecretKeySelector { Key = "password", Name = "db" } } },
        ];

        var rows = Describe.Pod(pod).SelectMany(s => s.Rows).ToList();

        Assert.DoesNotContain(rows, r => r.Value.Contains("super-secret-value"));
        Assert.Contains(("Env API_KEY", Describe.HiddenValue), rows);
        Assert.Contains(("Env DB_PASSWORD", "from secret db, key password"), rows);
    }

    [Fact]
    public void Pod_story_explains_restarts_in_time_order()
    {
        var pod = Pod("web-1", statuses: Waiting("CrashLoopBackOff", last: Terminated(137, "OOMKilled", Now.AddMinutes(-1))));
        pod.Status.Conditions = [new V1PodCondition { Status = "True", Type = "PodScheduled", LastTransitionTime = Now.AddMinutes(-59).UtcDateTime }];
        var events = new[] { new PodEvent(Now.AddMinutes(-30), "Warning", "Unhealthy", "Liveness probe failed", 6) };

        var story = PodStory.Build(pod, events);

        Assert.Equal("Pod created", story[0].Text);
        Assert.StartsWith("Scheduled on node node-1", story[1].Text);
        Assert.Contains("Probe failed (6 times)", story[2].Text);
        Assert.Contains(story, s => s.Text.Contains("OOMKilled") && s.Tone == Severity.Error);
        Assert.Contains(story, s => s.Text.StartsWith("Container app waiting: CrashLoopBackOff"));
    }

    [Fact]
    public void Helm_records_are_read_from_metadata_only_lists()
    {
        const string json = """
            {"kind":"PartialObjectMetadataList","apiVersion":"meta.k8s.io/v1","items":[
              {"metadata":{"name":"sh.helm.release.v1.shop.v1","namespace":"shop","labels":{"name":"shop","owner":"helm","status":"superseded","version":"1","modifiedAt":"1700000000"}}},
              {"metadata":{"name":"sh.helm.release.v1.shop.v2","namespace":"shop","labels":{"name":"shop","owner":"helm","status":"deployed","version":"2"},"creationTimestamp":"2026-10-01T10:00:00Z"}}
            ]}
            """;

        var release = Assert.Single(HelmRecords.Releases(HelmRecords.Parse(json)));

        Assert.Equal(("shop", 2, "deployed", 2), (release.Name, release.Revision, release.Status, release.Revisions));
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero), release.Modified);
    }

    [Fact]
    public void Empty_helm_record_lists_come_back_with_null_items() =>
        Assert.Empty(HelmRecords.Parse("""{"kind":"PartialObjectMetadataList","items":null}"""));

    [Fact]
    public void A_full_secret_list_is_refused_rather_than_read() =>
        Assert.ThrowsAny<Exception>(() => HelmRecords.Parse("""{"kind":"SecretList","items":[{"metadata":{"labels":{"name":"x"}},"data":{"release":"..."}}]}"""));

    [Fact]
    public void Gateway_api_routes_are_parsed()
    {
        const string json = """
            {"items":[{"metadata":{"name":"shop","namespace":"web"},"spec":{
              "parentRefs":[{"name":"public-gw"}],"hostnames":["shop.example"],
              "rules":[{"matches":[{"path":{"type":"PathPrefix","value":"/api"}}],"backendRefs":[{"name":"api","port":8080}]}]}}]}
            """;

        var route = Assert.Single(GatewayRoutes.Parse(json));

        Assert.Equal(["shop.example"], route.Hostnames);
        Assert.Equal(["public-gw"], route.Gateways);
        Assert.Equal(("web", "api", (int?)8080), Assert.Single(Assert.Single(route.Rules).Backends));
        Assert.Equal("/api", route.Rules[0].Path);
    }

    [Fact]
    public void Default_namespace_scope_leaves_out_system_namespaces()
    {
        var scope = NamespaceScope.For(null);

        Assert.True(scope("shop"));
        Assert.False(scope("kube-system"));
        Assert.False(scope("gatekeeper-system"));
        Assert.True(NamespaceScope.For(["kube-system"])("kube-system"));
        Assert.False(NamespaceScope.For(["kube-system"])("shop"));
    }

    [Theory]
    [InlineData("payments-*", "payments-dev-01", true)]
    [InlineData("*-dev-*", "payments-dev-01", true)]
    [InlineData("*-dev-*", "payments-test-01", false)]
    [InlineData("*-01", "billing-dev-01", true)]
    [InlineData("a*a", "a", false)]
    [InlineData("*", "kube-system", true)]
    [InlineData("shop", "shop-2", false)]
    public void Namespace_choices_can_be_patterns(string entry, string ns, bool matches) =>
        Assert.Equal(matches, NamespaceScope.Matches(entry, ns));

    [Fact]
    public void Only_namespaces_chosen_by_name_count_as_asked_for()
    {
        Assert.True(NamespaceScope.IsNamed(["shop", "payments-*"], "shop"));
        Assert.False(NamespaceScope.IsNamed(["shop", "payments-*"], "payments-dev"));
        Assert.False(NamespaceScope.IsNamed(null, "shop"));
        Assert.Equal("all namespaces", NamespaceScope.Describe([NamespaceScope.All]));
        Assert.Equal("all you can read, except system", NamespaceScope.Describe(null));
    }

    [Fact]
    public void Log_timestamps_with_nanoseconds_are_split_off()
    {
        var (at, text) = LogText.Split("2026-11-01T09:15:02.123456789Z GET /health 200");

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 9, 15, 2, TimeSpan.Zero).AddTicks(1234567), at);
        Assert.Equal("GET /health 200", text);
        Assert.Equal((null, "no timestamp here"), LogText.Split("no timestamp here"));
    }

    [Fact]
    public void Pod_matching_is_case_insensitive_and_needs_text()
    {
        Assert.True(LogText.PodMatches("Checkout-API-7d9f", "checkout"));
        Assert.False(LogText.PodMatches("checkout-api", " "));
    }

    [Fact]
    public void Log_buffer_keeps_the_newest_lines_and_filters_the_tail()
    {
        var buffer = new LogBuffer(3);
        foreach (var i in Enumerable.Range(1, 5))
            buffer.Add(i % 2, null, $"line {i}");

        Assert.Equal(["line 3", "line 4", "line 5"], buffer.Tail(10).Select(l => l.Text));
        Assert.Equal(2, buffer.Dropped);
        Assert.Equal(["line 3", "line 5"], buffer.Tail(10, l => l.Stream == 1).Select(l => l.Text));
        Assert.Equal(["line 5"], buffer.Tail(1).Select(l => l.Text));
    }

    [Fact]
    public void Forbidden_api_calls_get_the_kubernetes_rbac_explanation()
    {
        var engine = new Core.Explanations.ExplanationEngine([.. Core.Explanations.CommonRules.All, .. KubeErrors.Rules]);
        var response = new k8s.Autorest.HttpResponseMessageWrapper(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden),
            """{"kind":"Status","message":"pods is forbidden: User \"me\" cannot list resource \"pods\""}""");
        var ex = new k8s.Autorest.HttpOperationException("Operation returned an invalid status code 'Forbidden'") { Response = response };

        var why = KubeErrors.Explain(engine, ex, "Listing pods", Cluster);

        Assert.Equal("k8s.forbidden", why.RuleId);
        Assert.Contains("cannot list resource", why.LikelyCause);
        Assert.Equal("kubectl --context test auth can-i --list", why.Command);
    }

    [Theory]
    [InlineData("arn:aws:eks:eu-west-2:123456789012:cluster/shop", 403, "AmazonEKSViewPolicy", "kubectl --context arn:aws:eks:eu-west-2:123456789012:cluster/shop auth can-i --list")]
    [InlineData("arn:aws:eks:eu-west-2:123456789012:cluster/shop", 401, "access entry", "aws sts get-caller-identity")]
    [InlineData("me@shop.eu-west-2.eksctl.io", 401, "access entry", "aws sts get-caller-identity")]
    [InlineData("gke_shop-prod_europe-west2_shop", 403, "roles/container.viewer", "kubectl --context gke_shop-prod_europe-west2_shop auth can-i --list")]
    [InlineData("gke_shop-prod_europe-west2_shop", 401, "gcloud auth login", "gcloud auth list")]
    [InlineData("renamed", 403, "RBAC Reader", "kubectl --context renamed auth can-i --list")]
    [InlineData("renamed", 401, "cloud CLI", "kubectl --context renamed get namespaces")]
    public void Refused_calls_get_advice_for_the_cloud_the_cluster_is_in(string context, int status, string advice, string command)
    {
        var engine = new Core.Explanations.ExplanationEngine([.. Core.Explanations.CommonRules.All, .. KubeErrors.Rules]);

        var why = KubeErrors.Explain(engine, new KubeApiException(status, "/api/v1/pods", "refused"), "Listing pods", Cluster with { Context = context });

        Assert.Contains(why.WhatToCheck, step => step.Contains(advice));
        Assert.Equal(command, why.Command);
    }

    private static V1HTTPIngressPath Path(string path, string service) =>
        new() { Backend = new V1IngressBackend { Service = new V1IngressServiceBackend { Name = service, Port = new V1ServiceBackendPort { Number = 80 } } }, PathType = "Prefix", Path = path };

    private static V1EndpointSlice Slice(string service, bool ready) => new()
    {
        Metadata = new V1ObjectMeta { Name = $"{service}-abc", NamespaceProperty = Ns, Labels = new Dictionary<string, string> { ["kubernetes.io/service-name"] = service } },
        AddressType = "IPv4",
        Endpoints = [new V1Endpoint { Addresses = ["10.0.0.1"], Conditions = new V1EndpointConditions { Ready = ready }, TargetRef = new V1ObjectReference { Kind = "Pod", Name = $"{service}-1" } }],
    };
}
