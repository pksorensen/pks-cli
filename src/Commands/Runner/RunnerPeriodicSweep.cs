using PKS.Infrastructure.Services.Runner;

namespace PKS.Commands.Runner;

/// <summary>
/// The sweep a runner repeats for as long as it is up.
///
/// <para><see cref="RunnerStartupSweep"/> only runs when a runner starts, and a runner that works is
/// never restarted. On the si14agents host on 2026-12-13 runners eight days up had left 171 job
/// containers and ~500 GB behind with no code path that would ever have looked at them. This loop is
/// the "cleanup after time, at minimum": a job container is not removed when its job ends — it may be
/// resumed — but once it is past <see cref="RunnerStartupSweep.DefaultStaleAfter"/> and
/// <c>docker top</c> shows nothing running in it, the next pass takes it.</para>
///
/// <para>Same gates as the startup sweep, never a prompt: there is nobody to answer one mid-run.
/// <c>PKS_RUNNER_CLEANUP=off</c> turns it off along with the startup sweep; any other mode reaps.
/// Workspace volumes are only taken dangling, past
/// <see cref="RunnerStartupSweep.DefaultWorkspaceStaleAfter"/>, and with no uncommitted or unpushed
/// work in them — see <see cref="RunnerReaperParsing.HasUnsavedWork"/>. Shared Claude data
/// (<c>pks-claude-*</c>) and session transcripts are in no family the reaper owns.</para>
///
/// <para>Every runner on a host runs its own loop over the same containers. That is safe without a
/// lock: a busy container fails the idle probe, a container another runner already removed fails
/// <c>docker rm</c> harmlessly, and Docker refuses to remove a volume a live container uses.</para>
/// </summary>
public static class RunnerPeriodicSweep
{
    /// <summary>How often a running runner sweeps.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

    /// <summary>Overrides <see cref="DefaultInterval"/>, in hours. Zero or negative disables the loop.</summary>
    public const string IntervalEnvironmentVariable = "PKS_RUNNER_SWEEP_INTERVAL_HOURS";

    /// <summary>The host-wide directory the sweep's shared state lives in.</summary>
    private static string StateDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pks-cli", "runners");

    /// <summary>Touched by whichever runner process swept last; see <see cref="TryClaimPass"/>.</summary>
    internal static string DefaultStampPath => Path.Combine(StateDirectory, "periodic-sweep.stamp");

    /// <summary>The shared work-probe verdict cache; see <see cref="ReapOptions.WorkspaceProbeCachePath"/>.</summary>
    internal static string DefaultProbeCachePath => Path.Combine(StateDirectory, "workspace-probe-cache.json");

    /// <summary>Reads <see cref="IntervalEnvironmentVariable"/>; an unparseable value means the default.</summary>
    internal static TimeSpan? ResolveInterval(string? raw = null)
    {
        raw ??= Environment.GetEnvironmentVariable(IntervalEnvironmentVariable);

        if (string.IsNullOrWhiteSpace(raw) ||
            !double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var hours))
        {
            return DefaultInterval;
        }

        return hours <= 0 ? null : TimeSpan.FromHours(hours);
    }

    /// <summary>
    /// Starts the loop in the background, or returns null when it is disabled. The caller owns the
    /// token; cancelling it stops the loop.
    /// </summary>
    public static Task? Start(IRunnerReaper reaper, Action<string> report, CancellationToken cancellationToken)
    {
        if (ResolveInterval() is not { } interval)
        {
            return null;
        }

        return Task.Run(() => RunLoopAsync(reaper, report, interval, cancellationToken,
            stampPath: DefaultStampPath, probeCachePath: DefaultProbeCachePath), CancellationToken.None);
    }

    /// <summary>
    /// Waits <paramref name="interval"/>, sweeps, repeats, until cancelled. The first pass waits a
    /// full interval because the startup sweep has just run. Never throws.
    /// </summary>
    internal static async Task RunLoopAsync(
        IRunnerReaper reaper,
        Action<string> report,
        TimeSpan interval,
        CancellationToken cancellationToken,
        string? modeRaw = null,
        string? stampPath = null,
        string? probeCachePath = null)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await RunOnceAsync(reaper, report, modeRaw, cancellationToken, stampPath, interval, probeCachePath);
        }
    }

    /// <summary>
    /// One pass. Reports only when something was removed or failed; never throws. Skipped when any
    /// runner process on the host swept within the last <paramref name="interval"/>.
    /// </summary>
    internal static async Task RunOnceAsync(
        IRunnerReaper reaper,
        Action<string> report,
        string? modeRaw = null,
        CancellationToken cancellationToken = default,
        string? stampPath = null,
        TimeSpan? interval = null,
        string? probeCachePath = null)
    {
        if (RunnerStartupSweep.ResolveMode(interactive: false, modeRaw) == RunnerStartupSweep.StartupCleanupMode.Off)
        {
            return;
        }

        if (stampPath is not null && interval is { } window && !TryClaimPass(stampPath, window))
        {
            return;
        }

        try
        {
            var result = await reaper.ReapAsync(new ReapOptions
            {
                StaleAfter = RunnerStartupSweep.ResolveStaleAfter(),
                WorkspaceStaleAfter = RunnerStartupSweep.ResolveWorkspaceStaleAfter(),
                WorkspaceProbeCachePath = probeCachePath,
            }, cancellationToken);

            if (result.ContainersRemoved > 0 || result.VolumesRemoved > 0)
            {
                report($"Periodic cleanup: removed {result.ContainersRemoved} stale container(s) " +
                       $"and {result.VolumesRemoved} volume(s).");
            }

            foreach (var failure in result.Failures)
            {
                report($"Periodic cleanup skipped: {failure}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            report($"Periodic cleanup failed (continuing): {ex.Message}");
        }
    }

    /// <summary>
    /// Claims this interval's pass for the calling process by touching <paramref name="stampPath"/>,
    /// unless another process touched it less than 90 % of an interval ago. Not a lock — two
    /// processes can both win a near-simultaneous race — but the sweep is safe to run twice; this
    /// only keeps twenty runners from doing it twenty times. A stamp that cannot be read or written
    /// means sweep: skipping on an I/O error would quietly turn the cleanup off.
    /// </summary>
    internal static bool TryClaimPass(string stampPath, TimeSpan interval)
    {
        try
        {
            if (File.Exists(stampPath) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(stampPath) < interval * 0.9)
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(stampPath)!);
            File.WriteAllText(stampPath, Environment.ProcessId.ToString());
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return true;
    }
}
