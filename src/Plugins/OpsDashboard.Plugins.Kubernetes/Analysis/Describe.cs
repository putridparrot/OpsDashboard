using k8s.Models;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

public sealed record DescribeSection(string Title, IReadOnlyList<(string Label, string Value)> Rows);

/// <summary>
/// A <c>kubectl describe</c>-style view. Environment variables show their names and where values come from,
/// never the values themselves.
/// </summary>
public static class Describe
{
    public const string HiddenValue = "set in the spec (value not shown)";

    public static IReadOnlyList<DescribeSection> Pod(V1Pod pod)
    {
        var sections = new List<DescribeSection>
        {
            new("Pod", [
                ("Namespace", pod.Metadata.NamespaceProperty),
                ("Node", pod.Spec?.NodeName ?? "(not scheduled)"),
                ("Status", pod.Status?.Phase ?? ""),
                ("Pod IP", pod.Status?.PodIP ?? ""),
                ("QoS class", pod.Status?.QosClass ?? ""),
                ("Service account", pod.Spec?.ServiceAccountName ?? "default"),
                ("Created", KubeTime.Of(pod.Metadata.CreationTimestamp)?.ToLocalTime().ToString("g") ?? ""),
                ("Labels", Labels(pod.Metadata.Labels)),
            ]),
        };

        if (pod.Spec is { } spec)
            sections.AddRange(PodSpec(spec));

        if (pod.Status?.Conditions is { Count: > 0 } conditions)
            sections.Add(new DescribeSection("Conditions", conditions.Select(c => (c.Type, $"{c.Status}{(c.Reason is null ? "" : $" ({c.Reason})")}")).ToList()));

        return sections;
    }

    public static IReadOnlyList<DescribeSection> Workload(string kind, V1ObjectMeta meta, V1PodTemplateSpec? template, IEnumerable<(string, string)> status)
    {
        var sections = new List<DescribeSection>
        {
            new(kind, [("Namespace", meta.NamespaceProperty), ("Labels", Labels(meta.Labels)), .. status]),
        };
        if (template?.Spec is { } spec)
            sections.AddRange(PodSpec(spec));
        return sections;
    }

    private static IEnumerable<DescribeSection> PodSpec(V1PodSpec spec)
    {
        foreach (var (container, init) in (spec.InitContainers ?? []).Select(c => (c, true)).Concat((spec.Containers ?? []).Select(c => (c, false))))
        {
            var rows = new List<(string, string)>
            {
                ("Image", container.Image ?? ""),
            };
            if (container.Ports is { Count: > 0 } ports)
                rows.Add(("Ports", string.Join(", ", ports.Select(p => $"{p.ContainerPort}/{p.Protocol ?? "TCP"}{(p.Name is null ? "" : $" ({p.Name})")}"))));
            if (container.Resources?.Requests is { Count: > 0 } requests)
                rows.Add(("Requests", string.Join(", ", requests.Select(r => $"{r.Key}={r.Value}"))));
            if (container.Resources?.Limits is { Count: > 0 } limits)
                rows.Add(("Limits", string.Join(", ", limits.Select(r => $"{r.Key}={r.Value}"))));
            if (container.ReadinessProbe is { } readiness)
                rows.Add(("Readiness probe", Probe(readiness)));
            if (container.LivenessProbe is { } liveness)
                rows.Add(("Liveness probe", Probe(liveness)));
            if (container.StartupProbe is { } startup)
                rows.Add(("Startup probe", Probe(startup)));
            foreach (var env in container.Env ?? [])
                rows.Add(($"Env {env.Name}", EnvSource(env)));
            foreach (var from in container.EnvFrom ?? [])
                rows.Add(("Env from", EnvFrom(from)));
            foreach (var mount in container.VolumeMounts ?? [])
                rows.Add(($"Mount {mount.MountPath}", $"volume {mount.Name}{(mount.ReadOnlyProperty == true ? " (read-only)" : "")}"));

            yield return new DescribeSection($"{(init ? "Init container" : "Container")} {container.Name}", rows);
        }

        if (spec.Volumes is { Count: > 0 } volumes)
            yield return new DescribeSection("Volumes", volumes.Select(v => (v.Name, Volume(v))).ToList());
    }

    public static string EnvSource(V1EnvVar env) => env.ValueFrom switch
    {
        null => HiddenValue,
        { SecretKeyRef: { } s } => $"from secret {s.Name}, key {s.Key}",
        { ConfigMapKeyRef: { } c } => $"from config map {c.Name}, key {c.Key}",
        { FieldRef: { } f } => $"from pod field {f.FieldPath}",
        { ResourceFieldRef: { } r } => $"from resource {r.Resource}{(r.ContainerName is null ? "" : $" of {r.ContainerName}")}",
        _ => "from another source",
    };

    private static string EnvFrom(V1EnvFromSource from)
    {
        var prefix = string.IsNullOrEmpty(from.Prefix) ? "" : $" (prefixed {from.Prefix})";
        return from switch
        {
            { SecretRef: { } s } => $"every key of secret {s.Name}{prefix}",
            { ConfigMapRef: { } c } => $"every key of config map {c.Name}{prefix}",
            _ => "another source",
        };
    }

    private static string Probe(V1Probe p)
    {
        var how = p switch
        {
            { HttpGet: { } http } => $"HTTP GET {http.Path ?? "/"} on port {http.Port}",
            { TcpSocket: { } tcp } => $"TCP port {tcp.Port}",
            { Exec: { } exec } => $"runs {string.Join(' ', exec.Command ?? [])}",
            { Grpc: { } grpc } => $"gRPC port {grpc.Port}",
            _ => "unknown check",
        };
        return $"{how}, every {p.PeriodSeconds ?? 10}s, timeout {p.TimeoutSeconds ?? 1}s, fails after {p.FailureThreshold ?? 3}";
    }

    private static string Volume(V1Volume v) => v switch
    {
        { Secret: { } s } => $"secret {s.SecretName} (contents not shown)",
        { ConfigMap: { } c } => $"config map {c.Name}",
        { PersistentVolumeClaim: { } pvc } => $"persistent volume claim {pvc.ClaimName}",
        { EmptyDir: not null } => "empty directory",
        { HostPath: { } h } => $"host path {h.Path}",
        { Projected: not null } => "projected (service account token, etc.)",
        { Csi: { } csi } => $"CSI volume ({csi.Driver})",
        { AzureFile: { } af } => $"Azure Files share {af.ShareName}",
        { DownwardAPI: not null } => "pod metadata (downward API)",
        _ => "other",
    };

    private static string Labels(IDictionary<string, string>? labels) =>
        labels is { Count: > 0 } ? string.Join(", ", labels.Select(l => $"{l.Key}={l.Value}")) : "(none)";
}
