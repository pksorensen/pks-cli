using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>A worker as <c>vibecast thread list</c> sees it.</summary>
public sealed record ListedWorker(string ThreadId, int Generation, ProcessIdentity Process);

public enum WorkerCondition { Starting, Running, Exited, Lost }

/// <summary>
/// Starts workers and looks after them without ever being their parent.
///
/// A small shell around each worker writes down its own pid, start time and boot, and afterwards
/// the worker's exit code. That is what lets a new runner learn how a worker ended that an earlier
/// runner started: only a parent can wait for a process, and that parent is gone.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ThreadWorkers(ThreadLaneState state) : IThreadMachine
{
    /// <summary>How long a launch may go without showing a pid before it counts as failed.</summary>
    public static readonly TimeSpan LaunchGrace = TimeSpan.FromSeconds(30);

    internal TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // The folder "lock" is what makes a launch happen at most once. A runner that died right after
    // launching leaves no trace of whether the shell got going, so the next one can take the lock
    // itself and know for certain that it never will.
    internal const string Shell = """
        umask 077
        run=$1; binary=$2; spec=$3
        exec </dev/null >>"$run/log" 2>&1
        mkdir "$run/lock" || exit 0
        read -r boot </proc/sys/kernel/random/boot_id
        start=$(cut -d' ' -f22 "/proc/$$/stat")
        printf '%s %s %s\n' "$$" "$start" "$boot" >"$run/pid.tmp" && mv "$run/pid.tmp" "$run/pid" || exit 1
        "$binary" thread run --spec "$spec"
        code=$?
        printf '%s\n' "$code" >"$run/exit.tmp" && mv "$run/exit.tmp" "$run/exit"
        """;

    /// <summary>Credentials of the runner's own that a worker, and so an agent, has no use for.</summary>
    private static readonly string[] RunnerOnlyVariables =
        ["AGENTICS_REGISTRATION_TOKEN", "AGENTICS_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_URL"];

    public string StateDir => state.Root;

    public Task<string> BootAsync(ThreadWakeRecord wake) => Task.FromResult(ThreadLaneMachine.BootId());

    public Task<(WorkerCondition Condition, int? ExitCode)> InspectAsync(ThreadWakeRecord wake, DateTimeOffset now) =>
        Task.FromResult(Inspect(wake, now));

    public async Task LaunchAsync(ThreadWakeRecord wake)
    {
        var start = new ProcessStartInfo("setsid")
        {
            UseShellExecute = false,
            WorkingDirectory = state.Root,
        };
        foreach (var argument in new[] { "--fork", "sh", "-c", Shell, "pks-thread", state.CreateRunDir(wake), wake.Binary!, state.SpecPath(wake) })
            start.ArgumentList.Add(argument);
        foreach (var variable in RunnerOnlyVariables)
            start.Environment.Remove(variable);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start setsid");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"setsid ended with {process.ExitCode}");
    }

    public (WorkerCondition Condition, int? ExitCode) Inspect(ThreadWakeRecord wake, DateTimeOffset now)
    {
        var run = state.RunDir(wake);

        // Read the pid before the exit code: the other way round, a worker that ends in between
        // would look as if it had vanished without one.
        var shell = ReadIdentity(Path.Combine(run, "pid"));
        var alive = shell is not null && ThreadLaneMachine.IsAlive(shell);
        if (File.Exists(Path.Combine(run, "exit")))
            return int.TryParse(File.ReadAllText(Path.Combine(run, "exit")), out var code)
                ? (WorkerCondition.Exited, code)
                : (WorkerCondition.Lost, null);
        if (alive) return (WorkerCondition.Running, null);
        if (wake.OrphanedWorker is { } worker && ThreadLaneMachine.IsAlive(worker)) return (WorkerCondition.Running, null);
        if (shell is not null) return (WorkerCondition.Lost, null);

        if (now - wake.LaunchedAt < LaunchGrace) return (WorkerCondition.Starting, null);
        if (Directory.Exists(Path.Combine(run, "lock")))
            return now - wake.LaunchedAt < 2 * LaunchGrace ? (WorkerCondition.Starting, null) : (WorkerCondition.Lost, null);
        Directory.CreateDirectory(Path.Combine(run, "lock"));
        return (WorkerCondition.Lost, null);
    }

    private static ProcessIdentity? ReadIdentity(string path)
    {
        if (!File.Exists(path)) return null;
        var parts = File.ReadAllText(path).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts is [var pid, var start, var boot] && int.TryParse(pid, out var p) && long.TryParse(start, out var s)
            ? new ProcessIdentity(p, s, boot)
            : null;
    }

    /// <summary>Living workers in the state folder, whoever started them.</summary>
    public async Task<List<ListedWorker>> ListAsync(string binary, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await RunAsync(binary, ["thread", "list", "--state", state.Root, "--json"], ct));
        var boot = ThreadLaneMachine.BootId();
        var found = new List<ListedWorker>();
        foreach (var item in Items(document.RootElement, "threads", "workers"))
        {
            var threadId = ThreadLanePlatform.Text(item, "threadId") ?? ThreadLanePlatform.Text(item, "thread");
            // Skipping an entry that cannot be read would count a living worker as gone.
            if (!ThreadLaneNames.IsThreadId(threadId)
                || ThreadLanePlatform.Number(item, "generation") is not { } generation
                || ThreadLanePlatform.Number(item, "pid") is not { } pid)
                throw new InvalidDataException("vibecast listed a worker in an unknown format");

            // A pid from before a reboot, or one that has been reused since, is somebody else's
            // process. vibecast's own "alive" settles that; the start time does when it is silent.
            if ((ThreadLanePlatform.Text(item, "bootId") ?? boot) != boot || ThreadLaneMachine.StartTime(pid) is not { } started) continue;
            var alive = ThreadLanePlatform.Get(item, "alive")?.ValueKind;
            if (alive == JsonValueKind.False) continue;
            if (alive != JsonValueKind.True
                && long.TryParse(ThreadLanePlatform.Get(item, "startTime")?.ToString(), out var ticks) && ticks != started) continue;
            found.Add(new ListedWorker(threadId!, generation, new ProcessIdentity(pid, started, boot)));
        }
        return found;
    }

    public async Task<List<HostAgent>> ProbeAgentsAsync(string binary, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await RunAsync(binary, ["agents", "probe", "--json"], ct));
        return ReadAgents(document.RootElement);
    }

    internal static List<HostAgent> ReadAgents(JsonElement root) =>
        Items(root, "agents")
            .Where(a => ThreadLaneNames.IsSlug(ThreadLanePlatform.Text(a, "kind")))
            .Select(a => new HostAgent(
                ThreadLanePlatform.Text(a, "kind")!,
                ThreadLanePlatform.Text(a, "version"),
                ThreadLanePlatform.Get(a, "ready")?.ValueKind == JsonValueKind.True,
                ThreadLanePlatform.Text(a, "reason"),
                ThreadModels.Read(a)))
            .ToList();

    internal static IEnumerable<JsonElement> Items(JsonElement root, params string[] names)
    {
        var list = root.ValueKind == JsonValueKind.Array
            ? root
            : names.Select(n => ThreadLanePlatform.Get(root, n)).FirstOrDefault(e => e is not null);
        return list switch
        {
            { ValueKind: JsonValueKind.Array } array => array.EnumerateArray(),
            _ => throw new InvalidDataException("vibecast answered in an unknown format"),
        };
    }

    private async Task<string> RunAsync(string binary, string[] arguments, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CommandTimeout);
        var start = new ProcessStartInfo(binary, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var variable in RunnerOnlyVariables)
            start.Environment.Remove(variable);

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {binary}");
        process.StandardInput.Close();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"'vibecast {string.Join(' ', arguments[..2])}' ended with {process.ExitCode}: {(await errors).Trim()}");
            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"'vibecast {string.Join(' ', arguments[..2])}' did not answer within {CommandTimeout.TotalSeconds:0} s");
        }
    }
}
