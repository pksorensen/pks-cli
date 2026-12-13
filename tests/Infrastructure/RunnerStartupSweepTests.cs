using FluentAssertions;
using Moq;
using PKS.Commands.Runner;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// The age gate's two entry points: the unattended sweep that every <c>runner start</c> performs,
/// and the <c>--stale-after</c> flag that lets a human dry-run the same thing before trusting it.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public class RunnerStartupSweepTests
{
    [Fact]
    public void ResolveStaleAfter_Unset_Is24Hours()
    {
        // The answer to "if we Ctrl+C the runner and start it again, does it clean up?" — which was
        // no, for containers that kept running after the runner died.
        RunnerStartupSweep.ResolveStaleAfter(string.Empty).Should().Be(TimeSpan.FromHours(24));
        RunnerStartupSweep.ResolveStaleAfter("   ").Should().Be(TimeSpan.FromHours(24));
    }

    [Theory]
    [InlineData("48", 48)]
    [InlineData("1.5", 1.5)]
    public void ResolveStaleAfter_ReadsTheEnvironmentOverride(string raw, double hours)
    {
        RunnerStartupSweep.ResolveStaleAfter(raw).Should().Be(TimeSpan.FromHours(hours));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void ResolveStaleAfter_ZeroOrNegative_TurnsTheGateOff(string raw)
    {
        // The escape hatch for a host that wants the old state-only behaviour back.
        RunnerStartupSweep.ResolveStaleAfter(raw).Should().BeNull();
    }

    [Fact]
    public void ResolveStaleAfter_Garbage_FallsBackRatherThanThrowing()
    {
        // This runs on a runner's startup path; a typo in the environment must not stop it coming up.
        RunnerStartupSweep.ResolveStaleAfter("twenty-four").Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void CleanupFlags_LeaveTheAgeGateOffUnlessAsked()
    {
        // A human typing `runner cleanup` said what to take with the flags; adding age silently on
        // top would surprise them. The startup sweep is the one that needs it.
        RunnerCleanupCommandBase<TestSettings>.BuildOptions(new TestSettings())
            .StaleAfter.Should().BeNull();

        RunnerCleanupCommandBase<TestSettings>.BuildOptions(new TestSettings { StaleAfterHours = 24 })
            .StaleAfter.Should().Be(TimeSpan.FromHours(24));

        RunnerCleanupCommandBase<TestSettings>.BuildOptions(new TestSettings { StaleAfterHours = 0 })
            .StaleAfter.Should().BeNull();
    }

    [Fact]
    public void ResolveMode_Unset_AsksWhenSomebodyCanAnswer()
    {
        // The whole point of the change: a human who just pressed Ctrl+C and started the runner again
        // is standing right there, and is the one who should decide.
        RunnerStartupSweep.ResolveMode(interactive: true, raw: string.Empty)
            .Should().Be(RunnerStartupSweep.StartupCleanupMode.Ask);

        // A service unit or a redirected pipe has nobody to ask, and leaving the host to fill up is
        // not the safe answer there.
        RunnerStartupSweep.ResolveMode(interactive: false, raw: string.Empty)
            .Should().Be(RunnerStartupSweep.StartupCleanupMode.Auto);
    }

    [Theory]
    [InlineData("auto", RunnerStartupSweep.StartupCleanupMode.Auto)]
    [InlineData("ASK", RunnerStartupSweep.StartupCleanupMode.Ask)]
    [InlineData("off", RunnerStartupSweep.StartupCleanupMode.Off)]
    [InlineData("never", RunnerStartupSweep.StartupCleanupMode.Off)]
    public void ResolveMode_ReadsTheEnvironmentOverride(string raw, RunnerStartupSweep.StartupCleanupMode expected)
    {
        RunnerStartupSweep.ResolveMode(interactive: false, raw).Should().Be(expected);
        RunnerStartupSweep.ResolveMode(interactive: true, raw).Should().Be(expected);
    }

    [Fact]
    public void ResolveMode_Garbage_FallsBackRatherThanThrowing()
    {
        RunnerStartupSweep.ResolveMode(interactive: true, "sometimes")
            .Should().Be(RunnerStartupSweep.StartupCleanupMode.Ask);
    }

    [Fact]
    public void CleanupHint_ReproducesTheSweepWithFlagsThatExist()
    {
        RunnerStartupSweep.CleanupHint("github", TimeSpan.FromHours(24))
            .Should().Be("pks github runner cleanup --stale-after 24");
        RunnerStartupSweep.CleanupHint("agentics", TimeSpan.FromHours(1.5))
            .Should().Be("pks agentics runner cleanup --stale-after 1.5");

        // Age gate off: offering a flag that would turn it back on would be a different command.
        RunnerStartupSweep.CleanupHint("github", null).Should().Be("pks github runner cleanup");
    }

    [Fact]
    public async Task RunAsync_NothingStale_SaysNothingAndReapsNothing()
    {
        var reaper = Reaper(new ReapPlan());
        var console = new TestConsole().Interactive();

        await RunnerStartupSweep.RunAsync(reaper.Object, console, canPrompt: true);

        console.Output.Should().BeEmpty();
        reaper.Verify(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunAsync_Interactive_ShowsThePlanAndReapsOnYes()
    {
        var reaper = Reaper(StalePlan());
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("y");

        await RunnerStartupSweep.RunAsync(reaper.Object, console, canPrompt: true);

        // The prompt has to name what it is about to take; the table is what makes it reviewable.
        console.Output.Should().Contain("stale_one").And.Contain("Clean up");
        reaper.Verify(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_Interactive_DeclinedLeavesEverythingAndSaysHow()
    {
        var reaper = Reaper(StalePlan());
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("n");

        await RunnerStartupSweep.RunAsync(reaper.Object, console, "github", canPrompt: true);

        reaper.Verify(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()), Times.Never);
        console.Output.Should().Contain("pks github runner cleanup --stale-after 24");
    }

    [Fact]
    public async Task RunAsync_NonInteractive_ReapsWithoutPrompting()
    {
        // Spectre's Confirm throws on a console that cannot read a key. If that exception were caught
        // instead of avoided, every unattended runner would silently stop cleaning up.
        var reaper = Reaper(StalePlan());
        var console = new TestConsole();

        await RunnerStartupSweep.RunAsync(reaper.Object, console, canPrompt: false);

        reaper.Verify(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()), Times.Once);
        console.Output.Should().NotContain("Clean up");
    }

    [Fact]
    public async Task RunAsync_ReapFailure_DoesNotStopTheRunnerComingUp()
    {
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.PlanAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("docker daemon is not running"));
        var console = new TestConsole().Interactive();

        var act = async () => await RunnerStartupSweep.RunAsync(reaper.Object, console, canPrompt: true);

        await act.Should().NotThrowAsync();
        console.Output.Should().Contain("docker daemon is not running");
    }

    private static Mock<IRunnerReaper> Reaper(ReapPlan plan)
    {
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.PlanAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);
        reaper.Setup(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReapResult { ContainersRemoved = 1, VolumesRemoved = 3 });
        return reaper;
    }

    private static ReapPlan StalePlan() => new()
    {
        Containers = new[]
        {
            new RunnerContainerInfo(
                "abcdef0123456789",
                "stale_one",
                IsRunning: true,
                RunnerContainerKind.Ephemeral,
                "abc",
                new[] { "dind-var-lib-docker-abc" })
            {
                IsIdle = true,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-40),
            },
        },
        AttachedVolumes = new[] { "dind-var-lib-docker-abc" },
        OrphanVolumes = new[] { "dind-var-lib-docker-def", "gcm-credentials-def" },
    };

    private sealed class TestSettings : Spectre.Console.Cli.CommandSettings, IRunnerCleanupSettings
    {
        public bool DryRun { get; init; }
        public bool Yes { get; init; }
        public bool All { get; init; }
        public bool IncludeTranscripts { get; init; }
        public bool IncludeWorkspaces { get; init; }
        public double? StaleAfterHours { get; init; }
        public double? WorkspaceStaleAfterHours { get; init; }
    }

    [Fact]
    public void ResolveWorkspaceStaleAfter_Unset_IsSevenDays()
    {
        // Longer than the container gate on purpose: a dangling workspace volume can hold a failed
        // job's unpushed commits, and a week is the window for looking at them.
        RunnerStartupSweep.ResolveWorkspaceStaleAfter(string.Empty).Should().Be(TimeSpan.FromDays(7));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void ResolveWorkspaceStaleAfter_ZeroOrNegative_LeavesTheFamilyAlone(string raw)
    {
        // How it behaved before the family had a gate at all.
        RunnerStartupSweep.ResolveWorkspaceStaleAfter(raw).Should().BeNull();
    }

    [Fact]
    public void ResolveWorkspaceStaleAfter_Garbage_FallsBackRatherThanThrowing()
    {
        RunnerStartupSweep.ResolveWorkspaceStaleAfter("a week").Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public void CleanupHint_CarriesBothGatesSoTheDryRunIsAnActualRehearsal()
    {
        // The hint has to build the same ReapOptions the sweep just used, or a dry run stops being a
        // rehearsal of what startup is about to do.
        RunnerStartupSweep.CleanupHint("github", TimeSpan.FromHours(24), TimeSpan.FromDays(7))
            .Should().Be("pks github runner cleanup --stale-after 24 --workspace-stale-after 168");

        RunnerCleanupCommandBase<TestSettings>.BuildOptions(
                new TestSettings { StaleAfterHours = 24, WorkspaceStaleAfterHours = 168 })
            .Should().BeEquivalentTo(new ReapOptions
            {
                StaleAfter = TimeSpan.FromHours(24),
                WorkspaceStaleAfter = TimeSpan.FromDays(7),
            });
    }

    [Fact]
    public void CleanupFlags_LeaveTheWorkspaceGateOffUnlessAsked()
    {
        RunnerCleanupCommandBase<TestSettings>.BuildOptions(new TestSettings())
            .WorkspaceStaleAfter.Should().BeNull();
    }
}
