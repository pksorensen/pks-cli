using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>Which runner population a container belongs to. See <see cref="RunnerReaperParsing.Classify"/>.</summary>
public enum RunnerContainerKind
{
    /// <summary>Not ours — no recognised label. The VS Code devcontainer lands here, and is never touched.</summary>
    Foreign,

    /// <summary>A per-job container spawned by the runner. Cleaned up automatically.</summary>
    Ephemeral,

    /// <summary>A long-lived named runner container. Persistent by design; only reaped on an explicit opt-in.</summary>
    Named,

    /// <summary>
    /// A devcontainer this CLI spawned, but not one a runner owns — <c>pks claude spawn</c> and
    /// <c>pks vibecast</c> land here. Identified by the <see cref="RunnerReaperParsing.LocalVolumeLabel"/>
    /// that every spawn writes, with none of the runner labels on top. Reported by the plan but only
    /// removed on an explicit opt-in, because an exited one may be a developer's session they intend
    /// to come back to.
    /// </summary>
    Unattributed,
}

/// <summary>One container as seen by the reaper, with the volumes it owns.</summary>
public record RunnerContainerInfo(
    string Id,
    string Name,
    bool IsRunning,
    RunnerContainerKind Kind,
    string DevcontainerId,
    IReadOnlyList<string> MountedVolumes)
{
    /// <summary>
    /// When Docker created the container, or null when <c>.Created</c> could not be parsed. Null is
    /// deliberately the <i>conservative</i> value: age gates treat an unknown creation time as "not
    /// old enough", so a format this parser does not understand can never cause a removal.
    ///
    /// <para>Note this is creation, not last use. A warm named container that has served jobs for a
    /// week is a week old, and the age gate will drop it on the next restart — accepted, because the
    /// only cost is one cold devcontainer build.</para>
    /// </summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// Whether the container's process table looks like a container doing nothing — resolved by
    /// <see cref="RunnerReaperParsing.IsIdleProcessListing"/> from <c>docker top</c>. Null means
    /// "not probed", which is what every container that never reached the age gate stays at, and
    /// null is never reapable.
    /// </summary>
    public bool? IsIdle { get; init; }

    /// <summary>How old the container is at <paramref name="now"/>, or null when unknown.</summary>
    public TimeSpan? AgeAt(DateTimeOffset now) => CreatedAt is { } created ? now - created : null;
}

/// <summary>What a reap run is allowed to touch.</summary>
public record ReapOptions
{
    /// <summary>Report only; perform no removals.</summary>
    public bool DryRun { get; init; }

    /// <summary>Also reap exited <see cref="RunnerContainerKind.Named"/> containers regardless of age.
    /// Off by default: their persistence is deliberate. An exited named container past
    /// <see cref="StaleAfter"/> is reaped without this flag — a warm container that exited a week ago
    /// is not being kept warm for anything.</summary>
    public bool IncludeNamed { get; init; }

    /// <summary>Also reap exited <see cref="RunnerContainerKind.Unattributed"/> devcontainers — ones
    /// this CLI spawned outside a runner. Off by default: they may be a developer's session.</summary>
    public bool IncludeUnattributed { get; init; }

    /// <summary>Also remove <c>claude-code-config-*</c> session transcripts, which Brain/ASF ingests.</summary>
    public bool IncludeTranscripts { get; init; }

    /// <summary>Also remove dangling <c>devcontainer-*</c> workspace volumes, which can hold unpushed
    /// work. Never enabled by the startup sweep.</summary>
    public bool IncludeWorkspaces { get; init; }

