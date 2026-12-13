using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Infrastructure.Services.Runner;
using Xunit;

// The test namespace already has a ProcessResult of its own (TestProcessHelper.cs); alias the
// runner one so the mock returns the type IProcessRunner actually declares.
using DockerResult = PKS.Infrastructure.Services.Runner.ProcessResult;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// Service-level tests for <see cref="RunnerReaper"/> over a mocked <see cref="IProcessRunner"/>.
/// These cover the behaviours that only show up once the docker calls are sequenced: union discovery
/// across the two label schemes, containers-before-volumes ordering, and the tolerance rules that
/// keep a concurrent sweep from failing a runner start.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public class RunnerReaperServiceTests
{
    private const string Ephemeral = "1se3hgq99o0ml0jm6h0fh1lc7pfvhcbnr9vhqe6ld8v4hj3ha9d0";
    private const string Orphaned = "00brguhn2s5k9nl1a0dc7m3q8w4z6x2v9b7n5m3k1j0h8g6f4d2s";

    /// <summary>
    /// Records every docker invocation in order and answers from a prefix-matched script, so a test
    /// asserts on the real argument strings the reaper builds rather than on a paraphrase of them.
    /// </summary>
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

    private static RunnerReaper Create(IProcessRunner runner) =>
        new(runner, NullLogger<RunnerReaper>.Instance);

    private static string InspectLine(
        string id, string devcontainerId, string labels, bool running = false, double ageHours = 1) =>
        $"{id}|{running.ToString().ToLowerInvariant()}|{DateTimeOffset.UtcNow.AddHours(-ageHours):O}" +
        $"|/c-{id}|dind-var-lib-docker-{devcontainerId};|{labels}";

    private static readonly ReapOptions Stale24h = new() { StaleAfter = TimeSpan.FromHours(24) };

    /// <summary>The measured process table of a runner container with no job in it.</summary>
    private const string IdleTop = "PID   COMMAND\n1 /bin/sh -c echo Container started ; trap \"exit 0\" 15\n9 dockerd\n11 sleep 1";

    // ---- discovery ----

    [Fact]
    public async Task PlanAsync_QueriesEachLabelSeparately()
    {
        var script = new DockerScript();
        var reaper = Create(script.Build());

        await reaper.PlanAsync(new ReapOptions());

        // Docker ANDs repeated --filter label= arguments, so a single combined query would have
        // matched nothing: on the host the two runner schemes marked disjoint sets of containers.
        foreach (var label in RunnerReaperParsing.DiscoveryLabels)
        {
            script.Calls.Should().Contain(c => c.Contains($"--filter label={label}"));
        }
    }

    [Fact]
    public async Task PlanAsync_UnionsIdsAcrossLabelsWithoutDuplicating()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\nbbb\n")
            .On($"ps -a --filter label={RunnerReaperParsing.NamedLabel}", "bbb\nccc\n")
            .On("inspect", string.Join('\n', new[]
            {
                InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"),
                InspectLine("bbb", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"),
                InspectLine("ccc", Ephemeral, "{\"pks.runner.name\":\"\"}"),
            }));

        var plan = await Create(script.Build()).PlanAsync(new ReapOptions());

        var inspectCall = script.Calls.Single(c => c.StartsWith("inspect", StringComparison.Ordinal));
        inspectCall.Should().Contain("aaa").And.Contain("bbb").And.Contain("ccc");
        inspectCall.Split(' ').Count(t => t == "bbb").Should().Be(1);
        plan.Containers.Should().HaveCount(3);
    }

    [Fact]
    public async Task PlanAsync_NoContainers_SkipsInspectEntirely()
    {
        var script = new DockerScript();

        await Create(script.Build()).PlanAsync(new ReapOptions());

        script.Calls.Should().NotContain(c => c.StartsWith("inspect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlanAsync_InspectPartialFailure_KeepsTheSurvivors()
    {
        // One id vanished between ps and inspect. Docker exits non-zero but still prints the rest.
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\nbbb\n")
            .On("inspect",
                stdout: InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"),
                exitCode: 1,
                stderr: "Error: No such object: bbb");

        var plan = await Create(script.Build()).PlanAsync(new ReapOptions());

        plan.Containers.Should().ContainSingle(c => c.Id == "aaa");
    }

    // ---- the orphan-volume pass ----

    [Fact]
    public async Task PlanAsync_FindsOrphanVolumesWithNoContainerLeft()
    {
        var script = new DockerScript()
            .On("volume ls", $"dind-var-lib-docker-{Orphaned}\nagent-inbox-data\n");

        var plan = await Create(script.Build()).PlanAsync(new ReapOptions());

        // The 319 GB case: no container to discover, only the volume.
        plan.Containers.Should().BeEmpty();
        plan.OrphanVolumes.Should().ContainSingle().Which.Should().Be($"dind-var-lib-docker-{Orphaned}");
    }

    [Fact]
    public async Task PlanAsync_DoesNotListAVolumeAsBothAttachedAndOrphaned()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"))
            .On("volume ls", $"dind-var-lib-docker-{Ephemeral}\n");

        var plan = await Create(script.Build()).PlanAsync(new ReapOptions());

        plan.AttachedVolumes.Should().Contain($"dind-var-lib-docker-{Ephemeral}");
        plan.OrphanVolumes.Should().BeEmpty();
    }

    // ---- execution ----

    [Fact]
    public async Task ReapAsync_RemovesContainersWithTheirVolumes_AndInThatOrder()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"));

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        // -v matters: without it the anonymous volumes stay, which is half of the original leak.
        script.Calls.Should().Contain("rm -f -v aaa");

        var rmIndex = script.Calls.IndexOf("rm -f -v aaa");
        var volIndex = script.Calls.FindIndex(c => c.StartsWith("volume rm", StringComparison.Ordinal));
        volIndex.Should().BeGreaterThan(rmIndex, "docker refuses to remove a volume a container still references");

        result.ContainersRemoved.Should().Be(1);
        result.VolumesRemoved.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ReapAsync_DryRun_RemovesNothing()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"))
            .On("volume ls", $"dind-var-lib-docker-{Orphaned}\n");

        var result = await Create(script.Build()).ReapAsync(new ReapOptions { DryRun = true });

        script.Calls.Should().NotContain(c => c.StartsWith("rm ", StringComparison.Ordinal));
        script.Calls.Should().NotContain(c => c.StartsWith("volume rm", StringComparison.Ordinal));
        result.ContainersRemoved.Should().Be(0);
        result.VolumesRemoved.Should().Be(0);
    }

    [Fact]
    public async Task ReapAsync_RunningContainer_IsLeftAlone()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}", running: true));

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        script.Calls.Should().NotContain(c => c.StartsWith("rm ", StringComparison.Ordinal));
        result.ContainersRemoved.Should().Be(0);
    }

    [Fact]
    public async Task ReapAsync_ExitedNamedRunner_SurvivesWithoutIncludeNamed()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.NamedLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.runner.name\":\"runner-1\"}"));

        var runner = script.Build();

        var kept = await Create(runner).ReapAsync(new ReapOptions());
        kept.ContainersRemoved.Should().Be(0);

        var swept = await Create(runner).ReapAsync(new ReapOptions { IncludeNamed = true });
        swept.ContainersRemoved.Should().Be(1);
    }

    // ---- the age gate and its idle probe ----

    [Fact]
    public async Task ReapAsync_OldRunningContainerWithNothingInIt_IsReaped()
    {
        // The Ctrl+C case. `pks github runner` was killed on 2026-09-06; the containers it started
        // on 2026-08-30 kept running with no job inside, and nothing would ever have claimed them.
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.NamedLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.runner.name\":\"r1\"}", running: true, ageHours: 200))
            .On("top", IdleTop);

        var result = await Create(script.Build()).ReapAsync(Stale24h);

        script.Calls.Should().Contain("top aaa -eo pid,args");
        script.Calls.Should().Contain("rm -f -v aaa");
        result.ContainersRemoved.Should().Be(1);
    }

    [Fact]
    public async Task ReapAsync_OldRunningContainerMidJob_IsSpared()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.NamedLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.runner.name\":\"r1\"}", running: true, ageHours: 200))
            .On("top", IdleTop + "\n77 /bin/bash ./run.sh --jitconfig eyJ");

        var result = await Create(script.Build()).ReapAsync(Stale24h);

        script.Calls.Should().NotContain(c => c.StartsWith("rm ", StringComparison.Ordinal));
        result.ContainersRemoved.Should().Be(0);
    }

    [Fact]
    public async Task ReapAsync_TopFails_TreatsTheContainerAsBusy()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.NamedLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.runner.name\":\"r1\"}", running: true, ageHours: 200))
            .On("top", exitCode: 1, stderr: "Error response from daemon: container not running");

        var result = await Create(script.Build()).ReapAsync(Stale24h);

        result.ContainersRemoved.Should().Be(0);
        result.Failures.Should().BeEmpty();
    }

    [Fact]
    public async Task PlanAsync_ProbesOnlyTheContainersWhoseFateDependsOnIt()
    {
        // One old running candidate, one young running container, one exited one. The probe costs a
        // process each and the real host carries 153 containers.
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "old\nyoung\ndead\n")
            .On("inspect", string.Join('\n', new[]
            {
                InspectLine("old", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}", running: true, ageHours: 200),
                InspectLine("young", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}", running: true, ageHours: 2),
                InspectLine("dead", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}", ageHours: 200),
            }))
            .On("top", IdleTop);

        await Create(script.Build()).PlanAsync(Stale24h);

        script.Calls.Where(c => c.StartsWith("top ", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Be("top old -eo pid,args");
    }

    [Fact]
    public async Task PlanAsync_WithoutTheAgeGate_NeverProbes()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "old\n")
            .On("inspect", InspectLine("old", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}", running: true, ageHours: 900));

        await Create(script.Build()).PlanAsync(new ReapOptions());

        script.Calls.Should().NotContain(c => c.StartsWith("top ", StringComparison.Ordinal));
    }

    // ---- tolerance: a reap runs at `runner start` and must not block it ----

    [Fact]
    public async Task ReapAsync_VolumeInUse_IsSkippedNotFailed()
    {
        var script = new DockerScript()
            .On("volume ls", $"dind-var-lib-docker-{Orphaned}\n")
            .On("volume rm", exitCode: 1, stderr: "Error response from daemon: remove: volume is in use - [abc]");

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        // A job that started between plan and removal keeps its volume; Docker's refusal is the lock.
        result.Failures.Should().BeEmpty();
        result.VolumesRemoved.Should().Be(0);
    }

    [Fact]
    public async Task ReapAsync_VolumeNeverExisted_IsNotAFailure()
    {
        var script = new DockerScript()
            .On($"ps -a --filter label={RunnerReaperParsing.FingerprintLabel}", "aaa\n")
            .On("inspect", InspectLine("aaa", Ephemeral, "{\"pks.agentics.fingerprint\":\"x\"}"))
            .On("volume rm", exitCode: 1, stderr: "Error: No such volume: gcm-credentials-x");

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        // Derived sibling names cover mounts a given devcontainer config never created.
        result.Failures.Should().BeEmpty();
    }

    [Fact]
    public async Task ReapAsync_RealFailure_IsReportedNotThrown()
    {
        var script = new DockerScript()
            .On("volume ls", $"dind-var-lib-docker-{Orphaned}\n")
            .On("volume rm", exitCode: 1, stderr: "Error response from daemon: driver failed");

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        result.Failures.Should().ContainSingle().Which.Should().Contain("driver failed");
    }

    [Fact]
    public async Task ReapAsync_DockerUnavailable_DegradesToANoOp()
    {
        var script = new DockerScript()
            .On("ps", exitCode: 1, stderr: "Cannot connect to the Docker daemon")
            .On("volume ls", exitCode: 1, stderr: "Cannot connect to the Docker daemon");

        var result = await Create(script.Build()).ReapAsync(new ReapOptions());

        result.ContainersRemoved.Should().Be(0);
        result.Failures.Should().BeEmpty();
    }
}
