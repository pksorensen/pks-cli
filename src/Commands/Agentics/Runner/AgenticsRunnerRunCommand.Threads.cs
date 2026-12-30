using System.Runtime.Versioning;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;

namespace PKS.Commands.Agentics.Runner;

/// <summary>
/// The thread side of an ordinary runner: a second loop beside the one that takes station jobs. It
/// has its own poll and its own limit, so neither can hold the other up.
/// See docs/agentics-thread-lane.md.
/// </summary>
public partial class AgenticsRunnerRunCommand
{
    /// <summary>A job may end with the agent's turn, and the next one finds the task's files again. The server only
    /// gives a thread's jobs to a runner that says so.</summary>
    internal const string ThreadTurnsCapability = "thread-turns:v1";

    internal const string MaxThreadsVariable = "PKS_THREADS_MAX";

    /// <summary>Why this runner has no thread side, or null.</summary>
    internal static string? RefuseThreads(AgenticsRunnerRegistration registration, bool hasContainers, bool hasJobTokens, int max) =>
        !OperatingSystem.IsLinux() ? "threads need Linux"
        // All projects of a sponsor share one agent login, and with it each other's conversations.
        : !string.IsNullOrWhiteSpace(registration.Sponsor) ? "a sponsored runner has no threads"
        : !hasContainers ? "threads need containers"
        // Without a token of its own a container is answered as the person who runs the runner.
        : !hasJobTokens ? "threads need job tokens"
        : max == 0 ? $"{MaxThreadsVariable} is 0" : null;

    internal static int MaxThreads(string? value) =>
        int.TryParse(value, out var max) && max >= 0 ? max : ThreadLanePolicy.DefaultAwakeLimit;

    /// <summary>Null until the daemon takes thread turns beside its other jobs.</summary>
    private ThreadTurnSlots? _threadTurns;

    /// <summary>
    /// Takes the thread turns, several at a time. A turn lasts as long as its agent works or waits for
    /// an answer, so in the loop that takes one job at a time a single thread held up all the others.
    /// </summary>
    private async Task RunThreadTurnsAsync(
        AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer credentialServer,
        string? chatLlmBackendUrl, string chatLlmModelId, CancellationToken ct)
    {
        var turns = _threadTurns!;
        await PollUntilStoppedAsync(
            async () =>
            {
                if (turns.IsFull || !(await _capabilityProbe.GetStatusAsync(ct)).DockerAvailable) return;
                var capabilities = await ComputeCapabilitiesAsync(
                    inProcess: false, chatLlmBackendUrl, chatLlmModelId, ct, registration.Profile?.Capabilities,
                    spawnEnabled: true, mcpConfigPath: settings.McpConfig);
                foreach (var job in await PollForJobsAsync(registration, capabilities, ct))
                {
                    if (!job.IsThreadTurn || !turns.TryTake(job.Id, job.AgentDef?.TaskId)) continue;
                    TrackRunningJob(Task.Run(() => RunThreadTurnAsync(registration, job, settings, credentialServer, ct)));
                }
            },
            ex => _console.MarkupLine($"[red]Polling error (threads):[/] {ex.Message.EscapeMarkup()}"),
            TimeSpan.FromSeconds(settings.PollingInterval), ct);
    }

