using System.Diagnostics;
using Docker.DotNet;
using Docker.DotNet.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Infrastructure.Services;
using Xunit;

namespace PKS.CLI.Tests.Services.Devcontainer;

/// <summary>
/// The first job on a new machine downloads everything. These steps used to be cut off after two
/// minutes, with nothing on screen until then.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class DevcontainerSpawnerFirstJobTests
{
    private sealed class RecordingSpawner(IDockerClient docker)
        : DevcontainerSpawnerService(NullLogger<DevcontainerSpawnerService>.Instance, docker, Mock.Of<IConfigurationHashService>())
    {
        public List<(string Arguments, int TimeoutSeconds)> Commands { get; } = [];

        internal override Task<string> RunCommandAsync(string fileName, string arguments, int timeoutSeconds = 120, string? workingDirectory = null)
        {
            Commands.Add((arguments, timeoutSeconds));
            return Task.FromResult("sha256:built");
        }
    }

    private static RecordingSpawner MakeSpawner(params ImagesListResponse[] images)
    {
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Images.ListImagesAsync(It.IsAny<ImagesListParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(images.ToList());
        return new RecordingSpawner(docker.Object);
    }

    [Fact]
    public async Task BootstrapImageBuild_GetsThirtyMinutes_AndSaysTheFirstTimeIsSlow()
    {
        var spawner = MakeSpawner();
        var messages = new List<string>();

        var result = await spawner.EnsureBootstrapImageAsync(messages.Add);

        result.Success.Should().BeTrue();
        spawner.Commands.Single(c => c.Arguments.StartsWith("build ")).TimeoutSeconds.Should().Be(1800);
        // The runner maps progress to a job stage by looking for these words.
        messages.Should().ContainSingle().Which.Should().Contain("bootstrap image").And.Contain("First job");
    }

    [Fact]
    public async Task BootstrapImageAlreadyThere_SaysNothing()
    {
        var spawner = MakeSpawner(new ImagesListResponse { ID = "sha256:existing" });
        var messages = new List<string>();

        await spawner.EnsureBootstrapImageAsync(messages.Add);

        messages.Should().BeEmpty();
        spawner.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task WithStillWorking_ReportsUntilTheWorkIsDone_AndReturnsItsResult()
    {
        var work = new TaskCompletionSource<int>();
        var messages = new List<string>();

        var result = await DevcontainerSpawnerService.WithStillWorkingAsync(work.Task, "devcontainer up", message =>
        {
            messages.Add(message);
            if (messages.Count == 2) work.SetResult(42);
        }, TimeSpan.FromMilliseconds(5));

        result.Should().Be(42);
        messages.Should().HaveCount(2).And.OnlyContain(m => m.Contains("devcontainer up"));
    }

    [Fact]
    public async Task ACommandInTheBootstrapContainer_StopsWhenTheRunnerIsStopped()
    {
        using var stop = new CancellationTokenSource();
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Exec.ExecCreateContainerAsync(It.IsAny<string>(), It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerExecCreateResponse { ID = "exec" });
        docker.Setup(d => d.Exec.StartAndAttachContainerExecAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MultiplexedStream(new SilentStream(), multiplexed: true));

        var running = new RecordingSpawner(docker.Object).ExecuteInBootstrapAsync("id", "devcontainer up", timeoutSeconds: 3600, ct: stop.Token);
        stop.Cancel();

        await running.Awaiting(r => r.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A command that prints nothing and does not end.</summary>
    private sealed class SilentStream : MemoryStream
    {
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Fact]
    public async Task WithStillWorking_PassesTheFailureOn()
    {
        var act = () => DevcontainerSpawnerService.WithStillWorkingAsync(
            Task.FromException<int>(new TimeoutException("too slow")), "x", _ => { });

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("too slow");
    }

    [Fact]
    public async Task RunCommand_OnTimeout_KillsTheChildrenToo()
    {
        if (OperatingSystem.IsWindows()) return;

        var pidFile = Path.GetTempFileName();
        try
        {
            var spawner = new DevcontainerSpawnerService(
                NullLogger<DevcontainerSpawnerService>.Instance, Mock.Of<IDockerClient>(), Mock.Of<IConfigurationHashService>());

            var act = () => spawner.RunCommandAsync("/bin/sh", $"-c \"sleep 60 & echo $! > {pidFile}; wait\"", timeoutSeconds: 1);
            await act.Should().ThrowAsync<TimeoutException>();

            var pid = int.Parse(await File.ReadAllTextAsync(pidFile));
            var deadline = Stopwatch.StartNew();
            while (IsRunning(pid) && deadline.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            IsRunning(pid).Should().BeFalse();
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // An orphan nobody has reaped yet is a zombie: dead, but still listed.
            return !process.HasExited && !(File.Exists($"/proc/{pid}/stat") && File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
