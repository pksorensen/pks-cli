using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>What is remembered about a thread's container. A class and not a record, so that no log
/// line can print the token.</summary>
public sealed class ThreadContainer
{
    public string ThreadId { get; set; } = "";
    public string ContainerId { get; set; } = "";
    public string User { get; set; } = "";
    public string Home { get; set; } = "";
    public string Folder { get; set; } = "";

    /// <summary>The binary's path in the container.</summary>
    public string Vibecast { get; set; } = "";

    /// <summary>Kept because a new runner must be able to give an awake thread its git access back.
    /// The platform only names the repository for a wake that is still queued.</summary>
    public ThreadRepository? Repository { get; set; }

    /// <summary>The thread is archived and its container has been stopped.</summary>
    public bool Archived { get; set; }
}

/// <summary>What the ordinary runner does for a thread's container, the way it does it for a job's.</summary>
public interface IThreadContainerSetup
{
    /// <summary>The project's folder in every one of its threads' containers.</summary>
    string Folder { get; }

    /// <summary>Makes the container, and its volume with the clone when that is not there yet.</summary>
    /// <returns>The container and the user the agent runs as, when that is known.</returns>
    Task<(string ContainerId, string? User)> CreateAsync(
        string threadId, ThreadRepository repository, Dictionary<string, string> labels, string? jobToken, Action<string> log);

    /// <summary>Lets the job use its own repository, and nothing else. The answer is what it shows for that.</summary>
    string? Admit(string jobId, ThreadRepository repository);
    void Dismiss(string jobId);

    /// <summary>The name of the folder on this machine a container for this repository gets its git
    /// access from, or null when it does not matter.</summary>
    string? CredentialFolder(ThreadRepository repository) => null;

    /// <summary>Puts the git helper with this job's token, and the folder's trust, in the container.</summary>
    Task EquipAsync(string containerId, string user, string? jobToken);

    /// <summary>Whether somebody has signed the agent in for this project.</summary>
    Task<bool> IsSignedInAsync(CancellationToken ct);

    /// <summary>What is known about codex. It works through a login of the runner and is installed when
    /// it is needed, so a container cannot tell. Null when there is nothing to say.</summary>
    Task<HostAgent?> ProbeCodexAsync(CancellationToken ct) => Task.FromResult<HostAgent?>(null);
}