    /// <summary>
    /// Age past which a runner container counts as abandoned, whatever its state. Null disables the
    /// age gate entirely, which is what <c>runner cleanup</c> does unless <c>--stale-after</c> is
    /// given; <see cref="PKS.Commands.Runner.RunnerStartupSweep"/> sets it to 24 hours.
    ///
    /// <para>This is the piece that catches what state alone cannot: a runner stopped with Ctrl+C
    /// leaves its job containers <b>running</b> — the runner process owns nothing inside them — so
    /// they are spared by the running-container rule for ever. Measured on the si14agents host on
    /// 2026-09-07: seven such containers, running but with no job in them, holding 267 GB between
    /// their <c>dind-var-lib-docker-*</c> volumes.</para>
    ///
    /// <para>Age alone is not enough to remove a <i>running</i> container — a week-old warm container
    /// may be mid-job right now — so the running path additionally requires the idle probe to agree.
    /// Exited containers need no probe.</para>
    /// </summary>
    public TimeSpan? StaleAfter { get; init; }

    /// <summary>
    /// Age past which a <b>dangling</b> <c>devcontainer-*</c> workspace volume may be removed even
    /// without <see cref="IncludeWorkspaces"/>. Null leaves the family untouchable, which is what
    /// <c>runner cleanup</c> does unless <c>--workspace-stale-after</c> is given;
    /// <see cref="PKS.Commands.Runner.RunnerStartupSweep"/> sets it to 7 days.
    ///
    /// <para>This exists because the workspace family is the one thing nothing ever collected.
    /// <c>DevcontainerSpawnerService.GenerateVolumeName</c> puts a fresh GUID on every spawn, so each
    /// ALP job leaves its own <c>devcontainer-{project}-{hash}</c> behind — measured on the
    /// si14agents host on 2026-10-05: fourteen of them for <c>kjeldager-drift</c> in fifteen days,
    /// about one a day at 2.3 GB each, from a runner started with <c>--no-prompt</c> that could
    /// never be asked.</para>
    ///
    /// <para>Deliberately a separate, longer gate than <see cref="StaleAfter"/>, and deliberately
    /// restricted to <b>dangling</b> volumes. Dangling means no container references the volume at
    /// all, so no job can be resumed from it — but it may still hold a failed job's unpushed commits,
    /// and a week is the window for looking at those. A workspace volume attached to a container
    /// still needs <see cref="IncludeWorkspaces"/>, whatever its age.</para>
    /// </summary>
    public TimeSpan? WorkspaceStaleAfter { get; init; }

    /// <summary>
    /// Where the work probe's "keep" verdicts are remembered, shared by every runner process on the
    /// host. Null probes every candidate every time. A dangling volume is mounted by nothing, so its
    /// verdict cannot change; the cache is what keeps a host with eighty such volumes from starting
    /// eighty probe containers an hour. See <see cref="RunnerReaperParsing.HasUnsavedWork"/>.
    /// </summary>
    public string? WorkspaceProbeCachePath { get; init; }
}

/// <summary>What a reap run intends to do, resolved before anything is removed.</summary>
public record ReapPlan
{
    public IReadOnlyList<RunnerContainerInfo> Containers { get; init; } = Array.Empty<RunnerContainerInfo>();

    /// <summary>Volumes owned by the containers in <see cref="Containers"/>.</summary>
    public IReadOnlyList<string> AttachedVolumes { get; init; } = Array.Empty<string>();

    /// <summary>Dangling volumes in one of our families whose container is already gone — the case
    /// that produced 319 GB of orphaned <c>dind-var-lib-docker-*</c> on the si14agents host.</summary>
    public IReadOnlyList<string> OrphanVolumes { get; init; } = Array.Empty<string>();

    /// <summary>Dangling <c>devcontainer-*</c> workspace volumes past
    /// <see cref="ReapOptions.WorkspaceStaleAfter"/>. Kept apart from <see cref="OrphanVolumes"/>
    /// rather than merged into it because this is the family that can hold unpushed work, and a plan
    /// put up for approval has to say so instead of burying it in a count.</summary>
    public IReadOnlyList<string> StaleWorkspaceVolumes { get; init; } = Array.Empty<string>();

