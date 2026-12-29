using FluentAssertions;
using Moq;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Commands.Agentics.Runner;

/// <summary>
/// Unit tests for <c>pks agentics runner claude-login &lt;target&gt;</c>
/// (docs/remote-runner-targets-plan.md Phase 5, work item 2). Per the GOAL, only the exact argv
/// launched is asserted here (against a mocked <see cref="IInteractiveProcessLauncher"/>) -- the
/// interactive ssh -t + docker run -it behavior itself is exercised by
/// <see cref="ClaudeLoginCommandBuilderTests"/> and manual verification, not here.
/// </summary>
public class AgenticsRunnerClaudeLoginCommandTests
{
    private static SshTarget MakeTarget(string? managedKeyId = null) => new()
    {
        Host = "203.0.113.10",
        Username = "runner",
        Port = 22,
        KeyPath = "/home/user/.ssh/id_ed25519",
        Label = "my-target",
        ManagedKeyId = managedKeyId,
    };

    private static AgenticsRunnerRegistration MakeRegistration() => new()
    {
        Id = "reg-1",
        Owner = "acme",
        Project = "widgets",
        Profile = new RunnerProfile { SshTargetLabel = "my-target" },
    };

    private static (Mock<ISshKeyStore> KeyStore, Mock<IInteractiveProcessLauncher> Launcher, TestConsole Console, AgenticsRunnerClaudeLoginCommand Command)
        MakeCommand(SshTarget target, AgenticsRunnerRegistration registration, int launcherExitCode = 0)
    {
        var sshTargets = new Mock<ISshTargetConfigurationService>();
        sshTargets.Setup(s => s.ListTargetsAsync()).ReturnsAsync(new List<SshTarget> { target });

        var runnerConfig = new Mock<IAgenticsRunnerConfigurationService>();
        runnerConfig.Setup(r => r.ListRegistrationsAsync()).ReturnsAsync(new List<AgenticsRunnerRegistration> { registration });

        var keyStore = new Mock<ISshKeyStore>();
        var launcher = new Mock<IInteractiveProcessLauncher>();
        launcher.Setup(l => l.RunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(launcherExitCode);

        var console = new TestConsole();
        var command = new AgenticsRunnerClaudeLoginCommand(sshTargets.Object, runnerConfig.Object, keyStore.Object, launcher.Object, console);
        return (keyStore, launcher, console, command);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_LaunchesSshWithExpectedArgv()
    {
        var target = MakeTarget();
        var registration = MakeRegistration();
        var (_, launcher, _, command) = MakeCommand(target, registration);

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx, new AgenticsRunnerClaudeLoginSettings { Target = "my-target" });

        result.Should().Be(0);
        launcher.Verify(l => l.RunAsync(
            "ssh",
            It.Is<IReadOnlyList<string>>(args =>
                args.Contains("-t") &&
                args.Contains(target.KeyPath) &&
                args.Contains($"{target.Username}@{target.Host}") &&
                args.Last().Contains("pks-claude-acme-widgets") &&
                args.Last().Contains(ClaudeCredentialVolumes.MountTarget)),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_Local_RunsDockerDirectly_ForTheResolvedRegistration()
    {
        // --local is the only seeding path a locally-run runner has: no SSH target exists, so the
        // owner/project comes from the single local registration.
        var (_, launcher, _, command) = MakeCommand(MakeTarget(), MakeRegistration());

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx, new AgenticsRunnerClaudeLoginSettings { Local = true });

        result.Should().Be(0);
        launcher.Verify(l => l.RunAsync(
            "docker",
            It.Is<IReadOnlyList<string>>(args =>
                args.Contains($"pks-claude-acme-widgets:{ClaudeCredentialVolumes.MountTarget}")),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_Local_WithExplicitVolume_SkipsRegistrationLookup()
    {
        var (_, launcher, _, command) = MakeCommand(MakeTarget(), MakeRegistration());

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx,
            new AgenticsRunnerClaudeLoginSettings { Local = true, Volume = "pks-claude-pksorensen-museliving" });

        result.Should().Be(0);
        launcher.Verify(l => l.RunAsync(
            "docker",
            It.Is<IReadOnlyList<string>>(args =>
                args.Contains($"pks-claude-pksorensen-museliving:{ClaudeCredentialVolumes.MountTarget}")),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_Local_ProjectOption_OverridesRegistration()
    {
        var (_, launcher, _, command) = MakeCommand(MakeTarget(), MakeRegistration());

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx,
            new AgenticsRunnerClaudeLoginSettings { Local = true, Project = "pksorensen/museliving" });

        result.Should().Be(0);
        launcher.Verify(l => l.RunAsync(
            "docker",
            It.Is<IReadOnlyList<string>>(args =>
                args.Contains($"pks-claude-pksorensen-museliving:{ClaudeCredentialVolumes.MountTarget}")),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_ManagedKey_MaterializesAndUsesTempPath_ThenDisposes()
    {
        var target = MakeTarget(managedKeyId: "key-1");
        var registration = MakeRegistration();
        var (keyStore, launcher, _, command) = MakeCommand(target, registration);

        var materialized = new MaterializedKey("/tmp/materialized-key");
        keyStore.Setup(k => k.MaterializeAsync("key-1", It.IsAny<CancellationToken>())).ReturnsAsync(materialized);

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx, new AgenticsRunnerClaudeLoginSettings { Target = "my-target" });

        result.Should().Be(0);
        launcher.Verify(l => l.RunAsync(
            "ssh",
            It.Is<IReadOnlyList<string>>(args => args.Contains("/tmp/materialized-key")),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_PropagatesLauncherExitCode()
    {
        var target = MakeTarget();
        var registration = MakeRegistration();
        var (_, _, _, command) = MakeCommand(target, registration, launcherExitCode: 7);

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx, new AgenticsRunnerClaudeLoginSettings { Target = "my-target" });

        result.Should().Be(7);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ExecuteAsync_NoMatchingTarget_ReturnsNonZero_DoesNotLaunch()
    {
        var target = MakeTarget();
        var registration = MakeRegistration();
        var (_, launcher, console, command) = MakeCommand(target, registration);

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx, new AgenticsRunnerClaudeLoginSettings { Target = "no-such-target" });

        result.Should().NotBe(0);
        launcher.Verify(l => l.RunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<(int Result, List<string> DockerCalls, Mock<IInteractiveProcessLauncher> Launcher)> CheckAsync(
        int volumeExitCode, int loginExitCode, bool local = true)
    {
        var calls = new List<string>();
        var processRunner = new Mock<IProcessRunner>();
        processRunner.Setup(p => p.RunAsync("docker", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string arguments, string? _, CancellationToken _) =>
            {
                calls.Add(arguments);
                return new ProcessResult(arguments.StartsWith("volume inspect ") ? volumeExitCode : loginExitCode, "", "");
            });
        var launcher = new Mock<IInteractiveProcessLauncher>();
        var command = new AgenticsRunnerClaudeLoginCommand(Mock.Of<ISshTargetConfigurationService>(),
            Mock.Of<IAgenticsRunnerConfigurationService>(), Mock.Of<ISshKeyStore>(), launcher.Object, new TestConsole(), processRunner.Object);

        var ctx = new CommandContext(Mock.Of<IRemainingArguments>(), "claude-login", null);
        var result = await command.ExecuteAsync(ctx,
            new AgenticsRunnerClaudeLoginSettings { Local = local, Project = "acme/widgets", Check = true });
        return (result, calls, launcher);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(125, 1)]
    public async Task Check_AnswersWithTheExitCode_AndNeverPrompts(int loginExitCode, int expected)
    {
        var (result, calls, launcher) = await CheckAsync(volumeExitCode: 0, loginExitCode);

        result.Should().Be(expected);
        calls.Should().HaveCount(2);
        calls[1].Should().Contain($"pks-claude-acme-widgets:{ClaudeCredentialVolumes.MountTarget}:ro").And.NotContain("-it");
        launcher.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Check_MissingVolume_IsNotCreated()
    {
        // `docker run -v name:…` creates the volume, so nothing may be run against one that is missing.
        var (result, calls, _) = await CheckAsync(volumeExitCode: 1, loginExitCode: 0);

        result.Should().Be(1);
        calls.Should().Equal("volume inspect pks-claude-acme-widgets");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Check_WithoutLocal_IsRefused()
    {
        var (result, calls, _) = await CheckAsync(0, 0, local: false);

        result.Should().Be(1);
        calls.Should().BeEmpty();
    }
}
