using k8s.Models;

namespace OpsDashboard.Plugins.Kubernetes.Analysis;

/// <summary>What a container's exit code (and Kubernetes' reason) usually means, in plain English.</summary>
public static class ExitCodes
{
    /// <summary>The source (a cloud's monitoring) doesn't record exit codes. No real code has this value.</summary>
    public const int NotRecorded = int.MinValue;

    public static string Meaning(int code, string? reason) => (code, reason) switch
    {
        (_, "OOMKilled") => "killed for using more memory than its limit (OOMKilled)",
        (_, "ContainerCannotRun") => "the container couldn't start (bad command or entrypoint)",
        (NotRecorded, _) => $"the application stopped, with the reason \"{reason}\"",
        (0, _) => "exited normally",
        (1, _) => "the application stopped with an error",
        (2, _) => "invalid arguments or shell misuse",
        (126, _) => "the command isn't executable (permission denied)",
        (127, _) => "the command wasn't found in the image",
        (134, _) => "aborted (SIGABRT): a fatal runtime error or failed assertion",
        (137, _) => "killed (SIGKILL): out of memory, or it didn't stop in time after being asked to",
        (139, _) => "crashed with a segmentation fault (SIGSEGV)",
        (143, _) => "stopped on request (SIGTERM), e.g. during a rollout or node drain",
        ( > 128 and < 160, _) => $"killed by signal {code - 128}",
        _ => "the application stopped with an error",
    };

    public static string Describe(V1ContainerStateTerminated terminated) =>
        terminated.ExitCode == NotRecorded
            ? $"{Meaning(terminated.ExitCode, terminated.Reason)} (the exit code isn't recorded)"
            : $"exit code {terminated.ExitCode}: {Meaning(terminated.ExitCode, terminated.Reason)}";
}