    public bool IsEmpty => Containers.Count == 0 && AttachedVolumes.Count == 0 &&
                           OrphanVolumes.Count == 0 && StaleWorkspaceVolumes.Count == 0;

    /// <summary>Every volume the plan intends to remove, in the order they are removed.</summary>
    public IEnumerable<string> AllVolumes => AttachedVolumes.Concat(OrphanVolumes).Concat(StaleWorkspaceVolumes);
}

/// <summary>What a reap run actually did.</summary>
public record ReapResult
{
    public int ContainersRemoved { get; init; }
    public int VolumesRemoved { get; init; }
    public IReadOnlyList<string> Failures { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Pure parsing and classification for <see cref="IRunnerReaper"/>. Kept separate from the service so
/// the discovery rules — which labels mark our containers, which volumes we own — are unit-testable
/// against captured <c>docker inspect</c> output rather than a live daemon.
/// </summary>
public static class RunnerReaperParsing
{
    /// <summary>The label the agentics.dk runner surface writes on warm containers.</summary>
    public const string FingerprintLabel = "pks.agentics.fingerprint";

    /// <summary>The id-label the GitHub named-runner path writes. Its <i>value</i> is what separates a
    /// persistent named runner from an ephemeral job container, which also carries the key but leaves
    /// it empty.</summary>
    public const string NamedLabel = "pks.runner.name";

    /// <summary>
    /// The id-label <c>DevcontainerSpawnerService</c> puts on <b>every</b> devcontainer it creates,
    /// runner-owned or not. It is the only key that covers the runner path whose <c>IdLabels</c> are
    /// null, which otherwise carries no pks marking at all.
    ///
    /// <para>This is why unifying discovery needed no new label. Adding one looked obvious and would
    /// have been a mistake: these are <c>--id-label</c> values, and the devcontainer CLI both hashes
    /// them into <c>${devcontainerId}</c> and matches on them to find a container to reuse. A new key
    /// would therefore change every existing container's id, break warm reuse on the agentics path,
    /// and orphan the very containers it was added to track.</para>
    ///
    /// <para>The dot matters. VS Code's own devcontainers are labelled <c>devcontainer.config_file</c>
    /// and <c>devcontainer.local_folder</c> (underscore); the dotted <c>local.volume</c> form is ours.
    /// Verified on the si14agents host 2026-08-24: 26 containers matched this filter and the VS Code
    /// devcontainer <c>vigorous_sanderson</c> — 171.6 GB, the single largest container on the box —
    /// was not one of them.</para>
    /// </summary>
    public const string LocalVolumeLabel = "devcontainer.local.volume";

    /// <summary>
    /// Every label key the reaper searches on. Docker ANDs multiple <c>--filter label=</c> arguments,
    /// so discovery runs one <c>docker ps</c> per key and unions the results.
    ///
    /// <para>The two runner keys are disjoint populations, not synonyms — measured on the si14agents
    /// host 2026-08-24: 10 containers carried the fingerprint label, 10 carried the named label, and
    /// no container carried both. A reaper filtering on only one of them, which is what shipped, was
    /// blind to half the fleet. <see cref="LocalVolumeLabel"/> covered all 25.</para>
    /// </summary>
    public static readonly IReadOnlyList<string> DiscoveryLabels = new[]
    {
        FingerprintLabel,
        NamedLabel,
        LocalVolumeLabel,
    };

    /// <summary>
    /// <c>docker inspect</c> format string. Labels come last so a <c>|</c> inside a label value cannot
    /// shift a field, and the template contains no inner double quotes so it can be quoted whole.
    ///
    /// <para>It does contain a space, in <c>{{json .Config.Labels}}</c>, and that space is a trap:
    /// <see cref="ProcessRunner"/> assigns the argument string to <c>ProcessStartInfo.Arguments</c>,
    /// which .NET splits on whitespace, so an unquoted template reaches docker as two arguments and
    /// dies with <c>template parsing error: unclosed action</c> — exit 64, empty stdout, and a reaper
    /// that silently finds no containers at all. Always build the argument string with
    /// <see cref="InspectArguments"/> rather than interpolating this constant directly.</para>
    ///
    /// <para>The first field must be <c>{{.ID}}</c>, never <c>{{.Id}}</c>, and the spelling is
    /// load-bearing. <c>docker inspect</c> runs the template against a typed struct first and falls
    /// back to the raw JSON map when that fails; <c>.Id</c> exists only on the map, so it forces the
    /// fallback, and in map mode <c>{{range .Mounts}}{{.Name}}</c> dies with
    /// <c>map has no entry for key "Name"</c> for every container that has a bind mount. Measured on
    /// the si14agents host 2026-09-07: 100 of 153 containers produced no line at all, including all
    /// 25 runner-labelled ones, so the reaper reported "0 containers" on a host with 382 GB to
    /// reclaim. <c>{{.ID}}</c> keeps the whole template on the typed path: 153 of 153.</para>
    /// </summary>
    public const string InspectFormat =
        "{{.ID}}|{{.State.Running}}|{{.Created}}|{{.Name}}|{{range .Mounts}}{{.Name}};{{end}}|{{json .Config.Labels}}";

    /// <summary>
    /// Builds the full <c>docker inspect</c> argument string for <paramref name="containerIds"/>,
    /// with <see cref="InspectFormat"/> quoted so it survives .NET argument splitting.
    /// </summary>
    public static string InspectArguments(params string[] containerIds) =>
        $"inspect --format \"{InspectFormat}\" {string.Join(' ', containerIds)}";

    /// <inheritdoc cref="InspectArguments(string[])"/>
    public static string InspectArguments(IEnumerable<string> containerIds) =>
        InspectArguments(containerIds.ToArray());

    /// <summary>
    /// Parses one line of <see cref="InspectFormat"/> output. Returns null for blank or malformed
    /// lines — a garbled line must drop the container from the plan, never fall through to a removal
    /// with half-parsed fields.
    /// </summary>
    public static RunnerContainerInfo? ParseInspectLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var parts = line.Split('|', 6);
        if (parts.Length < 6)
        {
            return null;
        }

        var id = parts[0].Trim();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var isRunning = bool.TryParse(parts[1].Trim(), out var running) && running;
        var createdAt = ParseCreated(parts[2]);
        var name = parts[3].Trim().TrimStart('/');

        var volumes = parts[4]
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var labels = ParseLabels(parts[5]);

        return new RunnerContainerInfo(
            id,
            name,
            isRunning,
            Classify(labels),
            DevcontainerVolumes.DevcontainerIdFromMounts(volumes),
            volumes)
        {
            CreatedAt = createdAt,
        };
    }

    /// <summary>
    /// Parses the <c>.Created</c> field. Docker emits RFC 3339 with <b>nine</b> fractional digits
    /// (<c>2026-08-30T09:12:20.641972506Z</c>), one more than .NET's parser accepts in some framework
    /// versions, so an over-long fraction is truncated to seven rather than being allowed to fail.
    /// Anything still unparseable returns null, which the age gate reads as "not old enough" — the
    /// whole feature no-ops rather than removing a container whose age it does not know.
    /// </summary>
    public static DateTimeOffset? ParseCreated(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        var dot = value.IndexOf('.');
        if (dot >= 0)
        {
            var end = dot + 1;
            while (end < value.Length && char.IsAsciiDigit(value[end]))
            {
                end++;
            }

            if (end - dot - 1 > 7)
            {
                var truncated = value[..(dot + 8)] + value[end..];
                if (DateTimeOffset.TryParse(truncated, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var fallback))
                {
                    return fallback;
                }
            }
        }

        return null;
    }

    private static Dictionary<string, string> ParseLabels(string json)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var trimmed = json.Trim();
        if (trimmed.Length == 0 || trimmed == "null")
        {
            return labels;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return labels;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                labels[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.ToString();
            }
        }
        catch (JsonException)
        {
            // A container whose labels we cannot read is treated as unlabelled, i.e. Foreign.
        }

        return labels;
    }

