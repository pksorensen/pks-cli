using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>What a repository's devcontainer.json may ask of the runner's machine.</summary>
[Trait("Category", "Core")]
public sealed class DevcontainerHostAccessTests
{
    private const string HouseTemplate = """
        {
          // The house template, as most projects have it.
          "name": "havnen-app",
          "initializeCommand": "if [ ! -f .devcontainer/.env ]; then touch .devcontainer/.env; fi",
          "features": { "ghcr.io/devcontainers/features/docker-in-docker:2": { "moby": false } },
          "runArgs": [
            "--memory=48g", "--memory-swap=64g",
            "--sysctl", "net.ipv6.conf.all.disable_ipv6=1", "--tmpfs=/tmp:size=8g,exec,mode=1777",
            "--cap-add=NET_ADMIN", "--cap-add=NET_RAW", "--tty", "--interactive", "--env-file", ".devcontainer/.env",
          ],
          "mounts": [
            "source=claude-code-bashhistory-${devcontainerId},target=/commandhistory,type=volume",
            "source=wp-audit-work,target=/wp-mirror,type=volume",
            { "source": "cache", "target": "/cache", "type": "volume" },
          ],
          "workspaceMount": "source=${localWorkspaceFolder},target=/workspaces/${localWorkspaceFolderBasename},type=bind,consistency=delegated",
        }
        """;

    [Fact]
    public void TheHouseTemplateIsAllowed()
    {
        var verdict = DevcontainerHostAccess.Check(HouseTemplate);

        verdict.Refused.Should().BeEmpty();
        verdict.Noted.Should().ContainSingle().Which.Should().Contain("initializeCommand");
    }

    [Theory]
    [InlineData(".ssh")]
    [InlineData(".gitconfig")]
    public void FilesFromTheHomeFolderAreInUse_SoTheyAreOnlyNoted(string file)
    {
        var verdict = Mount("source=${localEnv:HOME}${localEnv:USERPROFILE}/" + file + ",target=/home/node/" + file + ",type=bind,consistency=cached");

        verdict.Refused.Should().BeEmpty();
        verdict.Noted.Should().ContainSingle().Which.Should().Contain(file);
    }

    [Theory]
    [InlineData("source=/var/run/docker.sock,target=/var/run/docker.sock,type=bind")]
    [InlineData("type=bind,src=/run/user/1000/docker.sock,dst=/x")]
    [InlineData("type=bind,source=/,target=/host")]
    [InlineData("type=bind,source=${localEnv:HOME},target=/host")]
    [InlineData("type=bind,source=${localWorkspaceFolder}/../..,target=/host")]
    [InlineData("type=bind,source=${localEnv:UNSET:/etc},target=/host")]
    [InlineData("type=volume,source=v,target=/host,volume-opt=type=none,volume-opt=device=/etc,volume-opt=o=bind")]
    public void AMountOfTheHostIsRefused(string mount) => Mount(mount).Refused.Should().ContainSingle();

    [Fact]
    public void AMountOfTheHostIsRefused_AsAnObjectToo() =>
        DevcontainerHostAccess.Check("""{"mounts":[{"type":"bind","source":"/etc","target":"/x"}]}""").Refused.Should().ContainSingle();

    [Theory]
    [InlineData("--privileged")]
    [InlineData("--privileged=true")]
    [InlineData("--network=host")]
    [InlineData("--net", "host")]
    [InlineData("--network", "host")]
    [InlineData("--pid=host")]
    [InlineData("--pid", "host")]
    [InlineData("-v", "/var/run/docker.sock:/var/run/docker.sock")]
    [InlineData("-v/etc:/x")]
    [InlineData("-itv", "/etc:/x")]
    [InlineData("--volume=/etc:/x:ro")]
    [InlineData("--mount", "type=bind,source=/etc,target=/x")]
    [InlineData("--mount=type=bind,source=/etc,target=/x")]
    [InlineData("--volumes-from", "other")]
    public void ARunArgumentForTheHostIsRefused(params string[] args) => RunArgs(args).Refused.Should().ContainSingle();

