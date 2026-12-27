using Microsoft.Extensions.Logging;

namespace PKS.Infrastructure.Services.Runner;

/// <inheritdoc cref="IRunnerReaper"/>
public class RunnerReaper : IRunnerReaper
{
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<RunnerReaper> _logger;

    public RunnerReaper(IProcessRunner processRunner, ILogger<RunnerReaper> logger)
    {
        _processRunner = processRunner;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<ReapPlan> PlanAsync(ReapOptions options, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var containers = await DiscoverContainersAsync(cancellationToken);
        containers = await ProbeIdleAsync(containers, options, now, cancellationToken);

        var reapable = containers
            .Where(c => RunnerReaperParsing.ShouldReap(c, options, now))
            .ToList();

        var attached = new List<string>();
        foreach (var container in reapable)
        {
            foreach (var volume in RunnerReaperParsing.ReapableVolumes(container, options))
            {
                if (!attached.Contains(volume, StringComparer.Ordinal))
                {
                    attached.Add(volume);
                }
            }
        }

        // Second pass: volumes whose container is already gone. This is the population that grew to
        // 319 GB on the si14agents host — a containers-only reaper never sees it, because there is no
        // container left to discover.
        var dangling = await ListDanglingVolumesAsync(cancellationToken);
        var orphans = RunnerReaperParsing.SelectOrphanVolumes(dangling, options)
            .Where(v => !attached.Contains(v, StringComparer.Ordinal))
            .ToList();

        // Third pass: the workspace family, which nothing collected until an age gate was given for
        // it. Dangling only, and only past the gate — see ReapOptions.WorkspaceStaleAfter.
        var staleWorkspaces = await SelectStaleWorkspacesAsync(dangling, options, now, cancellationToken);

        return new ReapPlan
        {
            Containers = reapable,
            AttachedVolumes = attached,
            OrphanVolumes = orphans,
            StaleWorkspaceVolumes = staleWorkspaces
                .Where(v => !attached.Contains(v, StringComparer.Ordinal) &&
                            !orphans.Contains(v, StringComparer.Ordinal))
                .ToList(),
        };
    }

    /// <inheritdoc/>
    public async Task<ReapResult> ReapAsync(ReapOptions options, CancellationToken cancellationToken = default)
    {
        var plan = await PlanAsync(options, cancellationToken);

        if (options.DryRun)
        {
            return new ReapResult();
        }

        return await ReapAsync(plan, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<ReapResult> ReapAsync(ReapPlan plan, CancellationToken cancellationToken = default)
    {
        if (plan.IsEmpty)
        {
            return new ReapResult();
        }

        var failures = new List<string>();
        var containersRemoved = 0;
        var volumesRemoved = 0;

        // Containers first: a volume cannot be removed while any container still references it, so
        // this ordering is what makes the volume pass able to succeed at all.
        foreach (var container in plan.Containers)
        {
            // A running container was judged idle when the plan was made, which can be many minutes
            // ago — or a prompt's worth. Ask again right before removing it: a job that started in
            // between keeps its container, and the next pass reconsiders it.
            if (container.IsRunning)
            {
                var top = await RunAsync(RunnerReaperParsing.TopArguments(container.Id), cancellationToken);
                if (top.ExitCode != 0 || !RunnerReaperParsing.IsIdleProcessListing(top.StandardOutput))
                {
                    _logger.LogInformation("Container {Name} is no longer idle; leaving it", container.Name);
                    continue;
                }
            }

            var result = await RunAsync($"rm -f -v {container.Id}", cancellationToken);
            if (result.ExitCode == 0)
            {
                containersRemoved++;
                _logger.LogInformation("Reaped container {Name} ({Id})", container.Name, Short(container.Id));
            }
            else if (result.StandardError.Contains("No such container", StringComparison.OrdinalIgnoreCase))
            {
                // Another runner's sweep got there first: every runner on a host sweeps the same
                // containers, so this is the expected outcome of a race, not a failure.
                _logger.LogDebug("Container {Name} already removed", container.Name);
            }
            else
            {
                failures.Add($"container {container.Name}: {result.StandardError.Trim()}");
                _logger.LogWarning("Failed to reap container {Name}: {Error}", container.Name, result.StandardError.Trim());
            }
        }

        foreach (var volume in plan.AllVolumes)
        {
            if (await RemoveVolumeAsync(volume, failures, cancellationToken))
            {
                volumesRemoved++;
            }
        }

        return new ReapResult
        {
            ContainersRemoved = containersRemoved,
            VolumesRemoved = volumesRemoved,
            Failures = failures,
        };
    }

    /// <summary>
    /// Discovers every container carrying one of <see cref="RunnerReaperParsing.DiscoveryLabels"/>.
    /// Docker ANDs repeated <c>--filter label=</c> arguments, so this runs one query per key and
    /// unions the ids — the two historical label schemes mark disjoint populations, and a single
    /// combined filter would have returned nothing.
    /// </summary>
    private async Task<List<RunnerContainerInfo>> DiscoverContainersAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();

        foreach (var label in RunnerReaperParsing.DiscoveryLabels)
        {
            var result = await RunAsync($"ps -a --filter label={label} --format {{{{.ID}}}}", cancellationToken);
            if (result.ExitCode != 0)
            {
                _logger.LogWarning("docker ps failed for label {Label}: {Error}", label, result.StandardError.Trim());
                continue;
            }

            foreach (var line in SplitLines(result.StandardOutput))
            {
                if (!ids.Contains(line, StringComparer.Ordinal))
                {
                    ids.Add(line);
                }
            }
        }

        if (ids.Count == 0)
        {
            return new List<RunnerContainerInfo>();
        }

        var inspect = await RunAsync(RunnerReaperParsing.InspectArguments(ids), cancellationToken);

        // A non-zero exit means at least one id vanished between ps and inspect; the lines for the
        // survivors are still on stdout, so parse what came back rather than abandoning the run.
        if (inspect.ExitCode != 0)
        {
            _logger.LogDebug("docker inspect reported errors (continuing with partial output): {Error}",
                inspect.StandardError.Trim());
        }

        var parsed = SplitLines(inspect.StandardOutput)
            .Select(RunnerReaperParsing.ParseInspectLine)
            .Where(c => c is not null)
            .Select(c => c!)
            .ToList();

        // A template that fails for a whole class of containers looks exactly like a clean host, and
        // that is how the `{{.Id}}` spelling stayed hidden for weeks while 382 GB accumulated. Say so
        // out loud when ps found containers that inspect then could not describe.
        if (parsed.Count < ids.Count)
        {
            _logger.LogWarning(
                "docker inspect described {Parsed} of {Found} discovered container(s); the rest are invisible to cleanup: {Error}",
                parsed.Count, ids.Count, inspect.StandardError.Trim());
        }

        return parsed;
    }

    /// <summary>
    /// Fills in <see cref="RunnerContainerInfo.IsIdle"/> for the containers whose fate depends on it:
    /// running runner containers that are already past <see cref="ReapOptions.StaleAfter"/>. Every
    /// other container keeps <c>IsIdle = null</c> and is never reaped on that basis, so a host with
    /// 153 containers pays for a handful of <c>docker top</c> calls, not 153.
    ///
    /// <para>A probe that fails leaves the container busy. The reaper is about to remove a container
    /// it cannot see inside; "I could not tell" has to mean "leave it alone".</para>
    /// </summary>
    private async Task<List<RunnerContainerInfo>> ProbeIdleAsync(
        List<RunnerContainerInfo> containers,
        ReapOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = new List<RunnerContainerInfo>(containers.Count);

        foreach (var container in containers)
        {
            if (!RunnerReaperParsing.NeedsIdleProbe(container, options, now))
            {
                result.Add(container);
                continue;
            }

            var top = await RunAsync(RunnerReaperParsing.TopArguments(container.Id), cancellationToken);
            var idle = top.ExitCode == 0 && RunnerReaperParsing.IsIdleProcessListing(top.StandardOutput);

            if (top.ExitCode != 0)
            {
                _logger.LogDebug("docker top failed for {Id}, treating as busy: {Error}",
                    Short(container.Id), top.StandardError.Trim());
            }
            else
            {
                _logger.LogInformation(
                    "Stale running container {Name} ({Id}), age {Age}: {State}",
                    container.Name, Short(container.Id),
                    container.AgeAt(now), idle ? "idle, will be reaped" : "busy, left alone");
            }

            result.Add(container with { IsIdle = idle });
        }

        return result;
    }

    /// <summary>
    /// Ages the dangling workspace volumes. One <c>docker volume inspect</c> for the whole batch, and
    /// nothing at all when the gate is off — which is every <c>runner cleanup</c> the user types by
    /// hand.
    ///
    /// <para>A failed inspect yields an empty list rather than an unaged one: this is the family that
    /// can hold unpushed work, so not knowing an age has to mean not removing anything.</para>
    /// </summary>
    private async Task<IReadOnlyList<string>> SelectStaleWorkspacesAsync(
        IReadOnlyList<string> dangling,
        ReapOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidates = RunnerReaperParsing.SelectStaleWorkspaceCandidates(dangling, options);
        if (candidates.Count == 0 || options.WorkspaceStaleAfter is not { } gate)
        {
            return Array.Empty<string>();
        }

        var inspect = await RunAsync(RunnerReaperParsing.VolumeInspectArguments(candidates), cancellationToken);

        // Same tolerance as the container inspect: a volume removed between the listing and here
        // makes the call non-zero while the surviving lines are still on stdout.
        if (inspect.ExitCode != 0)
        {
            _logger.LogDebug("docker volume inspect reported errors (continuing with partial output): {Error}",
                inspect.StandardError.Trim());
        }

        var stale = RunnerReaperParsing.SelectStaleWorkspaces(
            SplitLines(inspect.StandardOutput), gate, now);

        // Age makes a volume a candidate; only a clean bill from the work probe makes it reapable.
        // A volume with uncommitted or unpushed work stays for a human to clean up by hand.
        var released = new List<string>(stale.Count);
        var kept = ReadProbeCache(options.WorkspaceProbeCachePath, now);
        var keptBefore = kept.Count;
        foreach (var volume in stale)
        {
            if (kept.ContainsKey(volume))
            {
                continue;
            }

            ProcessResult probe;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                // Backstop for a docker CLI that hangs outside the container's own timeout: the
                // sweep moves on and the volume is kept.
                deadline.CancelAfter(RunnerReaperParsing.WorkProbeTimeout + TimeSpan.FromSeconds(60));
                try
                {
                    probe = await RunAsync(RunnerReaperParsing.WorkspaceWorkProbeArguments(volume), deadline.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    probe = new ProcessResult(124, string.Empty, "work probe timed out");
                }
            }
            if (RunnerReaperParsing.HasUnsavedWork(probe.ExitCode, probe.StandardOutput))
            {
                _logger.LogInformation(
                    "Keeping stale workspace volume {Volume}: it holds work, or the probe could not tell ({Answer})",
                    volume, FirstLine(probe.ExitCode == 0 ? probe.StandardOutput : probe.StandardError));

                // Only a definite answer is remembered. A probe that could not tell — a failed
                // pull, a timeout — is asked again next pass rather than pinned for a week.
                if (probe.ExitCode == 0)
                {
                    kept[volume] = now;
                }
                continue;
            }

            released.Add(volume);
        }

        if (kept.Count != keptBefore)
        {
            WriteProbeCache(options.WorkspaceProbeCachePath, kept);
        }

        if (released.Count > 0)
        {
            _logger.LogInformation(
                "{Released} of {Candidates} dangling workspace volume(s) are older than {Gate}, clean, and will be reaped",
                released.Count, candidates.Count, gate);
        }

        return released;
    }

    /// <summary>How long a "keep" verdict is trusted before the volume is probed again.</summary>
    internal static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromDays(7);

    /// <summary>
    /// Reads the shared verdict cache, dropping entries past <see cref="ProbeCacheTtl"/>. Anything
    /// unreadable is an empty cache: the cost of a bad file is re-probing, never a removal.
    /// </summary>
    private Dictionary<string, DateTimeOffset> ReadProbeCache(string? path, DateTimeOffset now)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return result;
        }

        try
        {
            var entries = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(
                File.ReadAllText(path));
            foreach (var (volume, probedAt) in entries ?? new())
            {
                if (now - probedAt < ProbeCacheTtl)
                {
                    result[volume] = probedAt;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Ignoring unreadable workspace probe cache {Path}: {Error}", path, ex.Message);
        }

        return result;
    }

    private void WriteProbeCache(string? path, Dictionary<string, DateTimeOffset> entries)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(entries));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not write workspace probe cache {Path}: {Error}", path, ex.Message);
        }
    }

    private static string FirstLine(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "no output";

    private async Task<List<string>> ListDanglingVolumesAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync("volume ls -q --filter dangling=true", cancellationToken);
        if (result.ExitCode != 0)
        {
            _logger.LogWarning("docker volume ls failed: {Error}", result.StandardError.Trim());
            return new List<string>();
        }

        return SplitLines(result.StandardOutput);
    }

    /// <summary>
    /// Removes one volume, tolerating the two benign outcomes: the volume never existed (a
    /// devcontainer only materialises the mounts its config declares), and the volume is in use (a
    /// job started between the plan and the removal — Docker refuses, which is the behaviour that
    /// makes a concurrent sweep safe without a lock).
    /// </summary>
    private async Task<bool> RemoveVolumeAsync(string volume, List<string> failures, CancellationToken cancellationToken)
    {
        // No plan has one in it. This is the last line before the only copy of somebody's work.
        if (volume.StartsWith(Threads.ThreadVolumes.NamePrefix, StringComparison.Ordinal)) return false;

        var result = await RunAsync($"volume rm {volume}", cancellationToken);
        if (result.ExitCode == 0)
        {
            _logger.LogInformation("Reaped volume {Volume}", volume);
            return true;
        }

        var error = result.StandardError.Trim();

        if (error.Contains("no such volume", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (error.Contains("volume is in use", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Skipping volume {Volume}: in use by a live container", volume);
            return false;
        }

        failures.Add($"volume {volume}: {error}");
        _logger.LogWarning("Failed to reap volume {Volume}: {Error}", volume, error);
        return false;
    }

    private Task<ProcessResult> RunAsync(string arguments, CancellationToken cancellationToken) =>
        _processRunner.RunAsync("docker", arguments, null, cancellationToken);

    private static List<string> SplitLines(string output) =>
        (output ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    private static string Short(string id) => id.Length > 12 ? id[..12] : id;
}
