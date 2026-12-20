using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure.Services.Runner;

public class WslSetupTests
{
    private sealed class FakeShell(Dictionary<string, (int, string)> answers) : IWslShell
    {
        public List<string> Interactive { get; } = new();
        public Task<(int Exit, string Output)> RunAsync(params string[] args) =>
            Task.FromResult(answers.TryGetValue(args[0], out var a) ? a : (0, ""));
        public Task<int> RunInteractiveAsync(string file, params string[] args)
        {
            Interactive.Add(file + " " + string.Join(' ', args));
            return Task.FromResult(0);
        }
    }

    // Captured on wingpu 2026-12-19 with WSL_UTF8=1: WSL 2.4.13, no distribution.
    private const string NoDistros = "Windows Subsystem for Linux has no installed distributions.\nYou can resolve this by installing a distribution with the instructions below:\n";

    [Fact]
    public async Task Inspect_without_distro_reports_wsl_but_no_ubuntu()
    {
        var setup = new WslSetup(new FakeShell(new() { ["--list"] = (-1, NoDistros) }));
        var state = await setup.InspectAsync();
        state.Should().Be(new WslState(true, true, false));
    }

    [Fact]
    public async Task Inspect_without_wsl()
    {
        var setup = new WslSetup(new FakeShell(new() { ["--status"] = (-1, "") }));
        (await setup.InspectAsync()).Wsl.Should().BeFalse();
    }

    [Fact]
    public async Task Inspect_reads_the_probe()
    {
        var setup = new WslSetup(new FakeShell(new()
        {
            ["--list"] = (0, "docker-desktop\nUbuntu\n"),
            ["-d"] = (0, "user=pks\nsystemd=1\ndockerd=1\ndocker=1\ndevcontainer=1\npks=1\n"),
        }));
        var state = await setup.InspectAsync();
        state.Ready.Should().BeTrue();
        state.User.Should().Be("pks");
    }

    [Fact]
    public void Fresh_machine_with_wsl_plans_ubuntu_systemd_engine_and_tools()
    {
        var plan = new WslSetup(new FakeShell(new())).Plan(new WslState(true, true, false), ContainerEngine.Engine);
        plan.Steps.Select(s => s.Step).Should().Equal("Ubuntu", "systemd", "Docker Engine", "Docker access", "devcontainer CLI", "pks");
    }

    [Fact]
    public void No_wsl_plans_only_the_install()
    {
        var plan = new WslSetup(new FakeShell(new())).Plan(new WslState(false, false, false), ContainerEngine.Engine);
        plan.Steps.Select(s => s.Step).Should().Equal("WSL");
    }

    [Fact]
    public void Podman_and_desktop_replace_the_engine_steps()
    {
        var state = new WslState(true, false, true, "pks", Systemd: true, Devcontainer: true, Pks: true);
        var setup = new WslSetup(new FakeShell(new()));
        setup.Plan(state, ContainerEngine.Podman).Steps.Select(s => s.Step).Should().Equal("WSL update", "Podman");
        setup.Plan(state, ContainerEngine.DockerDesktop).Steps.Select(s => s.Step).Should().Equal("WSL update", "Docker Desktop");
    }

    [Fact]
    public async Task Docker_desktop_step_pauses_for_the_integration_setting()
    {
        var state = new WslState(true, true, true, "pks", Systemd: true, Devcontainer: true, Pks: true);
        var plan = new WslSetup(new FakeShell(new())).Plan(state, ContainerEngine.DockerDesktop);
        await FluentActions.Awaiting(() => plan.ApplyAsync()).Should().ThrowAsync<WslSetupPausedException>();
    }

    [Fact]
    public async Task Docker_access_uses_the_probed_user_and_terminates_only_ubuntu()
    {
        var shell = new FakeShell(new());
        var state = new WslState(true, true, true, "pks", Systemd: true, Dockerd: true, Devcontainer: true, Pks: true);
        await new WslSetup(shell).Plan(state, ContainerEngine.Engine).ApplyAsync();
        shell.Interactive.Should().Contain(c => c.Contains("usermod -aG docker 'pks'"));
        shell.Interactive.Should().Contain("wsl.exe --terminate Ubuntu");
        shell.Interactive.Should().NotContain(c => c.Contains("--shutdown"));
    }

    [Fact]
    public async Task Ubuntu_install_that_needs_a_restart_pauses_before_systemd()
    {
        // PX13 20/12: the install exits 0, says a restart is needed, and no distro exists.
        var shell = new FakeShell(new() { ["--list"] = (-1, NoDistros) });
        var plan = new WslSetup(shell).Plan(new WslState(true, true, false), ContainerEngine.Engine);
        await FluentActions.Awaiting(() => plan.ApplyAsync()).Should().ThrowAsync<WslSetupPausedException>().WithMessage("*Restart*");
        shell.Interactive.Should().NotContain(c => c.Contains("-u root"));
    }

    [Fact]
    public async Task Ubuntu_install_that_worked_goes_on_to_systemd()
    {
        var shell = new FakeShell(new() { ["--list"] = (0, "Ubuntu\n") });
        var plan = new WslSetup(shell).Plan(new WslState(true, true, false), ContainerEngine.Engine);
        await plan.ApplyAsync();
        shell.Interactive.Should().Contain(c => c.Contains("systemd=true"));
    }

    [Fact]
    public async Task Pks_step_installs_icu_as_root_first()
    {
        // PX13 20/12: Ubuntu 26.04 in WSL has no ICU, and pks died at start without it.
        var shell = new FakeShell(new());
        var state = new WslState(true, true, true, "pks", Systemd: true, Docker: true, Dockerd: true, Devcontainer: true);
        await new WslSetup(shell).Plan(state, ContainerEngine.Engine).ApplyAsync();
        shell.Interactive.Should().HaveCount(2);
        shell.Interactive[0].Should().Contain("-u root").And.Contain("libicu-dev");
        shell.Interactive[1].Should().Contain("install/pks-cli.sh");
    }

    [Fact]
    public void Ready_needs_engine_cli_and_pks()
    {
        WslSetup.ParseProbe(true, "user=a\ndocker=1\ndevcontainer=1\n").Ready.Should().BeFalse();
        WslSetup.ParseProbe(true, "user=a\ndocker=1\ndevcontainer=1\npks=1\n").Ready.Should().BeTrue();
    }
}

public class WslSetupDistroTests
{
    [Fact]
    public void Picks_plain_ubuntu_first_then_a_versioned_one()
    {
        WslSetup.PickDistro(new[] { "docker-desktop", "Ubuntu-24.04", "Ubuntu" }).Should().Be("Ubuntu");
        WslSetup.PickDistro(new[] { "docker-desktop", "Ubuntu-24.04" }).Should().Be("Ubuntu-24.04");
        WslSetup.PickDistro(new[] { "docker-desktop", "Debian" }).Should().BeNull();
    }
}
