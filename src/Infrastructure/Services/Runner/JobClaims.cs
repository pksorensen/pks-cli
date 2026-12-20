using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>Outcome of trying to create a job's claim ref.</summary>
public enum ClaimRefResult
{
    /// <summary>The ref was created: this machine holds the job.</summary>
    Created,
    /// <summary>The ref already exists: some machine holds the job.</summary>
    Exists,
    /// <summary>The token may not create refs in this repository (403/404).</summary>
    NotPermitted,
    /// <summary>GitHub rejected this particular ref, e.g. the commit is not in the repository (a fork's head).</summary>
    Invalid,
}

/// <summary>Whether this machine should mint a runner for a job.</summary>
public enum ClaimDecision
{
    /// <summary>This machine holds the claim: dispatch.</summary>
    Dispatch,
    /// <summary>Another machine holds it: leave the job alone this poll.</summary>
    HeldElsewhere,
    /// <summary>Claims do not work here: dispatch the way the daemon always did.</summary>
    DispatchUnclaimed,
    /// <summary>The claim could not be attempted (network, GitHub 5xx): skip the job this poll.</summary>
    TryLater,
}

/// <summary>
/// Names this machine's runners so that several machines can serve the same repositories without
/// mistaking each other's runners for their own.
/// </summary>
public static partial class RunnerMachine
{
    public const string BasePrefix = "pks-runner-";

    /// <summary>Lower-case letters, digits and dashes, at most 20 characters; "host" when nothing is left.</summary>
    public static string Sanitize(string machineName)
    {
        var s = NonName().Replace(machineName.ToLowerInvariant(), "-").Trim('-');
        if (s.Length > 20) s = s[..20].TrimEnd('-');
        return s.Length == 0 ? "host" : s;
    }

    public static string Prefix(string machineName) => $"{BasePrefix}{Sanitize(machineName)}-";

    /// <summary>
    /// Whether <paramref name="runnerName"/> was minted with <paramref name="prefix"/>. The rest must
    /// be exactly <c>&lt;job id&gt;-&lt;yyyyMMddHHmmss&gt;</c>: a bare prefix test would let machine
    /// "box" claim the runners of machine "box-2".
    /// </summary>
    public static bool IsMintedBy(string? runnerName, string prefix) =>
        !string.IsNullOrEmpty(runnerName)
        && runnerName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && MintedSuffix().IsMatch(runnerName[prefix.Length..]);

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonName();

    [GeneratedRegex(@"^\d+-\d{14}$")]
    private static partial Regex MintedSuffix();
}

/// <summary>
/// A lease per GitHub job, so that only one of several runner machines builds a container for it.
/// </summary>
/// <remarks>
/// <para>
/// GitHub owns the job queue, and its only atomic hand-out is the moment a runner connects and is
/// given a job — which for us is after clone and <c>devcontainer up</c>, minutes after a daemon
/// first sees the job. Every daemon polling the repository sees the same queued job, and a JIT
/// registration cannot be bound to a job, so without a lease of our own every machine builds a
/// container and all but one wait for a job that never comes.
/// </para>
/// <para>
/// The lease is a git ref, <c>refs/pks-runner-claims/&lt;job id&gt;</c>, in the job's own
/// repository. Creating a ref is atomic on GitHub — the second create gets 422 — which is the
/// dequeue. Refs outside <c>heads/</c> and <c>tags/</c> are not cloned, fetched or shown as
/// branches. What the ref points at does not matter to the lock, so every claim in a repository
/// points at one commit already there (the default branch head, looked up once): the run's own
/// head may be a fork's commit the repository lacks, or one that edits workflows, which the app
/// may not be allowed to reference.
/// </para>
/// <para>
/// A ref holds a commit and nothing else, so there is no owner or timestamp in it. A machine that
/// finds a claim it does not hold remembers when it first saw it; if the job is still queued
/// <see cref="Lease"/> later, the holder is presumed dead and the claim is taken over (delete,
/// then create again). With three or more machines that is not airtight, and a slow holder that
/// was alive after all may release the taker's ref; both cost a second container at worst, never a
/// second run of the job, because GitHub still hands each job to exactly one runner.
/// </para>
/// <para>
/// When the token may not create refs (the app installation lacks <c>contents: write</c>), the
/// repository falls back to unclaimed dispatch, which is what every daemon did before claims, and
/// says so once.
/// </para>
/// </remarks>
public sealed class JobClaimCoordinator
{
    public const string RefNamespace = "pks-runner-claims";

    /// <summary>
    /// How long a foreign claim on a still-queued job is honoured. Long, because a legitimate holder
    /// may be building a cold devcontainer image; a takeover while it is still alive costs a second
    /// container, never a second run of the job, since GitHub still hands the job to one runner.
    /// </summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(45);

