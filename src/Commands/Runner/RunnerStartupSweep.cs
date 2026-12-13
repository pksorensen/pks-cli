using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Commands.Runner;

/// <summary>
/// What a runner does about its predecessor's leftovers as it comes up.
///
/// <para>This is the piece that was missing entirely. Job-end cleanup only runs when a job ends
/// normally; a runner killed by a reboot, an OOM or a <c>docker kill</c> never reaches it, and
/// nothing else ever looked. On the si14agents host that left eleven dead containers and 231
/// orphaned volumes accumulating since the 2026-08-21 reboot, with no code path that would ever
/// have removed them. Startup is the one moment a runner can be sure its own previous jobs are
/// over.</para>
/// </summary>
public static class RunnerStartupSweep
{
    /// <summary>How old a runner container has to be before a startup sweep will claim it.</summary>
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// Overrides <see cref="DefaultStaleAfter"/>, in hours. Zero or negative turns the age gate off
    /// entirely, which restores the pre-24h behaviour for a host that wants it.
    /// </summary>
    public const string StaleAfterEnvironmentVariable = "PKS_RUNNER_STALE_AFTER_HOURS";

    /// <summary>
    /// How old a <b>dangling</b> workspace volume has to be before the periodic sweep will claim it
    /// (and then only with no uncommitted or unpushed work in it).
    /// Longer than <see cref="DefaultStaleAfter"/> on purpose: this is the family that can hold a
    /// failed job's unpushed commits, and a week is the window for looking at them.
    /// </summary>
    public static readonly TimeSpan DefaultWorkspaceStaleAfter = TimeSpan.FromDays(7);

    /// <summary>
    /// Overrides <see cref="DefaultWorkspaceStaleAfter"/>, in hours. Zero or negative leaves the
    /// workspace family untouched, which is how it behaved before it had a gate at all.
    /// </summary>
    public const string WorkspaceStaleAfterEnvironmentVariable = "PKS_RUNNER_WORKSPACE_STALE_AFTER_HOURS";

    /// <summary>
    /// Overrides how the sweep decides: <c>ask</c>, <c>auto</c> or <c>off</c>. See
    /// <see cref="ResolveMode"/> for what each means and what an unset value falls back to.
    /// </summary>
    public const string ModeEnvironmentVariable = "PKS_RUNNER_CLEANUP";

    /// <summary>What the runner does when its startup scan finds something stale.</summary>
    public enum StartupCleanupMode
    {
        /// <summary>Show the plan and ask. The default whenever somebody is at the terminal.</summary>
        Ask,

        /// <summary>Reap without asking. The default when nothing can answer a prompt.</summary>
        Auto,

        /// <summary>Report what was found and touch nothing.</summary>
        Off,
    }