    /// <summary>
    /// Decides which population a container belongs to from its labels.
    ///
    /// <para><see cref="NamedLabel"/> with a non-empty value means the named path. The value matters:
    /// ephemeral spawns can carry the key with an empty value, and an empty-valued key is what made
    /// four ephemeral containers look persistent on the si14agents host.</para>
    /// </summary>
    public static RunnerContainerKind Classify(IReadOnlyDictionary<string, string> labels)
    {
        if (labels is null)
        {
            return RunnerContainerKind.Foreign;
        }

        // First, because a thread's container also carries labels of the other kinds. It holds work
        // that is nowhere else and is long-lived on purpose.
        if (labels.ContainsKey(Threads.ThreadVolumes.Label))
        {
            return RunnerContainerKind.Foreign;
        }

        if (labels.TryGetValue(NamedLabel, out var named) && !string.IsNullOrWhiteSpace(named))
        {
            return RunnerContainerKind.Named;
        }

        if (labels.ContainsKey(FingerprintLabel) || labels.ContainsKey(NamedLabel))
        {
            return RunnerContainerKind.Ephemeral;
        }

        if (labels.ContainsKey(LocalVolumeLabel))
        {
            return RunnerContainerKind.Unattributed;
        }

        return RunnerContainerKind.Foreign;
    }

