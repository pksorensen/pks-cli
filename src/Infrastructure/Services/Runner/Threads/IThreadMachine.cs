namespace PKS.Infrastructure.Services.Runner.Threads;

public enum ThreadPlace { Ready, Waiting, Failed }

/// <summary>Where the workers of a lane run: beside the lane itself, or in a container per thread.</summary>
public interface IThreadMachine
{
    Task<List<HostAgent>> ProbeAgentsAsync(string binary, CancellationToken ct);

    /// <summary>Living workers, whoever started them. Throws when that cannot be told.</summary>
    Task<List<ListedWorker>> ListAsync(string binary, CancellationToken ct);

    /// <summary>Names what a worker cannot outlive: the boot of the machine, or the start of its container.</summary>
    Task<string> BootAsync(ThreadWakeRecord wake);

    Task LaunchAsync(ThreadWakeRecord wake);

    Task<(WorkerCondition Condition, int? ExitCode)> InspectAsync(ThreadWakeRecord wake, DateTimeOffset now);

    /// <summary>The folder vibecast keeps its state in, as the worker sees it.</summary>
    string StateDir { get; }

    /// <summary>Whether a queued wake can start at once. Never waits: what takes time goes on by itself.</summary>
    (ThreadPlace Place, string? Reason) Prepare(QueuedWake wake) => (ThreadPlace.Ready, null);

    /// <summary>Threads other than this one that are being made ready, and will need a slot.</summary>
    int Preparing(string exceptThreadId) => 0;

    /// <summary>Looks after what awake threads need besides their worker.</summary>
    Task TendAsync(IReadOnlyList<ThreadWakeRecord> awake, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The wake is over.</summary>
    void Release(ThreadWakeRecord wake) { }

    Task ArchivedAsync(IReadOnlyCollection<string> threadIds, IReadOnlyList<ThreadWakeRecord> awake, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Turns a lane into the thread side of one project's ordinary runner: the runner's own
/// registration, a policy the runner decides instead of a file, and one container per thread.
/// </summary>
/// <param name="RefuseSource">Why threads cannot work with a project whose code is there, or null.
/// The argument is the platform's word for it: hosted, external or none.</param>
public sealed record ThreadRunner(
    Models.AgenticsRunnerRegistration Registration,
    ThreadLanePolicy Policy,
    IThreadMachine Machine,
    Func<string, string?> RefuseSource)
{
    /// <summary>The platform's address as the worker sees it. From a container, localhost is another place.</summary>
    public string WorkerServer { get; init; } = Registration.Server;
}