    [Theory]
    [InlineData("--privileged=false")]
    [InlineData("--network=havnen")]
    [InlineData("--network", "none")]
    [InlineData("-v", "cache:/cache")]
    [InlineData("-v", "${localWorkspaceFolder}/data:/data")]
    [InlineData("--volume=/anonymous")]
    [InlineData("--name", "host")]
    [InlineData("--hostname=host")]
    [InlineData("--env-file", ".devcontainer/.env")]
    public void AnOrdinaryRunArgumentIsAllowed(params string[] args) => RunArgs(args).Refused.Should().BeEmpty();

    [Theory]
    [InlineData("--cap-add=SYS_ADMIN")]
    [InlineData("--device=/dev/fuse")]
    [InlineData("--security-opt", "seccomp=unconfined")]
    public void WhatWidensTheContainerWithoutHandingOverTheHostIsNoted(params string[] args)
    {
        var verdict = RunArgs(args);

        verdict.Refused.Should().BeEmpty();
        verdict.Noted.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"privileged":true}""")]
    [InlineData("""{"features":{"ghcr.io/devcontainers/features/docker-outside-of-docker:1":{}}}""")]
    [InlineData("""{"mounts": ["source=/var/run/docker.sock"], broken""")]
    [InlineData("""{"workspaceMount":"type=bind,source=/,target=/workspaces/x"}""")]
    [InlineData("""{"build":{"options":["--network=host"]}}""")]
    public void TheOtherWaysToAskAreRefused(string json) => DevcontainerHostAccess.Check(json).Refused.Should().ContainSingle();

    [Theory]
    [InlineData("""{"privileged":false}""")]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData("""{"mounts":null,"runArgs":"--init","features":[]}""")]
    [InlineData("""{"dockerComposeFile":"compose.yml"}""")]
    public void NothingElseStopsAJob(string json) => DevcontainerHostAccess.Check(json).Refused.Should().BeEmpty();

    [Fact]
    public async Task TheSpawnerRefusesWithAReasonAPersonCanActOn()
    {
        var warnings = new List<string>();

        var refusal = await Spawner("""{"initializeCommand":"true","runArgs":["--privileged"]}""")
            .RefuseHostAccessAsync("bootstrap", "/workspaces/havnen-app", warnings);

        refusal.Should().Contain("--privileged").And.Contain(".devcontainer/devcontainer.json");
        warnings.Should().ContainSingle().Which.Should().Contain("initializeCommand");
        (await Spawner(HouseTemplate).RefuseHostAccessAsync("bootstrap", "/workspaces/havnen-app", [])).Should().BeNull();
    }

    private static DevcontainerHostAccess.Verdict Mount(string mount) =>
        DevcontainerHostAccess.Check(JsonSerializer.Serialize(new { mounts = new[] { mount } }));

    private static DevcontainerHostAccess.Verdict RunArgs(string[] args) =>
        DevcontainerHostAccess.Check(JsonSerializer.Serialize(new { runArgs = args }));

    private static DevcontainerSpawnerService Spawner(string devcontainerJson)
    {
        var docker = new Mock<IDockerClient>();
        docker.Setup(d => d.Exec.ExecCreateContainerAsync(It.IsAny<string>(), It.IsAny<ContainerExecCreateParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerExecCreateResponse { ID = "exec" });
        docker.Setup(d => d.Exec.StartAndAttachContainerExecAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MultiplexedStream(new MemoryStream(Frame(devcontainerJson)), multiplexed: true));
        docker.Setup(d => d.Exec.InspectContainerExecAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerExecInspectResponse { ExitCode = 0 });
        return new DevcontainerSpawnerService(NullLogger<DevcontainerSpawnerService>.Instance, docker.Object, Mock.Of<IConfigurationHashService>());
    }

    /// <summary>One piece of standard output, the way docker sends it.</summary>
    private static byte[] Frame(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        return [1, 0, 0, 0, (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }
}