    /// <summary>
    /// Whether the container is older than <see cref="ReapOptions.StaleAfter"/>. False whenever the
    /// option is off or the creation time is unknown, so both gaps fail closed.
    /// </summary>
    public static bool IsStale(RunnerContainerInfo container, ReapOptions options, DateTimeOffset now) =>
        options.StaleAfter is { } after && container.AgeAt(now) is { } age && age >= after;

    /// <summary>
    /// Whether this container has to be probed with <c>docker top</c> before
    /// <see cref="ShouldReap"/> can decide. Only running runner containers past the age gate qualify
    /// — a handful on a host with 153 containers — because the probe costs a process each.
    /// </summary>
    public static bool NeedsIdleProbe(RunnerContainerInfo container, ReapOptions options, DateTimeOffset now) =>
        container.IsRunning
        && container.IsIdle is null
        && container.Kind is RunnerContainerKind.Ephemeral or RunnerContainerKind.Named
        && IsStale(container, options, now);

    /// <summary>
    /// Decides whether a discovered container is in scope for reaping. Anything
    /// <see cref="RunnerContainerKind.Foreign"/> is always spared, which is what keeps a developer's
    /// VS Code devcontainer out of the plan, and so is
    /// <see cref="RunnerContainerKind.Unattributed"/> unless explicitly opted in — those are
    /// <c>pks claude spawn</c> and <c>pks vibecast</c> sessions, which are long-lived on purpose and
    /// so must never be caught by an age rule.
    ///
    /// <para>A <b>running</b> container is reapable only when all three of age, kind and the idle
    /// probe agree. Without the age gate a runner stopped with Ctrl+C could never be cleaned up at
    /// all: its job containers keep running, so state alone spares them for ever.</para>
    /// </summary>
    public static bool ShouldReap(RunnerContainerInfo container, ReapOptions options, DateTimeOffset? now = null)
    {
        var stale = IsStale(container, options, now ?? DateTimeOffset.UtcNow);

        if (container.IsRunning)
        {
            // Never on age alone: a warm named container can be a week old and mid-job right now.
            return stale
                && container.IsIdle == true
                && container.Kind is RunnerContainerKind.Ephemeral or RunnerContainerKind.Named;
        }

        return container.Kind switch
        {
            RunnerContainerKind.Ephemeral => true,
            RunnerContainerKind.Named => options.IncludeNamed || stale,
            RunnerContainerKind.Unattributed => options.IncludeUnattributed,
            _ => false,
        };
    }