    private async Task RunThreadTurnAsync(
        AgenticsRunnerRegistration registration, RunnerJob job, Settings settings, GitCredentialServer credentialServer, CancellationToken ct)
    {
        try
        {
            _console.MarkupLine($"[green]Job received:[/] {job.Id.EscapeMarkup()} (thread)");
            System.Diagnostics.ActivityContext parent = default;
            if (!string.IsNullOrEmpty(job.AgentDef?.Traceparent))
                System.Diagnostics.ActivityContext.TryParse(job.AgentDef.Traceparent, null, isRemote: true, out parent);
            using var activity = _activitySource.StartActivity("runner.execute_job", System.Diagnostics.ActivityKind.Consumer, parent);
            activity?.SetTag("agentics.job_id", job.Id);
            activity?.SetTag("agentics.task_id", job.AgentDef?.TaskId);
            activity?.SetTag("agentics.assembly_line_id", job.AgentDef?.AssemblyLineId);
            activity?.SetTag("agentics.mode", "thread");
            await ExecuteSpawnModeAsync(registration, job, settings, credentialServer, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Its note is still there, so the next poll reports the job as ended.
            _console.MarkupLine($"[red]Thread job failed:[/] {job.Id.EscapeMarkup()} {ex.Message.EscapeMarkup()}");
        }
        finally
        {
            _threadTurns!.Release(job.Id);
        }
    }

    /// <summary>Never throws: the runner's own jobs matter more than its threads. When it is stopped it
    /// leaves the workers alone; the next runner finds them again.</summary>
    private async Task RunThreadsAsync(AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer? credentialServer, CancellationToken ct)
    {
        void Log(string message) => _console.Profile.Out.Writer.WriteLine($"{DateTime.Now:HH:mm:ss} threads: {message}");
        var max = MaxThreads(Environment.GetEnvironmentVariable(MaxThreadsVariable));
        if (!OperatingSystem.IsLinux() || RefuseThreads(registration, credentialServer != null, _jobTokens != null, max) is not null) return;

        string? told = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunThreadLaneAsync(registration, settings, credentialServer!, max, Log, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // Most often the runner before this one, which can take its time to stop and holds
                // the state folder until then.
                if (told != ex.Message) Log($"trying again until it works: {told = ex.Message}");
                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(10), ct));
            }
        }
    }

    [SupportedOSPlatform("linux")]
    private async Task RunThreadLaneAsync(
        AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer credentialServer, int max, Action<string> log, CancellationToken ct)
    {
        // By project and not by registration: a runner that is registered anew is still the same machine.
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pks-cli", "threads",
            ClaudeCredentialVolumes.Sanitize($"{new Uri(registration.Server).Host}-{registration.Owner}-{registration.Project}"));
        using var state = ThreadLaneState.Open(root);
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = Timeout.InfiniteTimeSpan };

        var setup = new ThreadContainerSetup(this, registration, settings, credentialServer);
        var policy = new ThreadLanePolicy
        {
            Name = Environment.MachineName,
            Projects = [$"{registration.Owner}/{registration.Project}"],
            Workspaces = new() { ["project"] = new() { Folder = setup.Folder, Label = $"{registration.Owner}/{registration.Project}" } },
            Agents = ["claude"],
            AwakeLimit = max,
            AnyPerson = true,
            FoldersElsewhere = true,
        };
        var lane = new ThreadLane(state, new ThreadLanePlatform(http), "", null, null, _ => Task.FromResult<string?>(null), log,
            runner: new ThreadRunner(registration, policy, new ThreadContainerWorkers(state, setup, log),
                source => RefuseThreadSource(source, credentialServer.ActsAsGitHubApp))
            {
                WorkerServer = new UriBuilder(registration.Server) { Host = ResolveContainerServer(registration).HostForContainer }.Uri.GetLeftPart(UriPartial.Authority),
            });
        await lane.RunAsync(TimeSpan.FromSeconds(3), ct);
    }

    /// <summary>
    /// A thread is long-lived and takes free-form input, so it only gets access to its own
    /// repository. For one on GitHub that takes a GitHub App; the alternative is the token of the
    /// person who runs the runner, which opens everything they can reach.
    /// </summary>
    internal static string? RefuseThreadSource(string source, bool actsAsGitHubApp) => source switch
    {
        "hosted" => null,
        "external" => actsAsGitHubApp ? null : "the project's code is on GitHub, and this runner has no GitHub App for it",
        _ => "the project has no repository",
    };

    [SupportedOSPlatform("linux")]
    private sealed class ThreadContainerSetup(
        AgenticsRunnerRunCommand runner, AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer credentials) : IThreadContainerSetup
    {
        // Project scope whatever the project's setting says: a thread belongs to no task, and a
        // volume for the whole runner would show projects each other's conversations.
        private readonly string _claudeVolume = ClaudeCredentialVolumes.ResolveVolumeName(registration.Owner, registration.Project, null, "project");

        public string Folder => $"/workspaces/{registration.Project}";

        private RunnerJob Job(string id, ThreadRepository repository) => new()
        {
            Id = id,
            ProjectName = registration.Project,
            AgentDefinition = new() { Repository = repository.Url, Branch = repository.Branch, DevcontainerTemplate = repository.Template },
        };

        public string? Admit(string jobId, ThreadRepository repository)
        {
            // A repository of our own: its token and no other. Bound, so that a request without a
            // job token is not answered with the GitHub token of whoever runs this.
            if (!IsGitHubRepository(repository.Url))
            {
                credentials.RegisterBoundJob(jobId);
                credentials.RegisterJobRepositoryCredential(jobId, repository.PushUrl ?? repository.Url, repository.Token);
            }
            return runner.MintJobToken(Job(jobId, repository), registration);
        }

        public void Dismiss(string jobId) => credentials.ForgetJob(jobId);

        public async Task<(string ContainerId, string? User)> CreateAsync(
            string threadId, ThreadRepository repository, Dictionary<string, string> labels, string? jobToken, Action<string> log)
        {
            var job = Job(threadId, repository);
            var gitToken = IsGitHubRepository(repository.Url)
                ? credentials.ActsAsGitHubApp
                    ? await runner.ResolveJobGitTokenAsync(job, credentials, CancellationToken.None)
                    : throw new InvalidOperationException("this runner has no GitHub App for the project's repository")
                : SecretValue.None;

            var options = BuildSpawnOptions(job, credentials.SocketPath, registration, gitToken, jobToken);
            options.VolumeName = ThreadVolumes.NameFor(threadId);
            options.VolumeLabels = labels;
            options.PersistentVolume = true;
            options.IdLabels = labels;
            options.ClaudeCredentialVolumeName = _claudeVolume;

            var last = "";
            var result = await runner._spawnerService.SpawnLocalAsync(options, message =>
            {
                if (message != last) log(last = message);
            });
            foreach (var warning in result.Warnings) log(warning);
            if (!result.Success || result.ContainerId is null)
                throw new InvalidOperationException($"{result.Message} {string.Join("; ", result.Errors)}".Trim());
            return (result.ContainerId, string.IsNullOrWhiteSpace(result.RemoteUser) ? null : result.RemoteUser);
        }

        public async Task EquipAsync(string containerId, string user, string? jobToken)
        {
            await runner.InstallGitCredentialHelperAsync(containerId, user, jobToken);
            // Only what is missing: the agent may have been told to commit as somebody else.
            foreach (var (key, value) in new[]
            {
                ("user.name", settings.GitUserName ?? DefaultGitUserName), ("user.email", settings.GitUserEmail ?? DefaultGitUserEmail),
            })
                await runner._spawnerService.ExecInContainerAsync(containerId,
                    $"git config --global {key} >/dev/null || git config --global {key} {ShellSingleQuote(value)}", timeoutSeconds: 15, user: user);
            await runner.SeedWorkspaceTrustAsync(containerId, Folder, user, CancellationToken.None);
        }

        public async Task<bool> IsSignedInAsync(CancellationToken ct)
        {
            // Looked at first, because a run would make a volume that does not exist.
            var volume = await RunCaptureAsync("docker", ["volume", "inspect", _claudeVolume], ct);
            if (volume.ExitCode != 0)
                return volume.Stderr.Contains("no such volume", StringComparison.OrdinalIgnoreCase) ? false : throw Unknown(volume.Stderr);
            var look = await RunCaptureAsync("docker",
                ["run", "--rm", "--network", "none", "-v", $"{_claudeVolume}:/c:ro", "--entrypoint", "test", RunnerReaperParsing.WorkProbeImage,
                    "-s", "/c/.credentials.json"], ct);
            // Anything but the answer of test itself comes from docker, and is no word about the login.
            return look.ExitCode switch { 0 => true, 1 => false, _ => throw Unknown(look.Stderr) };

            static IOException Unknown(string trouble) => new($"could not look for the login: {trouble}");
        }
    }
}
