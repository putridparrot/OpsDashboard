using k8s.Models;
using OpsDashboard.Core.Model;
using OpsDashboard.Plugins.Kubernetes.Snapshots;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

public sealed record StoryStep(DateTimeOffset? At, string Text, Severity Tone);

/// <summary>A pod's "what happened": created → scheduled → probe failures → kills and restarts (exit codes explained) → now.</summary>
public static class PodStory
{
    public static IReadOnlyList<StoryStep> Build(V1Pod pod, IEnumerable<PodEvent> events)
    {
        var steps = new List<StoryStep>
        {
            new(KubeTime.Of(pod.Metadata.CreationTimestamp), "Pod created", Severity.Info),
        };

        // Monitoring knows that a pod was scheduled but not when; a step without a time would read as happening now.
        if (pod.Status?.Conditions?.FirstOrDefault(c => c.Type == "PodScheduled") is { Status: "True" } scheduled && KubeTime.Of(scheduled.LastTransitionTime) is { } at)
            steps.Add(new StoryStep(at, $"Scheduled on node {pod.Spec?.NodeName}", Severity.Info));

        foreach (var e in events)
        {
            var text = Describe(e);
            if (text is not null)
                steps.Add(new StoryStep(e.At, text, e.Type == "Warning" ? Severity.Warning : Severity.Info));
        }

        foreach (var c in (pod.Status?.InitContainerStatuses ?? []).Concat(pod.Status?.ContainerStatuses ?? []))
        {
            if (c.LastState?.Terminated is { } last)
            {
                steps.Add(new StoryStep(KubeTime.Of(last.FinishedAt),
                    $"Container {c.Name} stopped: {ExitCodes.Describe(last)}" + (c.RestartCount > 0 ? $" (restarted {c.RestartCount} times in total)" : ""),
                    last.ExitCode == 0 ? Severity.Info : Severity.Error));
            }

            steps.Add(c.State switch
            {
                { Running: { } running } => new StoryStep(KubeTime.Of(running.StartedAt), $"Container {c.Name} running{(c.Ready ? " and ready" : ", not ready yet")}",
                    c.Ready ? Severity.Info : Severity.Warning),
                { Waiting: { } waiting } => new StoryStep(null, $"Container {c.Name} waiting: {waiting.Reason}{(waiting.Message is { } m ? $" ({m})" : "")}",
                    waiting.Reason is "ContainerCreating" or "PodInitializing" ? Severity.Info : Severity.Error),
                { Terminated: { } done } => new StoryStep(KubeTime.Of(done.FinishedAt), $"Container {c.Name} finished: {ExitCodes.Describe(done)}",
                    done.ExitCode == 0 ? Severity.Info : Severity.Error),
                _ => new StoryStep(null, $"Container {c.Name}: no state reported yet", Severity.Info),
            });
        }

        if (pod.Status?.Reason is { } reason)
            steps.Add(new StoryStep(null, $"Pod {reason}: {pod.Status.Message}", Severity.Warning));

        return steps.OrderBy(s => s.At is null).ThenBy(s => s.At).ToList();
    }

    /// <summary>Plain English for the event reasons a pod's story cares about; null to leave it out.</summary>
    internal static string? Describe(PodEvent e)
    {
        var times = e.Count > 1 ? $" ({e.Count} times)" : "";
        return e.Reason switch
        {
            "Pulling" => $"Pulling image{times}: {e.Message}",
            "Pulled" => $"Image pulled{times}",
            "Failed" => $"Failed{times}: {e.Message}",
            "BackOff" => $"Waiting before restarting a failed container{times}",
            "Unhealthy" => $"Probe failed{times}: {e.Message}",
            "Killing" => $"Container stopped by Kubernetes{times}: {e.Message}",
            "FailedMount" or "FailedAttachVolume" => $"Volume problem{times}: {e.Message}",
            "FailedScheduling" => $"Couldn't be scheduled{times}: {e.Message}",
            "Evicted" => $"Evicted: {e.Message}",
            "OOMKilling" => $"Killed for using too much memory{times}",
            "Started" or "Created" or "Scheduled" => null,
            _ when e.Type == "Warning" => $"{e.Reason}{times}: {e.Message}",
            _ => null,
        };
    }
}

/// <summary>An event about a pod, from the live cluster or the local archive.</summary>
public sealed record PodEvent(DateTimeOffset? At, string Type, string Reason, string Message, int Count)
{
    public static PodEvent From(Corev1Event e) =>
        new(KubeTime.Of(e), e.Type ?? "", e.Reason ?? "", e.Message ?? "", Math.Max(1, e.Count ?? 1));
}