    /// <summary>
    /// The argument string for the idle probe. <c>-eo pid,args</c> so the full command line is
    /// visible: the marker that matters — <c>./run.sh --jitconfig …</c> — is an argument, not a
    /// process name.
    /// </summary>
    public static string TopArguments(string containerId) => $"top {containerId} -eo pid,args";

    /// <summary>
    /// The complete process table of a container that is doing nothing: the devcontainer's own
    /// keep-alive, the docker-in-docker daemon, and their children.
    ///
    /// <para>This is an <b>allowlist</b>, and that direction is deliberate. Blocklisting job markers
    /// (<c>run.sh</c>, <c>Runner.Listener</c>) only covers the GitHub surface — the same sweep runs
    /// from <c>pks agentics runner</c>, where a container mid-job shows <c>claude</c>, <c>tmux</c> and
    /// <c>ttyd</c> instead, matches no blocklist entry, and would read as idle while it works. With an
    /// allowlist an unrecognised process means busy, and a false "busy" costs one skipped cleanup
    /// while a false "idle" kills a running job.</para>
    /// </summary>
    public static readonly IReadOnlyList<string> IdleProcessMarkers = new[]
    {
        "docker-init",
        "echo Container started",   // the devcontainer keep-alive: sh -c echo … trap … while sleep 1
        "dockerd",
        "containerd",               // covers containerd-shim-runc-v2
        "docker-proxy",
        "sleep",
        "ps -eo",                   // the probe's own process, on some ps builds
    };