    private readonly IGitHubActionsService _actions;
    private readonly ILogger _logger;
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private readonly HashSet<(string Repo, long JobId)> _held = new();
    private readonly Dictionary<(string Repo, long JobId), DateTime> _foreignSeenAt = new();
    private readonly HashSet<string> _unsupportedRepos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _anchors = new(StringComparer.OrdinalIgnoreCase);

    private readonly string? _journalPath;

    /// <param name="journalPath">
    /// File listing the claims this machine holds, so a daemon that was killed (a replaced pks
    /// binary does that) can release its own claims at the next start instead of leaving its jobs
    /// to wait out the lease. Null keeps claims in memory only.
    /// </param>
    public JobClaimCoordinator(IGitHubActionsService actions, ILogger logger, Func<DateTime>? now = null,
        string? journalPath = null)
    {
        _actions = actions;
        _logger = logger;
        _now = now ?? (() => DateTime.UtcNow);
        _journalPath = journalPath;
    }

    /// <summary>
    /// Releases the claims a previous run of this daemon left in the journal. Called at start,
    /// before any dispatch: nothing from that run is still running here. Returns how many.
    /// </summary>
    public async Task<int> ReleaseOrphansAsync(CancellationToken cancellationToken = default)
    {
        if (_journalPath == null || !File.Exists(_journalPath)) return 0;

        var released = 0;
        foreach (var line in await File.ReadAllLinesAsync(_journalPath, cancellationToken))
        {
            // owner/repo jobId
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !long.TryParse(parts[1], out var jobId)) continue;
            var slash = parts[0].IndexOf('/');
            if (slash <= 0) continue;
            try
            {
                if (await _actions.DeleteRefAsync(parts[0][..slash], parts[0][(slash + 1)..], RefName(jobId), cancellationToken))
                    released++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not release orphaned claim {Repo} {JobId}", parts[0], jobId);
            }
        }

