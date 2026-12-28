namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// The workspace volume of one task (ADR 0003). It has a fixed name, so when the task's container is
/// gone — the runner restarted, or an idle container was cleaned up — the next job gets a new
/// container on the same files, uncommitted ones included.
/// </summary>
public static class TaskVolumes
{
    /// <summary>On the volume. The value is the task id.</summary>
    public const string Label = "pks.agentics.task-workspace";

    /// <summary>
    /// The <c>devcontainer-</c> prefix is what the runner's cleanup goes by: it removes such a volume
    /// only when no container uses it, it is old, and it holds no uncommitted or unpushed work. The
    /// fingerprint covers owner, project, task and devcontainer, so two stations of a task that need
    /// different containers do not write in the same folder.
    /// </summary>
    public static string NameFor(string fingerprint) => $"devcontainer-task-{fingerprint.ToLowerInvariant()}";
}