    /// <summary>
    /// Finds exited ephemeral job containers, abandoned old ones, and orphaned volumes — then, by
    /// default, <b>asks</b> before removing them.
    ///
    /// <para>Asking is the point: a host fills up between one runner restart and the next, and
    /// nobody remembers to run <c>runner cleanup</c> on a schedule. Startup is when the leftovers
    /// are provably idle and when the person who just pressed Ctrl+C is still watching. The plan is
    /// rendered first, so the answer is given against the same table
    /// <c>runner cleanup --dry-run --stale-after 24</c> prints.</para>
    ///
    /// <para>When the console cannot take an answer — a service unit, a redirected pipe, CI — there
    /// is nobody to ask, so the sweep reaps unattended as it did before. <c>PKS_RUNNER_CLEANUP</c>
    /// forces either behaviour, and <c>off</c> reduces it to a one-line report.</para>
    ///
    /// <para>Conservative by construction: devcontainers spawned outside a runner, session
    /// transcripts and workspace volumes are all left alone — reclaiming those is what the explicit
    /// <c>runner cleanup</c> flags are for. Failures are reported and swallowed, because a volume
    /// that cannot be removed must never stop a runner from starting.</para>
    ///
    /// <para>What it does claim, and did not before, is anything older than
    /// <see cref="DefaultStaleAfter"/> — including a <b>running</b> container, once
    /// <c>docker top</c> confirms nothing is happening inside it. That is the Ctrl+C case: killing a
    /// runner leaves its job containers running with no job in them, and a state-only rule spares
    /// those for ever. Fourteen of them held 336 GB on the si14agents host on 2026-09-07.</para>
    /// </summary>
    /// <param name="surface">
    /// The command branch this runner was started from (<c>github</c>, <c>agentics</c>), used only to
    /// print a follow-up command the user can actually type.
    /// </param>
    /// <param name="canPrompt">
    /// Whether a question can be answered at all. Left null it is detected by
    /// <see cref="RunnerPrompting.CanPrompt"/>; pass false wherever the caller already knows better,
    /// such as a runner launched with <c>--no-prompt</c> into a tmux pane, which has a real terminal
    /// and nobody watching it.
    /// </param>
    public static async Task RunAsync(
        IRunnerReaper reaper,
        IAnsiConsole console,
        string surface = "github",
        bool? canPrompt = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var staleAfter = ResolveStaleAfter();
            // No workspace pass here. Each stale workspace costs a git probe container, and on a
            // host where twenty runners come up together after a deploy every one of them would
            // probe the same eighty volumes at once — fifteen minutes of blocked startup each on
            // 2026-12-13. RunnerPeriodicSweep owns that pass, one process per host per interval.
            TimeSpan? workspaceStaleAfter = null;
            var options = new ReapOptions
            {
                StaleAfter = staleAfter,
            };
            var plan = await reaper.PlanAsync(options, cancellationToken);

            // Silence is the normal case: a runner that comes up on a clean host says nothing.
            if (plan.IsEmpty)
            {
                return;
            }

            var volumeCount = plan.AttachedVolumes.Count + plan.OrphanVolumes.Count +
                              plan.StaleWorkspaceVolumes.Count;
            var hint = CleanupHint(surface, staleAfter, workspaceStaleAfter);

            var mode = ResolveMode(canPrompt ?? RunnerPrompting.CanPrompt(console));

            if (mode == StartupCleanupMode.Off)
            {
                console.MarkupLine(
                    $"[grey]Startup cleanup is off: {plan.Containers.Count} stale container(s) and " +
                    $"{volumeCount} volume(s) left in place. Run [/][cyan]{hint}[/][grey] to reclaim them.[/]");
                return;
            }

            if (mode == StartupCleanupMode.Ask)
            {
                console.MarkupLine(
                    $"[yellow]Found {plan.Containers.Count} stale runner container(s) and {volumeCount} " +
                    $"volume(s) from earlier runs.[/]");

                RunnerPlanRenderer.Render(console, plan);

                // Default yes, unlike `runner cleanup`'s prompt. That command has no age gate and can
                // be pointed at far more; this one has already excluded transcripts, workspace volumes
                // and anything younger than the gate, and the problem it exists to solve is that the
                // cleanup never gets run at all.
                if (!console.Confirm(
                        $"Clean up {plan.Containers.Count} container(s) and {volumeCount} volume(s) now?",
                        defaultValue: true))
                {
                    console.MarkupLine($"[grey]Left in place. Run [/][cyan]{hint}[/][grey] when you want it.[/]");
                    return;
                }
            }

            // The approved plan, not a fresh one. A container sitting just under the age gate while
            // the prompt is on screen can cross it before the answer arrives, and removing it would
            // mean removing something that was never on the list the user said yes to.
            var result = await reaper.ReapAsync(plan, cancellationToken);

            if (result.ContainersRemoved > 0 || result.VolumesRemoved > 0)
            {
                console.MarkupLine(
                    $"[grey]Startup cleanup: removed {result.ContainersRemoved} stale container(s) " +
                    $"and {result.VolumesRemoved} orphaned volume(s).[/]");
            }

            foreach (var failure in result.Failures)
            {
                console.MarkupLine($"[grey]Startup cleanup skipped: {failure.EscapeMarkup()}[/]");
            }
        }
        catch (Exception ex)
        {
            console.MarkupLine($"[grey]Startup cleanup failed (continuing): {ex.Message.EscapeMarkup()}[/]");
        }
    }

    /// <summary>
    /// The command that reproduces this sweep by hand. It is honest by construction: passing
    /// <c>--stale-after</c> with the resolved hours builds the same <see cref="ReapOptions"/> the
    /// sweep just used.
    /// </summary>
    internal static string CleanupHint(string surface, TimeSpan? staleAfter, TimeSpan? workspaceStaleAfter = null)
    {
        var command = $"pks {surface} runner cleanup";

        if (staleAfter is { } stale)
        {
            command += $" --stale-after {Hours(stale)}";
        }

        if (workspaceStaleAfter is { } workspace)
        {
            command += $" --workspace-stale-after {Hours(workspace)}";
        }

        return command;

        static string Hours(TimeSpan value) =>
            value.TotalHours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads <see cref="ModeEnvironmentVariable"/>. Unset — the normal case — means ask when the
    /// console can take an answer and reap unattended when it cannot: a runner started by hand has
    /// somebody watching, while one started by a service unit or a pipe does not, and refusing to
    /// clean up there would put the host back where it started. An unrecognised value is treated as
    /// unset for the same reason a bad <see cref="StaleAfterEnvironmentVariable"/> is: this is a
    /// runner's startup path, and a typo must not stop it coming up.
    /// </summary>
    internal static StartupCleanupMode ResolveMode(bool interactive, string? raw = null)
    {
        raw ??= Environment.GetEnvironmentVariable(ModeEnvironmentVariable);

        return raw?.Trim().ToLowerInvariant() switch
        {
            "ask" or "prompt" or "confirm" => StartupCleanupMode.Ask,
            "auto" or "always" or "yes" or "1" or "true" => StartupCleanupMode.Auto,
            "off" or "never" or "no" or "0" or "false" => StartupCleanupMode.Off,
            _ => interactive ? StartupCleanupMode.Ask : StartupCleanupMode.Auto,
        };
    }

    /// <summary>
    /// Reads <see cref="StaleAfterEnvironmentVariable"/>, falling back to
    /// <see cref="DefaultStaleAfter"/>. An unparseable value is treated as unset rather than as a
    /// reason to fail: this runs on the startup path of a runner, where a typo in the environment
    /// must not stop the runner coming up.
    /// </summary>
    internal static TimeSpan? ResolveStaleAfter(string? raw = null) =>
        ResolveGate(raw ?? Environment.GetEnvironmentVariable(StaleAfterEnvironmentVariable), DefaultStaleAfter);

    /// <inheritdoc cref="ResolveStaleAfter"/>
    internal static TimeSpan? ResolveWorkspaceStaleAfter(string? raw = null) =>
        ResolveGate(
            raw ?? Environment.GetEnvironmentVariable(WorkspaceStaleAfterEnvironmentVariable),
            DefaultWorkspaceStaleAfter);

    private static TimeSpan? ResolveGate(string? raw, TimeSpan fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var hours))
        {
            return fallback;
        }

        return hours <= 0 ? null : TimeSpan.FromHours(hours);
    }
}
