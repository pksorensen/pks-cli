using Docker.DotNet;
using Docker.DotNet.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>What must never happen to a thread. In the category that CI runs, unlike the rest of the thread tests.</summary>
[Trait("Category", "Core")]
public sealed class ThreadGuardTests
{
    [Fact]
    public void TheReaperNeverCountsAThreadsContainerAsOneOfItsOwn() =>
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [ThreadVolumes.Label] = "thr_x",
            ["devcontainer.local_folder"] = "/tmp/pks-bootstrap",
            ["pks.managed"] = "true",
            ["pks.runner"] = "true",
        }).Should().Be(RunnerContainerKind.Foreign);

    [Theory]
    [InlineData("pks-thread-thr_x", false, false)]
    [InlineData("some-volume", true, false)]
    [InlineData("some-volume", false, true)]
    public async Task AFailedSpawnRemovesItsVolumeUnlessAThreadLivesOnIt(string name, bool labelled, bool removed)
    {
        var volumes = new Mock<IVolumeOperations>();
        volumes.Setup(x => x.InspectAsync(name, It.IsAny<CancellationToken>())).ReturnsAsync(new VolumeResponse
        {
            Labels = labelled ? new Dictionary<string, string> { [ThreadVolumes.Label] = "thr_x" } : null,
        });
        var docker = new Mock<IDockerClient>();
        docker.Setup(x => x.Volumes).Returns(volumes.Object);

        await new DevcontainerSpawnerService(NullLogger<DevcontainerSpawnerService>.Instance, docker.Object, Mock.Of<IConfigurationHashService>())
            .CleanupFailedSpawnAsync(name);

        volumes.Verify(x => x.RemoveAsync(name, It.IsAny<bool?>(), It.IsAny<CancellationToken>()), removed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("hosted", false, "own-app", true)]
    [InlineData("external", true, "own-app", true)]
    [InlineData("external", false, null, true)]
    [InlineData("external", false, "shared", true)]
    [InlineData("external", false, "own-app", false)]
    [InlineData("none", true, null, false)]
    public void AThreadIsRefusedWhenOnlyAnAppMayBeUsedAndThereIsNone(string source, bool app, string? choice, bool allowed) =>
        (AgenticsRunnerRunCommand.RefuseThreadSource(source, app, new() { ThreadGitHubAccess = choice }) is null).Should().Be(allowed);
}
