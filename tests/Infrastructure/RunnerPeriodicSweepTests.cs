using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Commands.Runner;
using PKS.Infrastructure.Services.Runner;
using Xunit;

using DockerResult = PKS.Infrastructure.Services.Runner.ProcessResult;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// The sweep a runner repeats while it is up, and the workspace guard that keeps it from ever
/// deleting a volume with uncommitted or unpushed work in it.
///
/// <para>Measured on the si14agents host on 2026-12-13: runners up for eight days had left 171 job
/// containers behind, because the only sweep ran at runner start. Nobody restarts a runner that
/// works, so a startup-only sweep is a sweep that never runs.</para>
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public class RunnerPeriodicSweepTests
{
    private const string Workspace = "devcontainer-hjemmeside-7c276985";

    private sealed class DockerScript
    {
        private readonly List<(string Prefix, DockerResult Result)> _rules = new();
        public List<string> Calls { get; } = new();

        public DockerScript On(string argumentPrefix, string stdout = "", int exitCode = 0, string stderr = "")
        {
            _rules.Add((argumentPrefix, new DockerResult(exitCode, stdout, stderr)));
            return this;
        }

        public IProcessRunner Build()
        {
            var mock = new Mock<IProcessRunner>();
            mock.Setup(r => r.RunAsync("docker", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns((string _, string args, string? _, CancellationToken _) =>
                {
                    Calls.Add(args);
                    var rule = _rules.FirstOrDefault(r => args.StartsWith(r.Prefix, StringComparison.Ordinal));
                    return Task.FromResult(rule.Result ?? new DockerResult(0, string.Empty, string.Empty));
                });
            return mock.Object;
        }
    }

    private static readonly ReapOptions WeekGate = new() { WorkspaceStaleAfter = TimeSpan.FromDays(7) };

    private static DockerScript StaleWorkspaceHost() => new DockerScript()
        .On("volume ls", $"{Workspace}\n")
        .On("volume inspect", $"{Workspace}|{DateTimeOffset.UtcNow.AddDays(-10):O}\n");

    // ---- the work probe ----

    [Fact]
    public void WorkProbeArguments_MountsTheVolumeReadOnly()
    {
        var args = RunnerReaperParsing.WorkspaceWorkProbeArguments(Workspace);

        args.Should().StartWith("run --rm");
        args.Should().Contain($"-v {Workspace}:/w:ro", "the probe must never be able to change what it inspects");
        args.Should().Contain("safe.directory", "the volume's files belong to another uid, and git refuses those without it");
    }

    [Theory]
    [InlineData(0, "CLEAN\n", false)]
    [InlineData(0, "NO-REPO\n", false)]
    [InlineData(0, "DIRTY /w/repo\n", true)]
    [InlineData(0, "UNPUSHED /w/repo\n", true)]
    [InlineData(0, "DIRTY /w/a\nCLEAN\n", true)]
    [InlineData(0, "", true)]
    [InlineData(125, "", true)]
    [InlineData(1, "CLEAN\n", true)]
    public void HasUnsavedWork_OnlyAnExplicitCleanAnswerReleasesTheVolume(int exitCode, string stdout, bool expected)
    {
        // "I could not tell" has to mean "keep it" — a failed image pull, a timeout or output this
        // does not recognise are all kept for a human to look at.
        RunnerReaperParsing.HasUnsavedWork(exitCode, stdout).Should().Be(expected);
    }

    // ---- the workspace pass, end to end over docker ----

    [Fact]
    public async Task Plan_StaleWorkspaceWithUnsavedWork_IsKept()
    {
        var script = StaleWorkspaceHost().On("run --rm", "UNPUSHED /w/hjemmeside\n");

        var plan = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance).PlanAsync(WeekGate);

        plan.StaleWorkspaceVolumes.Should().BeEmpty("unpushed commits are left for manual cleanup");
    }

    [Fact]
    public async Task Plan_StaleCleanWorkspace_IsReaped()
    {
        var script = StaleWorkspaceHost().On("run --rm", "CLEAN\n");

        var plan = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance).PlanAsync(WeekGate);

        plan.StaleWorkspaceVolumes.Should().Equal(Workspace);
    }

    [Fact]
    public async Task Plan_ProbeFails_WorkspaceIsKept()
    {
        var script = StaleWorkspaceHost().On("run --rm", exitCode: 125, stderr: "pull access denied");

        var plan = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance).PlanAsync(WeekGate);

        plan.StaleWorkspaceVolumes.Should().BeEmpty();
    }

    [Fact]
    public async Task Plan_YoungWorkspace_IsNeverProbed()
    {
        var script = new DockerScript()
            .On("volume ls", $"{Workspace}\n")
            .On("volume inspect", $"{Workspace}|{DateTimeOffset.UtcNow.AddDays(-1):O}\n");

        await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance).PlanAsync(WeekGate);

        script.Calls.Should().NotContain(c => c.StartsWith("run ", StringComparison.Ordinal),
            "the probe costs a container start, so only candidates past the age gate pay for it");
    }

    [Fact]
    public async Task Plan_KeptVerdictIsCached_SoTheProbeRunsOnce()
    {
        // A dangling volume is mounted by nothing, so its answer cannot change; re-probing it every
        // hour from every runner on the host would be hundreds of container starts a day for nothing.
        var cache = Path.Combine(Path.GetTempPath(), $"pks-probe-cache-{Guid.NewGuid():N}.json");
        try
        {
            var options = WeekGate with { WorkspaceProbeCachePath = cache };
            var script = StaleWorkspaceHost().On("run --rm", "DIRTY /w/repo\n");
            var reaper = new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance);

            (await reaper.PlanAsync(options)).StaleWorkspaceVolumes.Should().BeEmpty();
            (await reaper.PlanAsync(options)).StaleWorkspaceVolumes.Should().BeEmpty();

            script.Calls.Count(c => c.StartsWith("run --rm", StringComparison.Ordinal)).Should().Be(1);
        }
        finally
        {
            File.Delete(cache);
        }
    }

    [Fact]
    public async Task Plan_UnreadableCache_StillProbes()
    {
        var cache = Path.Combine(Path.GetTempPath(), $"pks-probe-cache-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(cache, "{ not json");
        try
        {
            var script = StaleWorkspaceHost().On("run --rm", "DIRTY /w/repo\n");

            var plan = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance)
                .PlanAsync(WeekGate with { WorkspaceProbeCachePath = cache });

            plan.StaleWorkspaceVolumes.Should().BeEmpty();
            script.Calls.Should().Contain(c => c.StartsWith("run --rm", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(cache);
        }
    }

    [Fact]
    public async Task Reap_RunningContainerBusyAgainAtRemovalTime_IsLeftAlone()
    {
        // The plan's idle verdict can be many minutes old by the time ReapAsync runs — the workspace
        // probes alone took over ten on the si14agents host. A job that started in between must not
        // lose its container.
        var container = new RunnerContainerInfo("c1", "busy_again", true, RunnerContainerKind.Ephemeral, "x", Array.Empty<string>())
        {
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-3),
            IsIdle = true,
        };
        var script = new DockerScript()
            .On("top c1", "PID COMMAND\n1 /bin/sh -c echo Container started\n42 claude --resume\n");

        var result = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance)
            .ReapAsync(new ReapPlan { Containers = new[] { container } });

        script.Calls.Should().NotContain(c => c.StartsWith("rm ", StringComparison.Ordinal));
        result.ContainersRemoved.Should().Be(0);
        result.Failures.Should().BeEmpty("a container that got busy is the sweep working, not failing");
    }

    [Fact]
    public async Task Reap_RunningContainerStillIdle_IsRemoved()
    {
        var container = new RunnerContainerInfo("c1", "still_idle", true, RunnerContainerKind.Ephemeral, "x", Array.Empty<string>())
        {
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-3),
            IsIdle = true,
        };
        var script = new DockerScript()
            .On("top c1", "PID COMMAND\n1 /bin/sh -c echo Container started\n9 sleep 1\n");

        var result = await new RunnerReaper(script.Build(), NullLogger<RunnerReaper>.Instance)
            .ReapAsync(new ReapPlan { Containers = new[] { container } });

        script.Calls.Should().Contain("rm -f -v c1");
        result.ContainersRemoved.Should().Be(1);
    }

    // ---- the periodic sweep ----

    [Fact]
    public void ResolveInterval_Unset_IsOneHour()
    {
        RunnerPeriodicSweep.ResolveInterval(string.Empty).Should().Be(TimeSpan.FromHours(1));
    }

    [Theory]
    [InlineData("6", 6)]
    [InlineData("0.5", 0.5)]
    [InlineData("garbage", 1)]
    public void ResolveInterval_ReadsTheOverride(string raw, double hours)
    {
        RunnerPeriodicSweep.ResolveInterval(raw).Should().Be(TimeSpan.FromHours(hours));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    public void ResolveInterval_ZeroOrNegative_DisablesTheLoop(string raw)
    {
        RunnerPeriodicSweep.ResolveInterval(raw).Should().BeNull();
    }

    [Fact]
    public async Task RunOnce_ReapsWithTheSameGatesAsStartup()
    {
        ReapOptions? seen = null;
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .Callback((ReapOptions o, CancellationToken _) => seen = o)
            .ReturnsAsync(new ReapResult());

        await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, _ => { }, modeRaw: "");

        seen.Should().NotBeNull();
        seen!.StaleAfter.Should().Be(RunnerStartupSweep.DefaultStaleAfter);
        seen.WorkspaceStaleAfter.Should().Be(RunnerStartupSweep.DefaultWorkspaceStaleAfter);
        seen.IncludeWorkspaces.Should().BeFalse("an attached workspace is never the periodic sweep's to take");
        seen.IncludeTranscripts.Should().BeFalse("session transcripts are kept");
        seen.IncludeUnattributed.Should().BeFalse();
    }

    [Fact]
    public async Task RunOnce_Off_TouchesNothing()
    {
        var reaper = new Mock<IRunnerReaper>(MockBehavior.Strict);

        await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, _ => { }, modeRaw: "off");

        reaper.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RunOnce_ReportsOnlyWhenSomethingHappened()
    {
        var reaper = new Mock<IRunnerReaper>();
        reaper.SetupSequence(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReapResult())
            .ReturnsAsync(new ReapResult { ContainersRemoved = 3, VolumesRemoved = 7 });
        var lines = new List<string>();

        await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, lines.Add, modeRaw: "");
        lines.Should().BeEmpty("an hourly sweep on a clean host says nothing");

        await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, lines.Add, modeRaw: "");
        lines.Should().ContainSingle().Which.Should().Contain("3").And.Contain("7");
    }

    [Fact]
    public async Task RunOnce_ReaperThrows_IsSwallowed()
    {
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("docker gone"));
        var lines = new List<string>();

        var act = () => RunnerPeriodicSweep.RunOnceAsync(reaper.Object, lines.Add, modeRaw: "");

        await act.Should().NotThrowAsync("a failed sweep must never take a runner down");
        lines.Should().ContainSingle().Which.Should().Contain("docker gone");
    }

    [Fact]
    public async Task RunOnce_AnotherRunnerSweptWithinTheInterval_Skips()
    {
        // ~20 runner processes share the si14agents host and each runs this loop; one sweep per
        // interval per host is the point, twenty is load.
        var stamp = Path.Combine(Path.GetTempPath(), $"pks-sweep-stamp-{Guid.NewGuid():N}");
        try
        {
            var reaper = new Mock<IRunnerReaper>();
            reaper.Setup(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReapResult());

            await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, _ => { }, modeRaw: "",
                stampPath: stamp, interval: TimeSpan.FromHours(1));
            await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, _ => { }, modeRaw: "",
                stampPath: stamp, interval: TimeSpan.FromHours(1));

            reaper.Verify(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            File.Delete(stamp);
        }
    }

    [Fact]
    public async Task RunOnce_StampOlderThanTheInterval_Sweeps()
    {
        var stamp = Path.Combine(Path.GetTempPath(), $"pks-sweep-stamp-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(stamp, "");
        File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddHours(-2));
        try
        {
            var reaper = new Mock<IRunnerReaper>();
            reaper.Setup(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReapResult());

            await RunnerPeriodicSweep.RunOnceAsync(reaper.Object, _ => { }, modeRaw: "",
                stampPath: stamp, interval: TimeSpan.FromHours(1));

            reaper.Verify(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            File.Delete(stamp);
        }
    }

    [Fact]
    public async Task RunLoop_SweepsEveryIntervalUntilCancelled()
    {
        var calls = 0;
        using var cts = new CancellationTokenSource();
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.ReapAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => { if (Interlocked.Increment(ref calls) >= 3) cts.Cancel(); })
            .ReturnsAsync(new ReapResult());

        var loop = RunnerPeriodicSweep.RunLoopAsync(
            reaper.Object, _ => { }, TimeSpan.FromMilliseconds(10), cts.Token, modeRaw: "");

        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        calls.Should().Be(3);
    }

    [Fact]
    public async Task RunLoop_DoesNotSweepImmediately()
    {
        // The startup sweep has just run; the first periodic pass waits a full interval.
        var reaper = new Mock<IRunnerReaper>(MockBehavior.Strict);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await RunnerPeriodicSweep.RunLoopAsync(reaper.Object, _ => { }, TimeSpan.FromHours(1), cts.Token, modeRaw: "");

        reaper.VerifyNoOtherCalls();
    }
}
