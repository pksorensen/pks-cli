using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class NodeRuntimeTests
{
    // @devcontainers/cli 0.93.0 declares engines.node ">=22.12.0" (npm view, 2026-12-20).
    [Theory]
    [InlineData("v22.23.4\n", true)]   // what NodeSource 22 installed on the old runner box
    [InlineData("v22.12.0", true)]
    [InlineData("v24.1.0", true)]
    [InlineData("v22.11.0", false)]
    [InlineData("v20.18.1", false)]
    [InlineData("v18.19.1", false)]   // Ubuntu 24.04's own apt nodejs
    [InlineData("", false)]
    [InlineData("command not found", false)]
    public void IsSufficient_compares_against_the_devcontainer_cli_engine(string output, bool expected)
    {
        NodeRuntime.IsSufficient(output).Should().Be(expected);
    }

    [Fact]
    public void A_ready_node_needs_nothing()
    {
        NodeRuntime.Plan("v22.23.4", isRoot: true, hasApt: true).Should().Be(NodeSetupAction.Ready);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v18.19.1")]
    public void Root_on_apt_with_missing_or_old_node_can_install_from_nodesource(string? output)
    {
        NodeRuntime.Plan(output, isRoot: true, hasApt: true).Should().Be(NodeSetupAction.InstallWithApt);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Without_root_or_apt_the_user_gets_instructions(bool isRoot, bool hasApt)
    {
        NodeRuntime.Plan(null, isRoot, hasApt).Should().Be(NodeSetupAction.Instructions);
    }

    [Fact]
    public void The_apt_script_installs_node_22_only_when_needed_and_checks_the_minor_version()
    {
        NodeRuntime.AptInstallScript.Should().Contain("setup_22.x");
        NodeRuntime.AptInstallScript.Should().Contain("apt-get install -y nodejs");
        // The guard must reject 22.11 as well as 20.x, not only compare the major.
        NodeRuntime.AptInstallScript.Should().Contain("12");
    }

    [Fact]
    public void Wsl_setup_uses_the_same_node_guard()
    {
        WslSetup.DevcontainerScript.Should().StartWith(NodeRuntime.AptInstallScript);
        WslSetup.DevcontainerScript.Should().EndWith("npm install -g @devcontainers/cli");
    }
}
