using FluentAssertions;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// Unit tests for the pure argv builder behind <c>pks agentics runner claude-login</c>
/// (docs/remote-runner-targets-plan.md Phase 5, work item 2). Per the GOAL, the interactive
/// ssh -t + docker run -it flow itself is not unit-testable -- only the exact argv it launches is,
/// via <see cref="ClaudeLoginCommandBuilder.Build"/> and a mocked
/// <see cref="IInteractiveProcessLauncher"/> at the command layer.
/// </summary>
public class ClaudeLoginCommandBuilderTests
{
    private static SshTarget MakeTarget(string? managedKeyId = null) => new()
    {
        Host = "203.0.113.10",
        Username = "runner",
        Port = 2222,
        KeyPath = "/home/user/.ssh/id_ed25519",
        Label = "my-target",
        ManagedKeyId = managedKeyId,
    };

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_UsesSshAsFileName()
    {
        var (fileName, _) = ClaudeLoginCommandBuilder.Build(MakeTarget(), "pks-claude-acme-widgets", keyPath: "/home/user/.ssh/id_ed25519");
        fileName.Should().Be("ssh");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_AllocatesATty()
    {
        var (_, args) = ClaudeLoginCommandBuilder.Build(MakeTarget(), "pks-claude-acme-widgets", keyPath: "/home/user/.ssh/id_ed25519");
        args.Should().Contain("-t");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_IncludesPortAndUserAtHost()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        args.Should().Contain("-p");
        args.Should().Contain(target.Port.ToString());
        args.Should().Contain($"{target.Username}@{target.Host}");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_WithKeyPath_IncludesIdentityFile()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        args.Should().Contain("-i");
        args.Should().Contain(target.KeyPath);
        args.Should().Contain("IdentitiesOnly=yes");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_WithoutKeyPath_OmitsIdentityFile()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: null);

        args.Should().NotContain("-i");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_RemoteCommand_MountsVolumeAtClaudeConfigDir()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        // Same path a job spawn mounts it at, so one constant governs both.
        var remoteCommand = args[^1];
        remoteCommand.Should().Contain($"-v pks-claude-acme-widgets:{ClaudeCredentialVolumes.MountTarget}");
        remoteCommand.Should().Contain($"CLAUDE_CONFIG_DIR={ClaudeCredentialVolumes.MountTarget}");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_RemoteCommand_RunsClaudeAsUid1000_NotRoot()
    {
        // The regression this guards: npm's global prefix needs root, so the install runs as root --
        // but a volume left root-owned makes claude's own OAuth refresh fail inside the job, which
        // surfaces as "OAuth session expired" and reads exactly like a stale token.
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        var remoteCommand = args[^1];
        remoteCommand.Should().Contain($"chown -R node:node {ClaudeCredentialVolumes.MountTarget}");
        remoteCommand.Should().Contain("su node -c");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void BuildLocal_RunsTheSameContainerWithoutSsh()
    {
        var (fileName, args) = ClaudeLoginCommandBuilder.BuildLocal("pks-claude-acme-widgets");

        fileName.Should().Be("docker");
        args.Should().StartWith(new[] { "run", "-it", "--rm" });
        args.Should().Contain($"pks-claude-acme-widgets:{ClaudeCredentialVolumes.MountTarget}");
        // argv form: the script is one element, so it needs no shell quoting of its own.
        args[^1].Should().Contain("npm install -g @anthropic-ai/claude-code");
        args[^1].Should().NotStartWith("'");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_RemoteCommand_IsInteractiveDockerRun()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        var remoteCommand = args[^1];
        remoteCommand.Should().Contain("docker run");
        remoteCommand.Should().Contain("-it");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_RemoteCommand_InstallsAndRunsClaude()
    {
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        var remoteCommand = args[^1];
        remoteCommand.Should().Contain("npm install -g @anthropic-ai/claude-code");
        remoteCommand.Should().Contain("claude");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_NeverEmitsDoubleQuotes_InArgumentList()
    {
        // args flow through ProcessStartInfo.ArgumentList, which handles its own OS-specific
        // quoting -- manually embedded double-quotes anywhere but inside the single remote-command
        // string would be a bug (either redundant or corrupting).
        var target = MakeTarget();
        var (_, args) = ClaudeLoginCommandBuilder.Build(target, "pks-claude-acme-widgets", keyPath: target.KeyPath);

        for (var i = 0; i < args.Count - 1; i++)
            args[i].Should().NotContain("\"");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void LoginScript_SignsInWithLinkAndCode_SeedsOnboarding_ThenVerifies()
    {
        var script = ClaudeLoginCommandBuilder.BuildLocal("pks-claude-acme-widgets").Arguments[^1];

        var login = script.IndexOf("claude auth login --claudeai", StringComparison.Ordinal);
        var seed = script.IndexOf("node -e", StringComparison.Ordinal);
        var verify = script.IndexOf("claude auth status", StringComparison.Ordinal);
        login.Should().BePositive();
        seed.Should().BeGreaterThan(login);
        verify.Should().BeGreaterThan(seed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Build_RemoteCommand_ReachesDockerAsTheSameArgv()
    {
        if (OperatingSystem.IsWindows()) return;

        // What sshd does: hand the command to a shell. `docker` is replaced by a function that prints
        // each argument it got, so this is the quoting as a shell reads it, not as we think it does.
        var (_, args) = ClaudeLoginCommandBuilder.Build(MakeTarget(), "pks-claude-acme-widgets", keyPath: null);
        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("docker() { printf '%s\\n' \"$@\"; }; " + args[^1]);
        using var shell = System.Diagnostics.Process.Start(start)!;
        var received = shell.StandardOutput.ReadToEnd().TrimEnd('\n').Split('\n');
        shell.WaitForExit();

        received.Should().Equal(ClaudeLoginCommandBuilder.BuildDockerArgs("pks-claude-acme-widgets"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void BuildLocalCheck_CannotChangeTheVolume_OrAskAnything()
    {
        var args = ClaudeLoginCommandBuilder.BuildLocalCheck("pks-claude-acme-widgets");

        args.Should().Contain($"pks-claude-acme-widgets:{ClaudeCredentialVolumes.MountTarget}:ro");
        args.Should().NotContain("-it");
        // Joined with spaces by the caller, so no element may need quoting.
        args.Should().OnlyContain(a => !a.Contains(' ') && !a.Contains('"') && !a.Contains('\''));
    }
}
