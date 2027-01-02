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
                    spawnEnabled: true, mcpConfigPath: settings.McpConfig,
                    threadsUseGitHubApp: ThreadsUseGitHubApp(credentialServer, registration));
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

        var setup = ThreadSetup(registration, settings, credentialServer);
        var policy = new ThreadLanePolicy
        {
            Name = Environment.MachineName,
            Projects = [$"{registration.Owner}/{registration.Project}"],
            Workspaces = new() { ["project"] = new() { Folder = setup.Folder, Label = $"{registration.Owner}/{registration.Project}" } },
            Agents = ["claude", "codex"],
            AwakeLimit = max,
            AnyPerson = true,
            FoldersElsewhere = true,
        };
        var lane = new ThreadLane(state, new ThreadLanePlatform(http) { UsesGitHubApp = ThreadsUseGitHubApp(credentialServer, registration) }, "", null, null, _ => Task.FromResult<string?>(null), log,
            runner: new ThreadRunner(registration, policy, new ThreadContainerWorkers(state, setup, log),
                source => RefuseThreadSource(source, credentialServer.ActsAsGitHubApp, registration, _ownAppProblem))
            {
                WorkerServer = new UriBuilder(registration.Server) { Host = ResolveContainerServer(registration).HostForContainer }.Uri.GetLeftPart(UriPartial.Authority),
            });
        await lane.RunAsync(TimeSpan.FromSeconds(3), ct);
    }

    /// <summary>
    /// A runner that is set to its own GitHub App never lends its threads the login its jobs use,
    /// so without the App it has no threads for a project on GitHub.
    /// </summary>
    /// <param name="ownAppProblem">What is wrong with the App of its own, or null when it works.</param>
    internal static string? RefuseThreadSource(
        string source, bool actsAsGitHubApp, AgenticsRunnerRegistration registration, string? ownAppProblem = ThreadGitHubAccess.NoApp) => source switch
        {
            "hosted" => null,
            "external" => actsAsGitHubApp || ownAppProblem is null || !ThreadGitHubAccess.IsOwnApp(registration)
                ? null : ThreadGitHubAccess.Refusal(registration, ownAppProblem),
            _ => "the project has no repository",
        };

    private readonly MachineGitHubApps? _machineApps;
    private readonly GitHub.GitHubAppGuide? _appGuide;

    /// <summary>
    /// Answers threads with the runner owner's own App. A server beside the one the jobs use, so that
    /// a thread is never connected to one that has the login. Null when threads share the login, and
    /// when the whole runner is an App.
    /// </summary>
    internal GitCredentialServer? _threadGitHub;

    /// <summary>
    /// Answers threads whose repository is not on GitHub: that repository's token and never a GitHub
    /// identity, also while they sleep. Their containers are the ones that are connected to it.
    /// </summary>
    internal GitCredentialServer? _hostedThreads;

    /// <summary>
    /// Whether the project can have threads that are not given the login its jobs use. Only one that is
    /// known to be on GitHub, with threads that share the login, has none.
    /// </summary>
    internal static bool MayHaveThreadsWithoutTheLogin(AgenticsRunnerRegistration registration, bool requiresGitHub, string? gitUrl) =>
        ThreadGitHubAccess.IsOwnApp(registration) || !requiresGitHub || !IsGitHubRepository(gitUrl);

    /// <summary>Why the App of its own has no token for the project's repository, or null. Looked at again every minute.</summary>
    private volatile string? _ownAppProblem = ThreadGitHubAccess.NoApp;

    private static readonly TimeSpan OwnAppCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>Follows the choice in <see cref="ThreadGitHubAccess"/>, which is final when the runner's setup is over.</summary>
    internal async Task UseThreadGitHubChoiceAsync(
        AgenticsRunnerRegistration registration, GitCredentialServer credentialServer, bool requiresGitHub, string? gitUrl, bool verbose, CancellationToken ct)
    {
        var threads = RefuseThreads(registration, hasContainers: true, _jobTokens != null,
            MaxThreads(Environment.GetEnvironmentVariable(MaxThreadsVariable))) is null;
        var ownApp = !credentialServer.ActsAsGitHubApp && ThreadGitHubAccess.IsOwnApp(registration);
        credentialServer.RefuseGitHubWithoutJobToken = MayHaveThreadsWithoutTheLogin(registration, requiresGitHub, gitUrl);
        var logPath = CredentialLogPath();
        _hostedThreads = new GitCredentialServer(_githubAuth, $"{registration.Id}-hosted", message => AppendCredentialLog(logPath, message),
            _jobTokens, typeSafe: _typeSafe)
        { NeverGitHub = true };
        await _hostedThreads.StartAsync();
        if (ownApp && threads && _machineApps != null)
        {
            _threadGitHub = new GitCredentialServer(_githubAuth, $"{registration.Id}-threads", message => AppendCredentialLog(logPath, message),
                _jobTokens, appTokens: _machineApps, typeSafe: _typeSafe)
            { EnforceEntitlement = true };
            await _threadGitHub.StartAsync();
            if (requiresGitHub)
            {
                _ownAppProblem = await FindOwnAppProblemAsync(gitUrl, ct);
                _ = WatchOwnAppAsync(gitUrl, verbose, ct);
            }
        }
        if (requiresGitHub && threads)
            DisplayInfo(DescribeThreadGitHubAccess(credentialServer.ActsAsGitHubApp, registration, _ownAppProblem).EscapeMarkup());
    }

    /// <summary>Lets threads go on by themselves when somebody finishes the App, or gives it the repository.</summary>
    private async Task WatchOwnAppAsync(string? gitUrl, bool verbose, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.WhenAny(Task.Delay(OwnAppCheckInterval, ct));
            try
            {
                var problem = await FindOwnAppProblemAsync(gitUrl, ct);
                // No answer says nothing about the App.
                if (problem == NoAnswer || problem == _ownAppProblem) continue;
                _ownAppProblem = problem;
                DisplayInfo((problem is null ? "The GitHub App works. Threads can start." : $"No threads: {problem}.").EscapeMarkup());
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (verbose) DisplayInfo($"Could not look at the GitHub App: {ex.Message.EscapeMarkup()}");
            }
        }
    }

    private const string NoAnswer = "GitHub did not say whether it works. Try again in a few minutes";

    /// <summary>Why this machine's App has no token for a repository, or null when it has one.</summary>
    private async Task<string?> FindOwnAppProblemAsync(string? gitUrl, CancellationToken ct)
    {
        if (MachineGitHubApps.ParseRepository(gitUrl) is not { } repository)
            return "the project's repository could not be read as owner/name";
        try
        {
            return (await _machineApps!.CheckAsync(repository.Owner, repository.Repo, ct)).Problem;
        }
        catch (HttpRequestException)
        {
            return NoAnswer;
        }
    }

    [SupportedOSPlatform("linux")]
    internal IThreadContainerSetup ThreadSetup(AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer credentials) =>
        new ThreadContainerSetup(this, registration, settings, credentials, _threadGitHub ?? credentials, _hostedThreads ?? credentials);

    /// <summary>Whether its threads are kept from the GitHub login its jobs use.</summary>
    private static bool ThreadsUseGitHubApp(GitCredentialServer? credentials, AgenticsRunnerRegistration registration) =>
        credentials?.ActsAsGitHubApp == true || ThreadGitHubAccess.IsOwnApp(registration);

    /// <summary>What the runner says about its threads and GitHub when it starts.</summary>
    internal static string DescribeThreadGitHubAccess(
        bool actsAsGitHubApp, AgenticsRunnerRegistration registration, string? ownAppProblem = ThreadGitHubAccess.NoApp) =>
        actsAsGitHubApp
            ? "Threads act as this runner's GitHub App, with an hour-long token for the project's repository."
            : ThreadGitHubAccess.IsOwnApp(registration)
                ? ownAppProblem is null ? ThreadGitHubAccess.Explain(ownApp: true) : $"No threads for this project: {ThreadGitHubAccess.Refusal(registration, ownAppProblem)}."
                : $"{ThreadGitHubAccess.Explain(ownApp: false)} To change it: pks agentics runner github-access {registration.Owner}/{registration.Project} --use {ThreadGitHubAccess.OwnApp}";

    [SupportedOSPlatform("linux")]
    private sealed class ThreadContainerSetup(
        AgenticsRunnerRunCommand runner, AgenticsRunnerRegistration registration, Settings settings, GitCredentialServer credentials, GitCredentialServer github, GitCredentialServer hosted) : IThreadContainerSetup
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
            // A repository of our own: its token and no other. Said to the jobs' server too, because a
            // thread that is awake in a container from before stays connected to that until it sleeps.
            if (!IsGitHubRepository(repository.Url))
            {
                foreach (var server in new[] { credentials, hosted }.Distinct())
                {
                    server.RegisterBoundJob(jobId);
                    server.RegisterJobRepositoryCredential(jobId, repository.PushUrl ?? repository.Url, repository.Token);
                }
            }
            else if (!credentials.ActsAsGitHubApp && ThreadGitHubAccess.IsOwnApp(registration))
            {
                // A thread that was awake when the choice was made is still connected to the server
                // with the login. Bound first, so that it is not answered with it either.
                credentials.RegisterBoundJob(jobId);
                if (!github.ActsAsGitHubApp) throw new InvalidOperationException(ThreadGitHubAccess.Refusal(registration, ThreadGitHubAccess.NoApp));
            }
            return runner.MintJobToken(Job(jobId, repository), registration);
        }

        public void Dismiss(string jobId)
        {
            hosted.ForgetJob(jobId, keepBinding: true);
            credentials.ForgetJob(jobId, keepBinding: true);
        }

        private GitCredentialServer ServerFor(ThreadRepository repository) => IsGitHubRepository(repository.Url) ? github : hosted;

        public string CredentialFolder(ThreadRepository repository) => Path.GetFileName(Path.GetDirectoryName(ServerFor(repository).SocketPath)!);

        public async Task<(string ContainerId, string? User)> CreateAsync(
            string threadId, ThreadRepository repository, Dictionary<string, string> labels, string? jobToken, Action<string> log)
        {
            var job = Job(threadId, repository);
            var gitToken = SecretValue.None;
            if (IsGitHubRepository(repository.Url))
            {
                gitToken = await runner.ResolveJobGitTokenAsync(job, github, CancellationToken.None);
                if (!gitToken.HasValue) throw new InvalidOperationException("this runner is not signed in to GitHub. Restart it on its machine to sign in");
            }

            var options = BuildSpawnOptions(job, ServerFor(repository).SocketPath, registration, gitToken, jobToken);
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

        public async Task<HostAgent?> ProbeCodexAsync(CancellationToken ct) => await runner.ProbeCodexAsync(ct);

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