        lock (_lock) WriteJournal();
        return released;
    }

    // Called under _lock.
    private void WriteJournal()
    {
        if (_journalPath == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
            File.WriteAllLines(_journalPath, _held.Select(h => $"{h.Repo} {h.JobId}"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the claim journal {Path}", _journalPath);
        }
    }

    public static string RefName(long jobId) => $"{RefNamespace}/{jobId}";

    /// <summary>Raised once per repository where claims do not work, with a message for the operator.</summary>
    public event Action<string>? Notice;

    public bool Holds(RunnerRegistration registration, long jobId)
    {
        lock (_lock) return _held.Contains((Key(registration), jobId));
    }

    /// <summary>The commit every claim in the repository points at; looked up once.</summary>
    private async Task<string?> AnchorAsync(RunnerRegistration registration, CancellationToken cancellationToken)
    {
        var repo = Key(registration);
        lock (_lock)
            if (_anchors.TryGetValue(repo, out var known)) return known;

        var sha = await _actions.GetDefaultBranchShaAsync(registration.Owner, registration.Repository, cancellationToken);
        if (sha != null)
            lock (_lock) _anchors[repo] = sha;
        return sha;
    }

    public async Task<ClaimDecision> TryClaimAsync(
        RunnerRegistration registration, long jobId, CancellationToken cancellationToken = default)
    {
        var repo = Key(registration);
        lock (_lock)
        {
            if (_unsupportedRepos.Contains(repo)) return ClaimDecision.DispatchUnclaimed;
            if (_held.Contains((repo, jobId))) return ClaimDecision.Dispatch;
        }

        ClaimRefResult result;
        try
        {
            var anchor = await AnchorAsync(registration, cancellationToken);
            // A repository with no commits cannot run a workflow; nothing to claim against.
            if (anchor == null) return ClaimDecision.DispatchUnclaimed;
            result = await _actions.TryCreateRefAsync(
                registration.Owner, registration.Repository, RefName(jobId), anchor, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not a "no": a hiccup must neither disable claims for the repository nor start a lease.
            _logger.LogDebug(ex, "Could not claim job {JobId} in {Repo}; trying again next poll", jobId, repo);
            return ClaimDecision.TryLater;
        }

        switch (result)
        {
            case ClaimRefResult.Created:
                lock (_lock)
                {
                    _held.Add((repo, jobId));
                    _foreignSeenAt.Remove((repo, jobId));
                    WriteJournal();
                }
                return ClaimDecision.Dispatch;

            case ClaimRefResult.NotPermitted:
                MarkUnsupported(repo);
                return ClaimDecision.DispatchUnclaimed;

            case ClaimRefResult.Invalid:
                return ClaimDecision.DispatchUnclaimed;
        }

        // Exists: someone holds it. Honour the claim until the lease runs out on our own clock.
        DateTime firstSeen;
        lock (_lock)
        {
            if (!_foreignSeenAt.TryGetValue((repo, jobId), out firstSeen))
            {
                firstSeen = _now();
                _foreignSeenAt[(repo, jobId)] = firstSeen;
            }
        }

        if (_now() - firstSeen < Lease)
            return ClaimDecision.HeldElsewhere;

        _logger.LogWarning(
            "Claim on job {JobId} in {Repo} is older than {Lease} and the job is still queued — taking it over",
            jobId, repo, Lease);
        try
        {
            await _actions.DeleteRefAsync(registration.Owner, registration.Repository, RefName(jobId), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not clear the stale claim on job {JobId} in {Repo}", jobId, repo);
            return ClaimDecision.TryLater;
        }
        lock (_lock) _foreignSeenAt.Remove((repo, jobId));
        // If another machine won the takeover, its fresh claim starts a new lease from now.
        return await TryClaimAsync(registration, jobId, cancellationToken);
    }

    /// <summary>Gives up this machine's claim on a job, if it holds one.</summary>
    public async Task ReleaseAsync(RunnerRegistration registration, long jobId, CancellationToken cancellationToken = default)
    {
        var repo = Key(registration);
        lock (_lock)
        {
            if (!_held.Remove((repo, jobId))) return;
            WriteJournal();
        }

        try
        {
            await _actions.DeleteRefAsync(registration.Owner, registration.Repository, RefName(jobId), cancellationToken);
        }
        catch (Exception ex)
        {
            // A leftover claim on a finished job is harmless and swept at the next start.
            _logger.LogDebug(ex, "Could not release claim on job {JobId} in {Repo}", jobId, repo);
        }
    }

    /// <summary>Forgets what this machine saw about jobs that have finished.</summary>
    public void Forget(string repoKey, long jobId)
    {
        lock (_lock) _foreignSeenAt.Remove((repoKey, jobId));
    }

    /// <summary>
    /// Creates and deletes a probe ref, proving that this machine's token can hold claims in the
    /// repository. Null means it can; otherwise a message for the operator.
    /// </summary>
    public async Task<string?> ProbeAsync(
        RunnerRegistration registration, string machine, CancellationToken cancellationToken = default)
    {
        var headSha = await AnchorAsync(registration, cancellationToken);
        if (headSha == null) return "not checked — the repository has no commits";
        var name = $"{RefNamespace}/probe-{RunnerMachine.Sanitize(machine)}";
        var result = await _actions.TryCreateRefAsync(
            registration.Owner, registration.Repository, name, headSha, cancellationToken);
        if (result == ClaimRefResult.Exists)
        {
            // Left behind by an interrupted probe: clear it and try once more.
            await _actions.DeleteRefAsync(registration.Owner, registration.Repository, name, cancellationToken);
            result = await _actions.TryCreateRefAsync(
                registration.Owner, registration.Repository, name, headSha, cancellationToken);
        }

        if (result != ClaimRefResult.Created)
        {
            MarkUnsupported(Key(registration), notify: false);
            return "cannot create claim refs — grant the GitHub App 'contents: write' on this installation; " +
                   "until then this repository is served without claims";
        }

        await _actions.DeleteRefAsync(registration.Owner, registration.Repository, name, cancellationToken);
        return null;
    }

    /// <summary>
    /// Deletes claims on jobs that have finished — left behind when a holder died before releasing.
    /// Claims on jobs still queued or running are kept. Returns how many were removed.
    /// </summary>
    public async Task<int> SweepAsync(RunnerRegistration registration, CancellationToken cancellationToken = default)
    {
        var removed = 0;
        foreach (var name in await _actions.ListRefsAsync(
                     registration.Owner, registration.Repository, RefNamespace + "/", cancellationToken))
        {
            var tail = name[(name.LastIndexOf('/') + 1)..];
            if (!long.TryParse(tail, out var jobId))
                continue;

            var job = await _actions.GetJobAsync(registration.Owner, registration.Repository, jobId, cancellationToken);
            // A job GitHub no longer knows has finished as far as anyone can tell.
            if (job != null && !string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase))
                continue;

            if (await _actions.DeleteRefAsync(registration.Owner, registration.Repository, RefName(jobId), cancellationToken))
                removed++;
        }
        return removed;
    }

    private void MarkUnsupported(string repo, bool notify = true)
    {
        bool added;
        lock (_lock) added = _unsupportedRepos.Add(repo);
        if (!added || !notify) return;

        var message = $"{repo}: cannot create claim refs (does the GitHub App have 'contents: write' here?) — " +
                      "serving it without claims, so another runner machine may build a container for the same job";
        _logger.LogWarning("{Message}", message);
        Notice?.Invoke(message);
    }

    private static string Key(RunnerRegistration r) => $"{r.Owner}/{r.Repository}";
}