    /// <summary>
    /// Reads <c>docker top</c> output and answers whether the container looks idle. Only the
    /// baseline processes in <see cref="IdleProcessMarkers"/> may appear; anything else, or output
    /// this cannot make sense of, means busy.
    /// </summary>
    public static bool IsIdleProcessListing(string? dockerTopOutput)
    {
        var lines = (dockerTopOutput ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        // Header plus at least one process. Anything shorter is output we do not understand, and an
        // unreadable process table must never be read as "safe to remove".
        if (lines.Count < 2)
        {
            return false;
        }

        foreach (var line in lines.Skip(1))
        {
            if (!IdleProcessMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Filters a container's mounts down to the volumes the reaper owns and may remove. The workspace
    /// volume is included only under <see cref="ReapOptions.IncludeWorkspaces"/>, and transcripts only
    /// under <see cref="ReapOptions.IncludeTranscripts"/>.
    /// </summary>
    public static IReadOnlyList<string> ReapableVolumes(RunnerContainerInfo container, ReapOptions options)
    {
        var result = new List<string>();

        foreach (var volume in container.MountedVolumes)
        {
            if (DevcontainerVolumes.IsTranscript(volume))
            {
                if (options.IncludeTranscripts)
                {
                    result.Add(volume);
                }
                continue;
            }

            if (DevcontainerVolumes.IsReapable(volume))
            {
                result.Add(volume);
                continue;
            }

            if (DevcontainerVolumes.IsWorkspace(volume) && options.IncludeWorkspaces)
            {
                result.Add(volume);
            }
        }

        // The container may not have mounted every sibling its id implies (config drift between the
        // image that created it and the one running now), so add the derived names too. Removing a
        // volume that does not exist is a no-op the caller tolerates.
        if (!string.IsNullOrEmpty(container.DevcontainerId))
        {
            foreach (var sibling in DevcontainerVolumes.SiblingsFor(container.DevcontainerId, options.IncludeTranscripts))
            {
                if (!result.Contains(sibling, StringComparer.Ordinal))
                {
                    result.Add(sibling);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// From a <c>docker volume ls -qf dangling=true</c> listing, the volumes in one of our families
    /// that no container owns any more. Workspace volumes are excluded unless explicitly opted in,
    /// because that is the family that can hold unpushed work.
    /// </summary>
    public static IReadOnlyList<string> SelectOrphanVolumes(IEnumerable<string> danglingVolumes, ReapOptions options)
    {
        var result = new List<string>();

        foreach (var raw in danglingVolumes ?? Array.Empty<string>())
        {
            var volume = raw?.Trim();
            if (string.IsNullOrEmpty(volume))
            {
                continue;
            }

            if (DevcontainerVolumes.IsTranscript(volume))
            {
                if (options.IncludeTranscripts)
                {
                    result.Add(volume);
                }
                continue;
            }

            if (DevcontainerVolumes.IsReapable(volume))
            {
                result.Add(volume);
                continue;
            }

            if (DevcontainerVolumes.IsWorkspace(volume) && options.IncludeWorkspaces)
            {
                result.Add(volume);
            }
        }

        return result;
    }

    /// <summary>
    /// The dangling workspace volumes whose age still has to be checked, when
    /// <see cref="ReapOptions.WorkspaceStaleAfter"/> is set and <see cref="ReapOptions.IncludeWorkspaces"/>
    /// is not. With the flag there is nothing to check — every dangling workspace volume is already in
    /// <see cref="SelectOrphanVolumes"/>'s result — so this returns nothing and spares the inspect call.
    /// </summary>
    public static IReadOnlyList<string> SelectStaleWorkspaceCandidates(
        IEnumerable<string> danglingVolumes, ReapOptions options)
    {
        if (options.WorkspaceStaleAfter is null || options.IncludeWorkspaces)
        {
            return Array.Empty<string>();
        }

        return (danglingVolumes ?? Array.Empty<string>())
            .Select(raw => raw?.Trim())
            .Where(volume => !string.IsNullOrEmpty(volume) && DevcontainerVolumes.IsWorkspace(volume!))
            .Select(volume => volume!)
            .ToList();
    }

    /// <summary>
    /// Quoted for the same reason as <see cref="InspectFormat"/>: the template contains no space
    /// today, but the quoting is what makes adding a field later safe rather than silently fatal.
    /// </summary>
    public const string VolumeInspectFormat = "{{.Name}}|{{.CreatedAt}}";

    /// <inheritdoc cref="VolumeInspectFormat"/>
    public static string VolumeInspectArguments(IEnumerable<string> volumes) =>
        $"volume inspect --format \"{VolumeInspectFormat}\" {string.Join(' ', volumes)}";

    /// <summary>The image the work probe runs in: git plus a shell and busybox timeout. Pinned by
    /// digest, because this image decides what gets deleted.</summary>
    public const string WorkProbeImage =
        "alpine/git@sha256:e4b3f90659bd0bb4f68a3ebbefe976ec5d7b65e9299ec7f11448ecb876b719ec";

    /// <summary>
    /// The shell script the work probe runs against a workspace volume mounted read-only at
    /// <c>/w</c>. Prints one line per repository with work in it — <c>DIRTY</c> for uncommitted
    /// changes, <c>UNPUSHED</c> for commits reachable from any local ref — a branch, a detached HEAD,
    /// the stash, a tag — that no remote-tracking ref contains,
    /// <c>UNKNOWN</c> for a repository git cannot read — and <c>CLEAN</c> only when none did (also when there is no repository at all).
    /// Globbing is off (<c>set -f</c>) so <c>safe.directory=*</c> stays literal; a path with a space
    /// breaks the word split, fails <c>rev-parse</c> and is reported <c>UNKNOWN</c> — kept.
    ///
    /// <para>The two files the runner writes into every checkout itself
    /// (<c>devcontainer-lock.json</c>, <c>override-config-devcontainer*</c>) are not work and are
    /// ignored; on the si14agents host on 2026-12-13 they were the only change in most of the 150
    /// job workspaces checked by hand.</para>
    ///
    /// <para>Written without double quotes or backslashes because it travels as one double-quoted
    /// argument through <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/>.</para>
    /// </summary>
    public const string WorkProbeScript =
        "set -f; w=; for d in $(find /w -maxdepth 4 -name .git 2>/dev/null); do " +
        "r=${d%/.git}; G='git -c safe.directory=* -C '$r; " +
        "if ! $G rev-parse --git-dir >/dev/null 2>&1; then echo UNKNOWN $r; w=1; continue; fi; " +
        "if $G status --porcelain 2>/dev/null | grep -vE 'devcontainer-lock.json|override-config-devcontainer' | grep -q .; then echo DIRTY $r; w=1; fi; " +
        "u=$($G log --all --not --remotes --format=%h -1 2>/dev/null); " +
        "if [ ${#u} -gt 0 ]; then echo UNPUSHED $r; w=1; fi; " +
        "done; if [ ${#w} -eq 0 ]; then echo CLEAN; fi";

    /// <summary>
    /// The <c>docker run</c> arguments for the work probe. The volume is mounted <b>read-only</b>:
    /// the probe decides whether something may be deleted, and must not be able to change the answer.
    /// </summary>
    public static string WorkspaceWorkProbeArguments(string volume) =>
        $"run --rm --network none --entrypoint timeout -v {volume}:/w:ro {WorkProbeImage} " +
        $"{(int)WorkProbeTimeout.TotalSeconds} sh -c \"{WorkProbeScript}\"";

    /// <summary>
    /// How long the probe may run inside its container before busybox <c>timeout</c> kills it. A
    /// killed probe exits non-zero, which <see cref="HasUnsavedWork"/> reads as "keep". On a busy
    /// RAID5 array a workspace with a large checkout took tens of seconds on 2026-12-13.
    /// </summary>
    public static readonly TimeSpan WorkProbeTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Whether the work probe's answer means the volume must be kept. Only an exit code of zero with
    /// <c>CLEAN</c> or <c>NO-REPO</c> as the <b>only</b> output releases it: a failed pull, a timeout,
    /// empty output or a line this does not recognise all mean "keep it for a human to look at".
    /// </summary>
    public static bool HasUnsavedWork(int exitCode, string? stdout)
    {
        if (exitCode != 0)
        {
            return true;
        }

        var lines = (stdout ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return lines.Length == 0 || lines.Any(l => l is not ("CLEAN" or "NO-REPO"));
    }

    /// <summary>
    /// From <see cref="VolumeInspectFormat"/> output, the volumes older than <paramref name="gate"/>.
    ///
    /// <para>A line whose timestamp will not parse is <b>skipped</b>, not treated as old. "I could not
    /// tell how old this is" has to mean "leave it alone" for the one family that can hold unpushed
    /// work — the same rule the idle probe follows for containers.</para>
    ///
    /// <para><c>CreatedAt</c> is the only timestamp Docker keeps for a volume; there is no last-used.
    /// For this family that is the right clock anyway, because the volume is created once per job and
    /// never reused.</para>
    /// </summary>
    public static IReadOnlyList<string> SelectStaleWorkspaces(
        IEnumerable<string> inspectLines, TimeSpan gate, DateTimeOffset now)
    {
        var result = new List<string>();

        foreach (var raw in inspectLines ?? Array.Empty<string>())
        {
            var line = raw?.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var separator = line.LastIndexOf('|');
            if (separator <= 0 || separator == line.Length - 1)
            {
                continue;
            }

            var name = line[..separator].Trim();
            if (name.Length == 0 || !DevcontainerVolumes.IsWorkspace(name))
            {
                continue;
            }

            if (!DateTimeOffset.TryParse(
                    line[(separator + 1)..].Trim(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var createdAt))
            {
                continue;
            }

            if (now - createdAt >= gate)
            {
                result.Add(name);
            }
        }

        return result;
    }
}
