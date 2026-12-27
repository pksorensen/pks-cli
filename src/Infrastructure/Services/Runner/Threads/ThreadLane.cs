using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>
/// Claims thread wakes for every project on the machine and starts one detached worker for each.
///
/// The lane carries no chat messages and owns no processes: workers talk to the platform
/// themselves, so a lane that crashes, restarts or is upgraded is invisible in a conversation. All
/// it must not lose is which job belongs to which worker, and that is on disk.
/// See docs/agentics-thread-lane.md.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ThreadLane(
    ThreadLaneState state,
    ThreadLanePlatform platform,
    string policyPath,
    string? serverOverride,
    string? binaryOverride,
    Func<string, Task<string?>> userToken,
    Action<string> log,
    Func<DateTimeOffset>? clock = null,
    ThreadRunner? runner = null)
{
    /// <summary>How long a runner leaves the platform alone after hearing that threads are off.</summary>
    public static readonly TimeSpan OffInterval = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan HostReportInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RegisterRetryInterval = TimeSpan.FromMinutes(1);

    /// <summary>The platform gives up on a claimed wake after 90 seconds without a ready agent.</summary>
    public static readonly TimeSpan GrantDeadline = TimeSpan.FromSeconds(60);

    /// <summary>Launches of one wake, counting the first.</summary>
    public const int MaxAttempts = 3;

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly IThreadMachine _workers = runner?.Machine ?? new ThreadWorkers(state);
    internal TimeSpan CommandTimeout { set => ((ThreadWorkers)_workers).CommandTimeout = value; }

    /// <summary>Where the platform says the project's code is. Null until it has answered, or when it has no threads for us.</summary>
    private string? _source;
    private DateTimeOffset _offUntil = DateTimeOffset.MinValue;
    private readonly List<ThreadWakeRecord> _wakes = state.LoadWakes(log);
    private readonly Dictionary<string, ProjectState> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset At, int Failures)> _patchRetry = new();
    private readonly Dictionary<string, string> _told = new();
    private List<HostAgent> _agents = [];
    private DateTimeOffset _probedAt = DateTimeOffset.MinValue;

    /// <summary>Living workers this lane has no record of. They still take up a slot.</summary>
    private List<ListedWorker> _strangers = [];

    private sealed class ProjectState
    {
        public bool TokenRejected;
        public DateTimeOffset NextRegisterAt = DateTimeOffset.MinValue;
        public string? LastReport;
        public DateTimeOffset LastReportAt = DateTimeOffset.MinValue;
    }

    public int Awake => _wakes.Count(w => w.Phase != ThreadWakePhase.Ended) + _strangers.Count;

    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        foreach (var wake in _wakes)
            log($"{wake.Key}: taken over from an earlier runner ({wake.Phase.ToString().ToLowerInvariant()})");
        state.DropOldRuns(_wakes, _now().UtcDateTime.AddDays(-7));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await PassAsync(ct))
                    await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Tell("pass", $"something went wrong, trying again: {ex.Message}");
                try { await Task.Delay(interval, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>One round. True when a wake was claimed, so that the next round should follow at once.</summary>
    internal async Task<bool> PassAsync(CancellationToken ct)
    {
        // Read every time, so that switching remote input off takes effect without a restart.
        string? refusal = null;
        var policy = runner?.Policy ?? ThreadLanePolicy.Load(policyPath, out refusal);
        if (policy is { Remote: false }) refusal = "remote input is switched off in the policy file";
        Tell("policy", refusal is null ? null : $"no threads are accepted: {refusal}");
        Tell("people", policy is { Remote: true, AnyPerson: false, People.Count: 0 } ? "no threads are accepted: \"people\" in the policy file is empty" : null);
        var binary = binaryOverride ?? policy?.Vibecast ?? "vibecast";

        await LookAfterWakesAsync(policy, binary, ct);

        if (policy is null || _now() < _offUntil) return false;
        if (runner is null || _source is not null) await ProbeAsync(policy, binary, ct);
        var registrations = await RegisterAsync(policy, ct);
        await Task.WhenAll(registrations.Select(r => ReportHostAsync(r, policy, ct)));
        if (!policy.Remote || (runner is not null && (_source is null || runner.RefuseSource(_source) is not null))) return false;

        var ready = _agents.Where(a => a.Ready && policy.AllowsAgent(a.Kind)).Select(a => a.Kind).ToHashSet();
        var queue = (await Task.WhenAll(registrations.Select(r => PollAsync(r, ready, ct))))
            .SelectMany(q => q).OrderBy(w => w.CreatedAt).ToList();
        ForgetTold("job:", queue.Select(w => $"job:{w.JobId}"));
        if (queue.Count == 0 || !await RefreshStrangersAsync(binary, ct)) return false;

        var claimed = false;
        foreach (var wake in queue)
        {
            ct.ThrowIfCancellationRequested();
            var reason = Refuse(wake, policy, ready);
            var place = ThreadPlace.Ready;
            // Before the claim: making a workspace can take longer than the platform waits for a claimed wake.
            if (reason is null) (place, reason) = _workers.Prepare(wake);
            Tell($"job:{wake.JobId}", reason is null ? null : $"{wake.ThreadId}: {(place == ThreadPlace.Failed ? "given up" : "left in the queue")}, {reason}");
            if (place == ThreadPlace.Failed || reason is null && place == ThreadPlace.Ready)
                claimed |= await ClaimAndStartAsync(wake, policy, binary, place == ThreadPlace.Failed);
        }
        return claimed;
    }

    /// <summary>Why a wake must stay in the queue, or null. Decided before the claim: a queued wake
    /// can wait as long as it likes, while a claimed one that fails counts as an attempt.</summary>
    private string? Refuse(QueuedWake wake, ThreadLanePolicy policy, HashSet<string> ready)
    {
        if (!policy.AllowsAgent(wake.AgentKind)) return $"agent '{wake.AgentKind}' is not allowed on this machine";
        if (!ready.Contains(wake.AgentKind)) return $"agent '{wake.AgentKind}' is not installed or not signed in";
        if (wake.WorkspaceKey is not null && policy.RefuseWorkspace(wake.WorkspaceKey) is { } workspace) return workspace;
        if (_wakes.Any(w => w.ThreadId == wake.ThreadId) || _strangers.Any(s => s.ThreadId == wake.ThreadId))
            return "an earlier worker of the same thread has not ended yet";
        return Awake + _workers.Preparing(wake.ThreadId) >= policy.AwakeLimit ? $"{Awake} of {policy.AwakeLimit} threads are awake" : null;
    }

    /// <summary>
    /// Takes no cancellation token: once the job is ours, stopping half way would leave the
    /// platform waiting for a worker that never comes. Every step has its own deadline.
    /// </summary>
    private async Task<bool> ClaimAndStartAsync(QueuedWake queued, ThreadLanePolicy policy, string binary, bool noPlace)
    {
        string? runId;
        try
        {
            runId = await platform.ClaimAsync(queued, state.Host.RunnerName, CancellationToken.None);
        }
        catch (Exception ex) when (IsPlatformTrouble(ex))
        {
            NoteRejectedToken(queued.Registration, ex);
            Tell($"job:{queued.JobId}", $"{queued.ThreadId}: could not claim the wake: {ex.Message}");
            return false;
        }
        if (runId is null) return false;

        var wake = new ThreadWakeRecord
        {
            Owner = queued.Registration.Owner,
            Project = queued.Registration.Project,
            JobId = queued.JobId,
            RunId = runId,
            ThreadId = queued.ThreadId,
            Generation = queued.Generation,
            AgentKind = queued.AgentKind,
            WorkspaceKey = queued.WorkspaceKey,
            Phase = ThreadWakePhase.Claimed,
            ClaimedAt = _now(),
        };
        _wakes.Add(wake);
        state.Save(wake);
        log($"{wake.Key}: claimed for {wake.Owner}/{wake.Project} ({wake.AgentKind})");
        // Claimed only to be able to end it: a job that nobody closes looks as if it is still coming.
        if (noPlace) End(wake, "failure", "workspace_not_ready");
        else await StartAsync(wake, queued.Registration, policy, binary);
        return true;
    }

    /// <summary>From claimed to started, or to ended. Safe to repeat until the deadline.</summary>
    private async Task StartAsync(ThreadWakeRecord wake, AgenticsRunnerRegistration registration, ThreadLanePolicy? policy, string binary)
    {
        if (policy is not { Remote: true } || !policy.AllowsProject(wake.Owner, wake.Project) || !policy.AllowsAgent(wake.AgentKind))
        {
            End(wake, "failure", "refused_by_policy");
            return;
        }
        if (_now() - wake.ClaimedAt > GrantDeadline)
        {
            End(wake, "failure", "wake_grant_unavailable");
            return;
        }

        WakeGrant grant;
        try
        {
            grant = await platform.GrantAsync(registration, wake, state.Host.Secret, CancellationToken.None);
        }
        catch (Exception ex) when (IsPlatformTrouble(ex))
        {
            NoteRejectedToken(registration, ex);
            Tell($"grant:{wake.Key}", $"{wake.Key}: no wake-grant yet: {ex.Message}");
            if (ex is InvalidDataException or JsonException
                or ThreadLanePlatformException { IsTransient: false, Status: not HttpStatusCode.Unauthorized })
                End(wake, "failure", "wake_grant_refused");
            return;
        }

        var workspaceKey = grant.WorkspaceKey ?? wake.WorkspaceKey;
        var permissions = grant.PermissionPolicy ?? "ask";
        var refusal = policy.RefusePerson(grant.CreatedBy)
            ?? policy.RefuseWorkspace(workspaceKey)
            ?? (wake.WorkspaceKey is not null && wake.WorkspaceKey != workspaceKey ? "the job and the grant name different workspaces" : null)
            ?? ((grant.AgentKind ?? wake.AgentKind) != wake.AgentKind ? "the job and the grant name different agents" : null)
            ?? (permissions is "ask" or "auto" ? null : $"permission policy '{permissions}' is not allowed");
        if (refusal is not null)
        {
            log($"{wake.Key}: {refusal}");
            End(wake, "failure", "refused_by_policy");
            return;
        }

        state.WriteSpec(wake, new ThreadWorkerSpec(
            runner?.WorkerServer ?? registration.Server, grant.Token, wake.ThreadId, wake.Generation, policy.Workspaces[workspaceKey!].Folder,
            wake.AgentKind, grant.AgentSessionId, grant.Model, grant.Effort, permissions, _workers.StateDir, runner is null ? policyPath : null));
        wake.WorkspaceKey = workspaceKey;
        wake.CreatedBy = grant.CreatedBy;
        wake.Binary = binary;
        await LaunchAsync(wake);
        if (wake.Phase != ThreadWakePhase.Started) return;

        try
        {
            await platform.PatchJobAsync(registration, wake, new { status = "in_progress" }, CancellationToken.None);
        }
        catch (Exception ex) when (IsPlatformTrouble(ex))
        {
            // Only a display matter: the thread's own lease says whether it is alive.
            NoteRejectedToken(registration, ex);
            log($"{wake.Key}: could not mark the job as running: {ex.Message}");
        }
    }

    private async Task LaunchAsync(ThreadWakeRecord wake)
    {
        wake.Attempt++;
        wake.Phase = ThreadWakePhase.Started;
        wake.LaunchedAt = _now();
        wake.OrphanedWorker = null;
        try
        {
            wake.BootId = await _workers.BootAsync(wake);
            // Saved first: a runner that dies in between must find the attempt it may have started.
            state.Save(wake);
            await _workers.LaunchAsync(wake);
            log($"{wake.Key}: worker started{(wake.Attempt > 1 ? $" again (attempt {wake.Attempt} of {MaxAttempts})" : "")}");
        }
        catch (Exception ex)
        {
            log($"{wake.Key}: could not start the worker: {ex.Message}");
            End(wake, "failure", "worker_not_started");
        }
    }

    private async Task LookAfterWakesAsync(ThreadLanePolicy? policy, string binary, CancellationToken ct)
    {
        await _workers.TendAsync(_wakes.Where(w => w.Phase != ThreadWakePhase.Ended).ToList(), ct);
        foreach (var wake in _wakes.ToList())
        {
            if (wake.Phase == ThreadWakePhase.Claimed)
            {
                if (await FindRegistrationAsync(wake) is { } registration)
                    await StartAsync(wake, registration, policy, binary);
                else
                    End(wake, "failure", "no_registration");
            }
            else if (wake.Phase == ThreadWakePhase.Started)
            {
                await LookAfterWorkerAsync(wake, policy, binary, ct);
            }

            if (wake.Phase == ThreadWakePhase.Ended)
                await ReportEndAsync(wake, ct);
        }
    }

    private async Task LookAfterWorkerAsync(ThreadWakeRecord wake, ThreadLanePolicy? policy, string binary, CancellationToken ct)
    {
        WorkerCondition condition;
        int? exitCode;
        string boot;
        try
        {
            (condition, exitCode) = await _workers.InspectAsync(wake, _now());
            boot = condition is WorkerCondition.Starting or WorkerCondition.Running ? "" : await _workers.BootAsync(wake);
            Tell($"look:{wake.Key}", null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            Tell($"look:{wake.Key}", $"{wake.Key}: cannot see how the worker is: {ex.Message}");
            return;
        }
        if (condition is WorkerCondition.Starting or WorkerCondition.Running) return;

        if (exitCode is { } code and < 129)
        {
            var (conclusion, reason) = MapExitCode(code);
            if (code == 11) _probedAt = DateTimeOffset.MinValue;
            End(wake, conclusion, reason, code);
            return;
        }

        // Killed, not ended. The agent lives in its own tmux and can still be there, so the same
        // generation is started again and attaches to it.
        if (wake.BootId != boot)
        {
            End(wake, "failure", "host_restarted", exitCode);
            return;
        }
        if (condition == WorkerCondition.Lost)
        {
            try
            {
                if ((await _workers.ListAsync(binary, ct)).FirstOrDefault(w => w.ThreadId == wake.ThreadId && w.Generation == wake.Generation) is { } listed)
                {
                    wake.OrphanedWorker = listed.Process;
                    state.Save(wake);
                    return;
                }
                Tell($"list:{wake.Key}", null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Without the list nobody knows whether the worker lives, and two on one thread is
                // worse than none for a while.
                Tell($"list:{wake.Key}", $"{wake.Key}: cannot tell whether the worker is alive: {ex.Message}");
                return;
            }
        }
        if (wake.Attempt >= MaxAttempts || !File.Exists(state.SpecPath(wake)))
        {
            End(wake, "failure", "worker_lost", exitCode);
            return;
        }
        // A new worker takes in remote input, so it waits while that is switched off.
        if (policy is not { Remote: true }) return;
        if (!policy.AllowsProject(wake.Owner, wake.Project) || !policy.AllowsAgent(wake.AgentKind)
            || policy.RefusePerson(wake.CreatedBy) is not null || policy.RefuseWorkspace(wake.WorkspaceKey) is not null)
        {
            End(wake, "failure", "refused_by_policy", exitCode);
            return;
        }
        await LaunchAsync(wake);
    }

    internal static (string Conclusion, string Reason) MapExitCode(int code) => code switch
    {
        0 => ("success", "slept"),
        10 => ("failure", "agent_crashed"),
        11 => ("failure", "login_required"),
        12 => ("failure", "session_not_found"),
        13 => ("failure", "session_in_use"),
        14 => ("cancelled", "generation_replaced"),
        126 or 127 => ("failure", "worker_not_started"),
        _ => ("failure", "worker_failed"),
    };

    private void End(ThreadWakeRecord wake, string conclusion, string reason, int? exitCode = null)
    {
        wake.Phase = ThreadWakePhase.Ended;
        wake.Conclusion = conclusion;
        wake.Reason = reason;
        wake.ExitCode = exitCode;
        state.Save(wake);
        File.Delete(state.SpecPath(wake));
        _workers.Release(wake);
        log($"{wake.Key}: ended, {reason}{(exitCode is null ? "" : $" (exit code {exitCode})")}");
    }

    /// <summary>Tells the platform until it has answered; the record is kept until then.</summary>
    private async Task ReportEndAsync(ThreadWakeRecord wake, CancellationToken ct)
    {
        if (_patchRetry.TryGetValue(wake.Key, out var retry) && _now() < retry.At) return;

        if (await FindRegistrationAsync(wake) is { } registration)
        {
            try
            {
                await platform.PatchJobAsync(registration, wake,
                    new { status = "completed", conclusion = wake.Conclusion, completionReason = wake.Reason, exitCode = wake.ExitCode }, ct);
            }
            catch (ThreadLanePlatformException ex) when (!ex.IsTransient && ex.Status != HttpStatusCode.Unauthorized)
            {
                // The platform has closed the job itself, or gave it to somebody else.
                log($"{wake.Key}: the platform no longer wants the result: {ex.Message}");
            }
            catch (Exception ex) when (IsPlatformTrouble(ex))
            {
                NoteRejectedToken(registration, ex);
                _patchRetry[wake.Key] = (_now().AddSeconds(Math.Min(60, 2 << Math.Min(retry.Failures, 5))), retry.Failures + 1);
                Tell($"patch:{wake.Key}", $"{wake.Key}: the result is kept until the platform takes it: {ex.Message}");
                return;
            }
        }

        _patchRetry.Remove(wake.Key);
        ForgetTold($"patch:{wake.Key}", []);
        ForgetTold($"grant:{wake.Key}", []);
        ForgetTold($"list:{wake.Key}", []);
        ForgetTold($"look:{wake.Key}", []);
        _wakes.Remove(wake);
        state.Forget(wake);
    }

    private async Task<bool> RefreshStrangersAsync(string binary, CancellationToken ct)
    {
        try
        {
            _strangers = (await _workers.ListAsync(binary, ct))
                .Where(l => !_wakes.Any(w => w.ThreadId == l.ThreadId && w.Generation == l.Generation)).ToList();
            Tell("list", null);
            Tell("strangers", _strangers.Count == 0 ? null
                : $"{_strangers.Count} running worker(s) without a record here: {string.Join(", ", _strangers.Select(s => $"{s.ThreadId}.{s.Generation}"))}");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Tell("list", $"wakes stay in the queue, cannot tell how many threads are awake: {ex.Message}");
            return false;
        }
    }

    private async Task ProbeAsync(ThreadLanePolicy policy, string binary, CancellationToken ct)
    {
        if (_now() - _probedAt < ProbeInterval) return;
        _probedAt = _now();
        try
        {
            _agents = await _workers.ProbeAgentsAsync(binary, ct);
            var unready = policy.Agents.Where(a => !_agents.Any(p => p.Kind == a && p.Ready))
                .Select(a => $"{a} ({_agents.FirstOrDefault(p => p.Kind == a)?.Reason ?? "not installed"})").ToList();
            Tell("agents", unready.Count == 0 ? null : $"not ready: {string.Join(", ", unready)}");
        }
        catch (Exception ex) when (ex is TimeoutException or IOException && _agents.Count > 0)
        {
            // A machine that is too busy to answer says nothing about its agents. Forgetting them
            // would stop every wake until a later round gets an answer.
            Tell("agents", $"the agents are as last seen: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _agents = [];
            Tell("agents", $"no agents can be used: {ex.Message}");
        }
    }

    private async Task<List<AgenticsRunnerRegistration>> RegisterAsync(ThreadLanePolicy policy, CancellationToken ct)
    {
        if (runner is not null)
        {
            _projects.TryAdd($"{runner.Registration.Owner}/{runner.Registration.Project}", new ProjectState());
            return [runner.Registration];
        }
        var saved = await state.Registrations.ListRegistrationsAsync();
        var usable = new List<AgenticsRunnerRegistration>();
        var address = serverOverride ?? policy.Server;
        Tell("server", address is null ? "no platform address: set \"server\" in the policy file or use --server" : null);
        if (address is null) return usable;
        var server = RunnerRegistrar.EnsureScheme(address).TrimEnd('/');

        foreach (var name in policy.Projects.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (owner, project) = RunnerRegistrar.ParseOwnerProject(name);
            var current = _projects.TryGetValue(name, out var known) ? known : _projects[name] = new ProjectState();
            var existing = saved.FirstOrDefault(r => IsFor(r, owner, project));

            // A token must never be sent to another platform than the one that issued it.
            if (existing is not null && !string.Equals(existing.Server.TrimEnd('/'), server, StringComparison.OrdinalIgnoreCase))
            {
                Tell($"register:{name}", $"{name} is registered at {existing.Server}, not {server}; use a separate state folder for each platform");
                continue;
            }
            if (existing is not null && !current.TokenRejected)
            {
                usable.Add(existing);
                continue;
            }
            if (!policy.Remote || _now() < current.NextRegisterAt) continue;

            current.NextRegisterAt = _now() + RegisterRetryInterval;
            try
            {
                var bearer = await UserTokenAsync($"{server}/p/{owner}/{project}", ct);
                var registration = await platform.RegisterAsync(server, owner, project, state.Host.RunnerName, bearer, ct);
                await state.SaveRegistrationAsync(registration);
                current.TokenRejected = false;
                usable.Add(registration);
                Tell($"register:{name}", null);
                log($"{name}: registered as {registration.Name}");
            }
            catch (Exception ex) when (IsPlatformTrouble(ex))
            {
                var hint = ex is ThreadLanePlatformException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                    ? " (sign in with 'pks agentics init')" : "";
                Tell($"register:{name}", $"{name}: could not register: {ex.Message}{hint}");
            }
        }
        return usable;
    }

    /// <summary>A sign-in that must be renewed goes over the network, without a deadline of its own.</summary>
    private async Task<string?> UserTokenAsync(string audience, CancellationToken ct)
    {
        try
        {
            return await userToken(audience).WaitAsync(ThreadLanePlatform.CallTimeout, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"could not get a sign-in: {ex.Message}", ex);
        }
    }

    private async Task ReportHostAsync(AgenticsRunnerRegistration registration, ThreadLanePolicy policy, CancellationToken ct)
    {
        var agents = policy.Agents.Select(kind =>
        {
            var probed = _agents.FirstOrDefault(a => a.Kind == kind);
            if (runner is not null && _source is null) return new HostAgent(kind, null, false, "not looked for yet");
            if (_source is not null && runner?.RefuseSource(_source) is { } refused) return new HostAgent(kind, probed?.Version, false, refused, probed?.Models);
            return policy.Remote
                ? new HostAgent(kind, probed?.Version, probed?.Ready ?? false, probed is null ? "not installed" : ThreadLaneNames.HidePaths(probed.Reason), probed?.Models)
                : new HostAgent(kind, probed?.Version, false, "remote input is switched off on this machine", probed?.Models);
        }).ToList();
        var report = new HostReport(
            state.Host.HostId,
            state.Host.Secret,
            policy.Name ?? Environment.MachineName,
            policy.Workspaces.Select(w => new HostWorkspace(w.Key, w.Value.Label ?? w.Key)).ToList(),
            agents,
            policy.AwakeLimit,
            Awake,
            runner is null ? null : "runner");

        var project = _projects[$"{registration.Owner}/{registration.Project}"];
        var fingerprint = JsonSerializer.Serialize(report);
        if (fingerprint == project.LastReport && _now() - project.LastReportAt < HostReportInterval) return;

        var key = $"report:{registration.Owner}/{registration.Project}";
        try
        {
            var reply = await platform.ReportHostAsync(registration, report, ct);
            (project.LastReport, project.LastReportAt) = (fingerprint, _now());
            Tell(key, null);
            if (runner is null) return;
            if (_source is null) log("threads are on for this project");
            _source = reply.Source ?? "none";
            await _workers.ArchivedAsync(reply.Archived, _wakes, ct);
        }
        catch (ThreadLanePlatformException ex) when (runner is not null && !ex.IsTransient)
        {
            // Not found is the ordinary answer: threads are off for most projects.
            Tell(key, ex.Status == HttpStatusCode.NotFound ? null : $"no threads for this project: {ex.Message}");
            if (_source is not null) log("threads are no longer on for this project");
            _source = null;
            _offUntil = _now() + OffInterval;
        }
        catch (Exception ex) when (IsPlatformTrouble(ex))
        {
            NoteRejectedToken(registration, ex);
            Tell(key, $"{registration.Owner}/{registration.Project}: could not report this machine: {ex.Message}");
        }
    }

    private async Task<List<QueuedWake>> PollAsync(AgenticsRunnerRegistration registration, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var key = $"poll:{registration.Owner}/{registration.Project}";
        try
        {
            var queue = await platform.PollAsync(registration, state.Host.HostId, agents, ct);
            Tell(key, null);
            return queue;
        }
        catch (Exception ex) when (IsPlatformTrouble(ex))
        {
            NoteRejectedToken(registration, ex);
            Tell(key, $"{registration.Owner}/{registration.Project}: could not read the queue: {ex.Message}");
            return [];
        }
    }

    private async Task<AgenticsRunnerRegistration?> FindRegistrationAsync(ThreadWakeRecord wake) =>
        runner?.Registration ?? (await state.Registrations.ListRegistrationsAsync()).FirstOrDefault(r => IsFor(r, wake.Owner, wake.Project));

    private static bool IsFor(AgenticsRunnerRegistration r, string owner, string project) =>
        string.Equals(r.Owner, owner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(r.Project, project, StringComparison.OrdinalIgnoreCase);

    private void NoteRejectedToken(AgenticsRunnerRegistration registration, Exception ex)
    {
        if (ex is ThreadLanePlatformException { Status: HttpStatusCode.Unauthorized }
            && _projects.TryGetValue($"{registration.Owner}/{registration.Project}", out var project))
            project.TokenRejected = true;
    }

    private static bool IsPlatformTrouble(Exception ex) =>
        ex is ThreadLanePlatformException or HttpRequestException or JsonException or InvalidDataException;

    /// <summary>Logs a condition when it starts or changes, not on every round.</summary>
    private void Tell(string key, string? message)
    {
        lock (_told)
        {
            if (message is null)
            {
                _told.Remove(key);
                return;
            }
            if (_told.TryGetValue(key, out var last) && last == message) return;
            _told[key] = message;
        }
        log(message);
    }

    private void ForgetTold(string prefix, IEnumerable<string> keep)
    {
        var kept = keep.ToHashSet();
        lock (_told)
            foreach (var key in _told.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !kept.Contains(k)).ToList())
                _told.Remove(key);
    }
}