/// <summary>
/// One container and one volume per thread, on the runner's own docker. A worker belongs to its
/// container and not to the runner, so it goes on when the runner is restarted or replaced.
///
/// Process ids and files are the container's, so everything about a worker is asked for in there.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ThreadContainerWorkers(
    ThreadLaneState state, IThreadContainerSetup setup, Action<string> log, Func<DateTimeOffset>? clock = null) : IThreadMachine
{
    /// <summary>The first released version with every command the lane uses that has been tried with it.
    /// Set by scripts/pin-vibecast.sh, which also writes the list of models that belongs to it.</summary>
    public const string VibecastVersion = "0.1.44";

    private const string PrivateFolder = ThreadVolumes.PrivateFolder;

    /// <summary>Waits between attempts to make a workspace. After the last one the wake is given up.</summary>
    internal static readonly TimeSpan[] RetryAfter = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    /// <summary>How long a workspace that was found ready is trusted without looking again.</summary>
    private static readonly TimeSpan ReadyFor = TimeSpan.FromMinutes(1);

    /// <summary>The job token in the git helper is good for 24 hours, a thread can be awake for longer.</summary>
    private static readonly TimeSpan EquipInterval = TimeSpan.FromHours(12);

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CreateTimeout = TimeSpan.FromMinutes(45);

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ThreadContainer> _places = new(state.LoadPlaces().ToDictionary(p => p.ThreadId));
    private readonly Dictionary<string, Preparation> _preparations = new();
    private readonly Dictionary<string, DateTimeOffset> _equipAt = new();

    /// <summary>Builds are heavy on the machine that also runs the jobs.</summary>
    private readonly SemaphoreSlim _creating = new(1);

    private sealed class Preparation(string jobId)
    {
        public readonly string JobId = jobId;
        public Task Work = Task.CompletedTask;
        public DateTimeOffset DoneAt;
        public int Failures;
    }

    public string StateDir => $"{PrivateFolder}/state";

    /// <summary>Replaced in tests, so that they do not change with the pin.</summary>
    internal IReadOnlyDictionary<string, JsonElement> Pinned { get; init; } = ThreadModels.Pinned;

    /// <summary>Prints the path of the binary. Replaced in tests, which have no network.</summary>
    internal string InstallScript { get; init; } = $$"""
        dir={{PrivateFolder}}/vibecast-{{VibecastVersion}}
        found() { ls "$dir"/node_modules/@agentics-live/*/bin/vibecast 2>/dev/null | head -n 1; }
        if [ ! -e "$dir/complete" ]; then
          command -v npm >/dev/null || { echo "npm is missing" >&2; exit 1; }
          npm install --prefix "$dir" --no-audit --no-fund --loglevel error vibecast@{{VibecastVersion}} >&2 || exit 1
          [ -n "$(found)" ] || { echo "the vibecast package has no program for this machine" >&2; exit 1; }
          touch "$dir/complete"
        fi
        found
        """;

    // ── Making a workspace ──────────────────────────────────────────────────

    public int Preparing(string exceptThreadId) => _preparations.Count(p => p.Key != exceptThreadId && !p.Value.Work.IsCompleted);

    public (ThreadPlace Place, string? Reason) Prepare(QueuedWake wake)
    {
        if (wake.Repository is not { } repository) return (ThreadPlace.Waiting, "the platform has not said where the code is");

        if (!_preparations.TryGetValue(wake.ThreadId, out var preparation) || preparation.JobId != wake.JobId)
        {
            if (preparation is not null)
            {
                if (!preparation.Work.IsCompleted) return (ThreadPlace.Waiting, "an earlier wake's workspace is still being prepared");
                setup.Dismiss(preparation.JobId);
            }
            _preparations[wake.ThreadId] = preparation = new Preparation(wake.JobId);
            Begin();
        }
        else if (preparation.Work.IsCompletedSuccessfully && _now() - preparation.DoneAt > ReadyFor)
        {
            Begin();
        }

        if (!preparation.Work.IsCompleted) return (ThreadPlace.Waiting, "its workspace is being prepared");
        if (preparation.Work.IsCompletedSuccessfully) return (ThreadPlace.Ready, null);

        var trouble = preparation.Work.Exception?.GetBaseException().Message ?? "stopped";
        if (preparation.Failures > RetryAfter.Length) return (ThreadPlace.Failed, $"its workspace cannot be made: {trouble}");
        if (_now() < preparation.DoneAt + RetryAfter[preparation.Failures - 1])
            return (ThreadPlace.Waiting, $"its workspace could not be made, trying again: {trouble}");
        Begin();
        return (ThreadPlace.Waiting, "its workspace is being prepared");

        void Begin()
        {
            var current = preparation;
            current.Work = Task.Run(async () =>
            {
                try
                {
                    await PrepareAsync(wake.ThreadId, wake.JobId, repository);
                }
                catch
                {
                    current.Failures++;
                    throw;
                }
                finally
                {
                    current.DoneAt = _now();
                }
            });
        }
    }

    private async Task PrepareAsync(string threadId, string jobId, ThreadRepository repository)
    {
        var jobToken = setup.Admit(jobId, repository);
        _places.TryGetValue(threadId, out var known);
        var (containerId, user) = (await FindAsync(threadId), known?.User);
        if (containerId is not null && await IsConnectedElsewhereAsync(containerId, setup.CredentialFolder(repository)))
        {
            // What it is connected to was decided when it was made. The volume has the clone and the
            // thread's own files, so only the container is made again.
            log($"{threadId}: its git access has changed, so its container is made again");
            await DockerAsync(["rm", "-f", containerId]);
            containerId = null;
        }
        if (containerId is null)
        {
            await _creating.WaitAsync();
            try
            {
                log($"{threadId}: making its container");
                (containerId, user) = await setup.CreateAsync(threadId, repository, new Dictionary<string, string>
                {
                    [ThreadVolumes.Label] = threadId,
                    [ThreadVolumes.HostLabel] = state.Host.HostId,
                }, jobToken, message => log($"{threadId}: {message}")).WaitAsync(CreateTimeout);
            }
            finally
            {
                _creating.Release();
            }
        }

        // Harmless when it runs already. After a restart of the machine it does not.
        await DockerAsync(["start", containerId]);

        // The agent's user is who owns the clone, and its private folder must be made by root.
        var facts = (await RootAsync(containerId, """
            user=${1:-$(stat -c %U "$2")} && id "$user" >/dev/null && mkdir -p "$3/state" "$3/specs" "$3/runs" &&
            chown "$user" "$3" "$3/state" "$3/specs" "$3/runs" && chmod 700 "$3" && echo "$user" && getent passwd "$user" | cut -d: -f6
            """, user ?? "", setup.Folder, PrivateFolder)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (facts is not [var owner, var home]) throw new InvalidOperationException("cannot tell which user the agent runs as");

        var place = new ThreadContainer
        {
            ThreadId = threadId,
            ContainerId = containerId,
            User = owner,
            Home = home,
            Folder = setup.Folder,
            Repository = repository,
            Vibecast = known?.Vibecast ?? "",
        };
        var missing = (await UserAsync(place, "for tool in tmux git claude; do command -v $tool >/dev/null || echo $tool; done"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (missing.Length > 0) throw new InvalidOperationException($"the project's devcontainer has no {string.Join(", ", missing)}");

        place.Vibecast = (await RunAsync([.. As(place, "-i"), "sh", "-c", InstallScript], null, TimeSpan.FromMinutes(5), default)).Trim();
        if (!place.Vibecast.StartsWith('/')) throw new InvalidOperationException("could not install vibecast in the container");

        await setup.EquipAsync(containerId, place.User, jobToken);
        lock (_equipAt) _equipAt[jobId] = _now() + EquipInterval;
        _places[threadId] = place;
        state.Save(place);
    }

    private static async Task<bool> IsConnectedElsewhereAsync(string containerId, string? folder) =>
        folder is not null && IsConnectedElsewhere(
            await DockerAsync(["inspect", "--type", "container", "-f", "{{range .Mounts}}{{println .Source}}{{end}}", containerId]), folder);

    /// <param name="sources">What is mounted in the container, one path on each line.</param>
    internal static bool IsConnectedElsewhere(string sources, string folder) =>
        sources.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => Path.GetFileName(s.Trim()))
            .Any(name => name.StartsWith(GitCredentialServer.FolderPrefix, StringComparison.Ordinal) && name != folder);

    private async Task<string?> FindAsync(string threadId)
    {
        var found = (await DockerAsync(["ps", "-aq", "--no-trunc", "--filter", $"label={ThreadVolumes.Label}={threadId}"]))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Which of two holds the agent is not for a guess.
        return found.Length > 1 ? throw new InvalidOperationException("the thread has more than one container") : found.FirstOrDefault();
    }

    public void Release(ThreadWakeRecord wake)
    {
        setup.Dismiss(wake.JobId);
        lock (_equipAt) _equipAt.Remove(wake.JobId);
        if (_preparations.TryGetValue(wake.ThreadId, out var preparation) && preparation.JobId == wake.JobId)
            _preparations.Remove(wake.ThreadId);
    }

    /// <summary>Gives awake threads their git access: again after a restart of the runner, whose
    /// lists and keys are only in memory, and again before the token runs out.</summary>
    public async Task TendAsync(IReadOnlyList<ThreadWakeRecord> awake, CancellationToken ct)
    {
        // A wake that was withdrawn while its workspace was being made.
        foreach (var (threadId, preparation) in _preparations.ToList())
            if (preparation.Work.IsCompleted && _now() - preparation.DoneAt > TimeSpan.FromHours(1) && awake.All(w => w.JobId != preparation.JobId))
            {
                setup.Dismiss(preparation.JobId);
                _preparations.Remove(threadId);
            }

        foreach (var wake in awake)
        {
            lock (_equipAt)
            {
                if (_equipAt.TryGetValue(wake.JobId, out var at) && _now() < at) continue;
                _equipAt[wake.JobId] = _now().AddMinutes(1);
            }
            if (!_places.TryGetValue(wake.ThreadId, out var place) || place.Repository is not { } repository) continue;
            try
            {
                await setup.EquipAsync(place.ContainerId, place.User, setup.Admit(wake.JobId, repository));
                lock (_equipAt) _equipAt[wake.JobId] = _now() + EquipInterval;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"{wake.Key}: could not renew its git access: {ex.Message}");
            }
        }
    }

    /// <summary>Stops the containers of archived threads. Nothing is removed: the volume may hold work
    /// that was never pushed.</summary>
    public async Task ArchivedAsync(IReadOnlyCollection<string> threadIds, IReadOnlyList<ThreadWakeRecord> awake, CancellationToken ct)
    {
        foreach (var threadId in threadIds)
        {
            if (!_places.TryGetValue(threadId, out var place) || place.Archived || awake.Any(w => w.ThreadId == threadId)) continue;
            try
            {
                if (await FindAsync(threadId) is { } containerId) await DockerAsync(["stop", containerId]);
                place.Archived = true;
                state.Save(place);
                log($"{threadId}: archived; its container is stopped and the volume {ThreadVolumes.NameFor(threadId)} is kept");
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                log($"{threadId}: archived, but its container could not be stopped: {ex.Message}");
            }
        }
    }

    // ── Workers ─────────────────────────────────────────────────────────────

    public async Task<string> BootAsync(ThreadWakeRecord wake)
    {
        if (!_places.TryGetValue(wake.ThreadId, out var place)) return "no container";
        string answer;
        try
        {
            answer = (await DockerAsync(["inspect", "--type", "container", "-f", "{{.State.Running}} {{.State.StartedAt}}", place.ContainerId])).Trim();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("no such container", StringComparison.OrdinalIgnoreCase))
        {
            return "no container";
        }
        return answer.StartsWith("true ", StringComparison.Ordinal) ? $"{place.ContainerId[..12]} {answer[5..]}" : "container stopped";
    }

    private static string RunDir(ThreadWakeRecord wake) => $"{PrivateFolder}/runs/{wake.Key}.{wake.Attempt}";
    private static string SpecPath(ThreadWakeRecord wake) => $"{PrivateFolder}/specs/{wake.Key}.json";

    public async Task LaunchAsync(ThreadWakeRecord wake)
    {
        var place = Place(wake);
        await RunAsync([.. As(place, "-i"), "sh", "-c", "umask 077; mkdir -p \"$1\" && cat >\"$2.tmp\" && mv \"$2.tmp\" \"$2\"", "sh", RunDir(wake), SpecPath(wake)],
            await File.ReadAllTextAsync(state.SpecPath(wake)), CommandTimeout, default);
        await RunAsync([.. As(place, "-d"), "sh", "-c", UserPath + ThreadWorkers.Shell + "\nrm -f \"$spec\"",
            "pks-thread", RunDir(wake), place.Vibecast, SpecPath(wake)], null, CommandTimeout, default);
    }

    // Reads the pid before the exit code: the other way round, a worker that ends in between would
    // look as if it had vanished without one. Field 22 of stat is the start time; the name in field 2
    // may hold anything, so counting starts after its closing parenthesis.
    private const string LookScript = """
        run=$1
        same() { [ -n "$1" ] && line=$(cat "/proc/$1/stat" 2>/dev/null) || return 1
          set -- "$2" ${line##*) }; [ "$2" != Z ] && [ "$2" != X ] && [ "${21}" = "$1" ]; }
        pid=; start=; shell=none
        [ -f "$run/pid" ] && read -r pid start boot <"$run/pid"
        if [ -n "$pid" ]; then if same "$pid" "$start"; then shell=alive; else shell=dead; fi; fi
        if [ -f "$run/exit" ]; then echo "exit $(cat "$run/exit")"
        elif [ $shell = alive ] || same "$2" "$3"; then echo alive
        elif [ $shell = dead ]; then echo dead
        elif [ -d "$run/lock" ]; then echo locked
        elif [ "$4" = late ]; then mkdir "$run/lock" 2>/dev/null && echo dead || echo locked
        else echo nothing; fi
        """;

    public async Task<(WorkerCondition Condition, int? ExitCode)> InspectAsync(ThreadWakeRecord wake, DateTimeOffset now)
    {
        // A new start of the container has new processes under old numbers, and a stopped one answers nothing.
        if (await BootAsync(wake) != wake.BootId) return (WorkerCondition.Lost, null);

        var age = now - wake.LaunchedAt;
        var answer = (await UserAsync(Place(wake), LookScript, RunDir(wake),
            wake.OrphanedWorker?.Pid.ToString() ?? "", wake.OrphanedWorker?.StartTime.ToString() ?? "",
            age < ThreadWorkers.LaunchGrace ? "early" : "late")).Trim();
        return answer.Split(' ') switch
        {
            ["exit", var code] when int.TryParse(code, out var number) => (WorkerCondition.Exited, number),
            ["exit", ..] or ["dead"] => (WorkerCondition.Lost, null),
            ["alive"] => (WorkerCondition.Running, null),
            ["nothing"] => (WorkerCondition.Starting, null),
            ["locked"] => (age < 2 * ThreadWorkers.LaunchGrace ? WorkerCondition.Starting : WorkerCondition.Lost, null),
            _ => throw new InvalidOperationException($"unexpected answer from the container: {answer}"),
        };
    }

    public async Task<List<ListedWorker>> ListAsync(string binary, CancellationToken ct)
    {
        var found = new List<ListedWorker>();
        foreach (var place in await RunningAsync(ct))
        {
            using var document = JsonDocument.Parse(await UserAsync(place, "exec \"$1\" thread list --state \"$2\" --json", place.Vibecast, StateDir));
            foreach (var item in ThreadWorkers.Items(document.RootElement, "threads", "workers"))
            {
                if (ThreadLanePlatform.Get(item, "alive")?.ValueKind == JsonValueKind.False) continue;
                // Skipping an entry that cannot be read would count a living worker as gone.
                if (ThreadLanePlatform.Text(item, "threadId") is not { } threadId || !ThreadLaneNames.IsThreadId(threadId)
                    || ThreadLanePlatform.Number(item, "generation") is not { } generation
                    || ThreadLanePlatform.Number(item, "pid") is not { } pid
                    || !long.TryParse(ThreadLanePlatform.Get(item, "startTime")?.ToString(), out var started))
                    throw new InvalidDataException("vibecast listed a worker in an unknown format");
                found.Add(new ListedWorker(threadId, generation, new ProcessIdentity(pid, started, "")));
            }
        }
        return found;
    }

    /// <summary>Asked in a thread's container when there is one. Before that, all that can be known is
    /// whether the project has a login, and which models the pinned vibecast has.</summary>
    public async Task<List<HostAgent>> ProbeAgentsAsync(string binary, CancellationToken ct)
    {
        var agents = await ProbeContainerAgentsAsync(ct);
        if (await setup.ProbeCodexAsync(ct) is not { } codex) return agents;
        return [.. agents.Where(a => a.Kind != codex.Kind), codex];
    }

    private async Task<List<HostAgent>> ProbeContainerAgentsAsync(CancellationToken ct)
    {
        if ((await RunningAsync(ct)).FirstOrDefault() is { } place)
        {
            using var document = JsonDocument.Parse(await UserAsync(place, "exec \"$1\" agents probe --json", place.Vibecast));
            return ThreadModels.Complete(ThreadWorkers.ReadAgents(document.RootElement), Pinned);
        }
        var signedIn = await setup.IsSignedInAsync(ct);
        return ThreadModels.Complete([new HostAgent("claude", null, signedIn, signedIn ? null : "Claude is not signed in on this runner")], Pinned);
    }

    private async Task<List<ThreadContainer>> RunningAsync(CancellationToken ct)
    {
        if (_places.IsEmpty) return [];
        var running = (await RunAsync(["ps", "-q", "--no-trunc", "--filter", $"label={ThreadVolumes.HostLabel}={state.Host.HostId}"], null, CommandTimeout, ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        return _places.Values.Where(p => p.Vibecast != "" && running.Contains(p.ContainerId)).ToList();
    }

    private ThreadContainer Place(ThreadWakeRecord wake) =>
        _places.TryGetValue(wake.ThreadId, out var place) ? place : throw new InvalidOperationException("the thread has no container");

    // ── docker ──────────────────────────────────────────────────────────────

    private const string UserPath = "export PATH=\"$HOME/.local/bin:$PATH\"\n";

    /// <summary>What a login shell and the runner's own start script would have set. <c>docker exec</c> sets none of it.</summary>
    private static string[] As(ThreadContainer place, string mode) =>
        ["exec", mode, "-u", place.User, "-w", place.Folder, "-e", $"HOME={place.Home}", "-e", $"USER={place.User}",
            "-e", "SHELL=/bin/sh", "-e", "LANG=C.UTF-8", "-e", "LC_ALL=C.UTF-8",
            "-e", $"CLAUDE_CONFIG_DIR={ClaudeCredentialVolumes.MountTarget}", place.ContainerId];

    private Task<string> UserAsync(ThreadContainer place, string script, params string[] arguments) =>
        RunAsync([.. As(place, "-i"), "sh", "-c", UserPath + script, "sh", .. arguments], null, CommandTimeout, default);

    private static Task<string> RootAsync(string containerId, string script, params string[] arguments) =>
        RunAsync(["exec", "-u", "root", containerId, "sh", "-c", script, "sh", .. arguments], null, CommandTimeout, default);

    private static Task<string> DockerAsync(string[] arguments) => RunAsync(arguments, null, CommandTimeout, default);

    private static async Task<string> RunAsync(string[] arguments, string? input, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var start = new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start docker");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode == 0) return await output;
            var trouble = (await errors).Trim();
            throw new InvalidOperationException($"docker {arguments[0]} ended with {process.ExitCode}: {(trouble.Length > 500 ? trouble[^500..] : trouble)}");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"docker {arguments[0]} did not answer within {timeout.TotalSeconds:0} s");
        }
    }
}
