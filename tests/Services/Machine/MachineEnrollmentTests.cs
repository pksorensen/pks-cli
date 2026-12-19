using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Moq;
using PKS.Commands.Machine;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Machine;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Machine;

[Trait("Category", "Unit")]
public class MachineEnrollmentTests
{
    private const string Main = "Include /etc/ssh/sshd_config.d/*.conf\nPort 22\n";
    private const string Ca = "ssh-ed25519 AAAA test\n";
    private readonly List<string> _requests = [];
    private MachineRegistration? _machine;
    private bool _failDelete;

    private async Task<HttpResponseMessage> ReplyAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath[MachineHandler.Prefix.Length..];
        _requests.Add($"{request.Method} {path}");
        switch (_requests.Last())
        {
            case "GET machines":
                var machines = _machine == null ? Array.Empty<MachineRegistration>() : [_machine];
                return new() { Content = JsonContent.Create(new { machines }) };
            case "GET ca.pub":
                return _machine == null ? new(HttpStatusCode.NotFound) : new() { Content = new StringContent(Ca) };
            case "PUT machines/lab":
                using (var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()))
                {
                    var body = doc.RootElement;
                    Assert.Equal(4, body.EnumerateObject().Count());
                    Assert.Equal("internal-sftp", body.GetProperty("filesForceCommand").GetString());
                    _machine = new("lab", body.GetProperty("label").GetString()!, body.GetProperty("os").GetString()!,
                        body.GetProperty("profiles").Deserialize<string[]>()!);
                }
                return new() { Content = JsonContent.Create(_machine) };
            case "DELETE machines/lab":
                if (_failDelete) return new(HttpStatusCode.ServiceUnavailable);
                _machine = null;
                return new(HttpStatusCode.NoContent);
            default: throw new InvalidOperationException(_requests.Last());
        }
    }

    private async Task<MachineEnrollment> EnrollmentAsync(FakeHost host) => new(host, await new MachineHandler(ReplyAsync).LoginAsync());

    [Theory]
    [InlineData("GPU Box_2", "gpu-box-2")]
    [InlineData("__Lab.Example!!", "lab-example")]
    [InlineData("--ø--", "machine")]
    [InlineData("9ABC", "9abc")]
    public void Hostname_is_sanitized_and_limited(string input, string expected)
    {
        Assert.Equal(expected, MachineRegistration.Sanitize(input));
        Assert.Equal(new string('a', 63), MachineRegistration.Sanitize(new string('A', 75)));
    }

    [Theory]
    [InlineData(false, "Port 22\nMatch Group staff\n    X11Forwarding yes\n")]
    [InlineData(true, "\uFEFFPort 22\r\n  mAtCh Group administrators\r\n   PasswordAuthentication no")]
    [InlineData(true, "Port 22")]
    [InlineData(true, "Port 22\r\n")]
    [InlineData(false, "")]
    public void Block_is_idempotent_and_reversible(bool windows, string original)
    {
        var layout = new MachineLayout(windows) { UserProfile = @"C:\Users\lab" };
        var block = layout.Block(layout.DefaultFolder, true);
        var text = MachineSshConfig.Insert(original, block, !windows);
        Assert.Equal(text, MachineSshConfig.Insert(text, block, !windows));
        Assert.Equal(original, MachineSshConfig.Remove(text));
        Assert.Contains($"TrustedUserCAKeys {layout.Ca}", text);
        Assert.Contains($"AuthorizedPrincipalsFile {layout.Principals}", text);
        Assert.Contains("ChrootDirectory " + layout.DefaultFolder.Replace('\\', '/'), text);
        Assert.Contains("ForceCommand internal-sftp", text);
        Assert.Contains("PermitTTY yes", text);
        foreach (var directive in new[] { "AuthorizedKeysFile none", "PasswordAuthentication no", "AllowTcpForwarding no", "AllowAgentForwarding no", "X11Forwarding no" })
            Assert.Contains(directive, text);
        if (original.Contains("Group")) Assert.True(text.IndexOf("Match User sa-agentics", StringComparison.Ordinal) < text.IndexOf("Group", StringComparison.Ordinal));
        var changed = MachineSshConfig.Insert(text, layout.Block(layout.DefaultFolder, false), !windows);
        Assert.DoesNotContain("ChrootDirectory", changed);
        Assert.DoesNotContain("ForceCommand", changed);
        Assert.Equal(original, MachineSshConfig.Remove(changed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_is_read_only_and_plans_login_only_if_needed(bool running)
    {
        var host = new FakeHost { Running = running };
        var plan = await (await EnrollmentAsync(host)).EnrollAsync("lab", null, null, "files");
        Assert.Equal(!running, plan.Steps.Any(step => step.Change.StartsWith("tailscale up --advertise-tags=tag:pks-machine")));
        Assert.Equal(new[] { "GET machines", "GET ca.pub" }, _requests);
        Assert.Empty(host.Actions);
    }

    [Fact]
    public async Task Missing_Tailscale_on_Linux_plans_the_install_command_without_changing_anything()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(instance => instance.RunAsync("tailscale", "status --json", null, default)).ThrowsAsync(new Win32Exception(2));
        var host = new FakeHost { Runner = runner.Object };
        var plan = await (await EnrollmentAsync(host)).EnrollAsync("lab", null, null, "files");
        Assert.Contains(plan.Steps, step => step.Step == "Tailscale install" && step.Change == MachineEnrollment.LinuxTailscaleInstall);
        Assert.Contains(plan.Steps, step => step.Step == "Tailscale");
        Assert.Empty(host.Actions);
    }

    [Fact]
    public async Task Missing_Tailscale_on_Windows_plans_install_then_login_and_applies_both()
    {
        var host = new FakeHost(windows: true) { Installed = false, Running = false };
        var plan = await (await EnrollmentAsync(host)).EnrollAsync("lab", null, "C:\\pks", "files");
        var steps = plan.Steps.Select(step => step.Step).ToList();
        Assert.True(steps.IndexOf("Tailscale install") >= 0 && steps.IndexOf("Tailscale install") < steps.IndexOf("Tailscale"));
        Assert.Empty(host.Actions);
        foreach (var step in plan.Steps.Where(step => step.Step.StartsWith("Tailscale"))) await step.Run();
        Assert.Equal(new[] { "install tailscale", "join" }, host.Actions.Where(a => !a.StartsWith("write ")).ToArray());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Dry_run_or_noninteractive_without_yes_shows_diff_only(bool dryRun, bool yes)
    {
        var host = new FakeHost();
        var console = new TestConsole();
        var command = new MachineEnrollCommand(new MachineHandler(ReplyAsync).CreateSigner(), host, console);
        var context = new CommandContext(Mock.Of<IRemainingArguments>(), "enroll", null);
        var result = await command.ExecuteAsync(context, new() { Name = "lab", Signer = MachineHandler.Url, DryRun = dryRun, Yes = yes });
        Assert.Equal(0, result);
        Assert.Contains("No changes applied", console.Output);
        Assert.Empty(host.Actions);
        Assert.DoesNotContain(_requests, request => !request.StartsWith("GET"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_registration_bootstraps_CA_and_second_plan_is_empty(bool windows)
    {
        var host = new FakeHost(windows) { Running = false };
        var enrollment = await EnrollmentAsync(host);
        var layout = host.Layout;
        var original = host.Read(layout.Main);
        await (await enrollment.EnrollAsync("lab", "Laptop", null, "files")).ApplyAsync();
        Assert.Equal(new[] { "GET machines", "GET ca.pub", "PUT machines/lab", "GET ca.pub" }, _requests);
        Assert.Equal(Ca, host.Read(layout.Ca));
        Assert.Equal("pks.lab\n", host.Read(layout.Principals));
        var saved = enrollment.Previous()!;
        Assert.Equal("Laptop", saved.Label);
        Assert.Equal(new[] { "files" }, saved.Profiles);
        Assert.Contains("Match User sa-agentics", host.Read(windows ? layout.Main : layout.DropIn));
        Assert.Equal(windows, host.Actions.Contains("firewall on"));
        Assert.Equal(!windows, host.Actions.Contains("create files"));
        Assert.True(host.Actions.IndexOf("validate") < host.Actions.IndexOf("restart"));
        var json = host.Read(layout.Manifest)!;
        Assert.Equal(json, MachineManifest.Parse(json).Serialize());
        Assert.True(MachineManifest.Parse(json).Joined);
        Assert.Empty((await enrollment.EnrollAsync("lab", "Laptop", null, "files")).Steps);
        await (await enrollment.UnenrollAsync(false, false)).ApplyAsync();
        Assert.Contains("logout", host.Actions);
        Assert.Contains("delete user", host.Actions);
        Assert.Equal(windows, host.Actions.Contains("firewall off"));
        Assert.Null(host.Read(layout.Manifest));
        Assert.Null(host.Read(layout.DropIn));
        Assert.Null(host.Read(layout.Ca));
        Assert.Null(host.Read(layout.Principals));
        Assert.Equal(original, host.Read(layout.Main));
        Assert.Equal("DELETE machines/lab", _requests.Last());
    }

    [Fact]
    public void Linux_without_drop_in_keeps_global_settings_outside_match()
    {
        var layout = new MachineLayout(false);
        const string original = "Port 22\nSubsystem sftp internal-sftp";
        var config = MachineSshConfig.Insert(original, layout.Block("/srv/pks", true), true);
        Assert.StartsWith(MachineSshConfig.Begin, config);
        Assert.True(config.IndexOf("Subsystem", StringComparison.Ordinal) < config.IndexOf("Match User", StringComparison.Ordinal));
        Assert.Equal(original, MachineSshConfig.Remove(config));
    }

    [Fact]
    public async Task Windows_firewall_is_scoped_before_starting_new_server()
    {
        var host = new FakeHost(true) { Service = SshService.Missing };
        var enrollment = await EnrollmentAsync(host);
        await (await enrollment.EnrollAsync("lab", null, null, "files")).ApplyAsync();
        Assert.Equal(new[] { "install", "firewall on", "start" }, host.Actions.Where(action => !action.StartsWith("write")).Take(3));
    }

    [Fact]
    public async Task Resume_unenroll_after_a_failed_delete_does_not_remove_user_again()
    {
        var host = new FakeHost { Running = false };
        var enrollment = await EnrollmentAsync(host);
        await (await enrollment.EnrollAsync("lab", null, null, "files")).ApplyAsync();
        _failDelete = true;
        var plan = await enrollment.UnenrollAsync(false, false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.ApplyAsync());
        Assert.DoesNotContain("logout", host.Actions);
        _failDelete = false;
        await (await enrollment.UnenrollAsync(false, false)).ApplyAsync();
        Assert.Single(host.Actions, action => action == "delete user");
        Assert.Contains("logout", host.Actions);
        Assert.Null(host.Read(host.Layout.Manifest));
    }

    [Fact]
    public async Task Invalid_sshd_rolls_back_all_trust_files_without_restart()
    {
        var host = new FakeHost { Invalid = true };
        var layout = host.Layout;
        host.Files[layout.Main] = "Port 22\n";
        var plan = await (await EnrollmentAsync(host)).EnrollAsync("lab", null, null, "files,command");
        await Assert.ThrowsAsync<InvalidDataException>(() => plan.ApplyAsync());
        Assert.Equal("Port 22\n", host.Read(layout.Main));
        Assert.Null(host.Read(layout.Ca));
        Assert.Null(host.Read(layout.Principals));
        Assert.DoesNotContain("restart", host.Actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unenroll_respects_ownership_and_keep_switches(bool keep)
    {
        var host = new FakeHost();
        var manifest = new MachineManifest
        {
            Signer = MachineHandler.Url,
            Owner = "alice",
            Name = "lab",
            Folder = "/srv/pks",
            CreatedUser = keep,
            CreatedFolder = keep,
            Joined = keep
        };
        host.Files[host.Layout.Manifest] = manifest.Serialize();
        host.Files[host.Layout.Ca] = "unmanaged";
        var enrollment = await EnrollmentAsync(host);
        await (await enrollment.UnenrollAsync(keep, keep)).ApplyAsync();
        Assert.Equal(new[] { "write " + host.Layout.Manifest }, host.Actions);
        Assert.Equal("unmanaged", host.Read(host.Layout.Ca));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Nonempty_folder_is_preserved_with_a_warning()
    {
        var host = new FakeHost { Nonempty = true };
        var enrollment = await EnrollmentAsync(host);
        await (await enrollment.EnrollAsync("lab", null, null, "files")).ApplyAsync();
        var plan = await enrollment.UnenrollAsync(false, false);
        await plan.ApplyAsync();
        Assert.Contains(plan.Warnings, message => message.Contains("non-empty"));
        Assert.DoesNotContain("logout", host.Actions);
    }

    private sealed class FakeHost(bool windows = false) : IMachineHost
    {
        public MachineLayout Layout { get; } = new(windows) { UserProfile = windows ? @"C:\Users\lab" : "/home/lab" };
        public Dictionary<string, string> Files { get; } = new() { [new MachineLayout(windows).Main] = windows ? "Port 22\r\nMatch Group administrators\r\n" : Main };
        public List<string> Actions { get; } = [];
        public bool Running { get; set; } = true;
        public bool Installed { get; set; } = true;
        public SshService Service { get; init; } = SshService.Running;
        public bool Invalid { get; init; }
        public bool Nonempty { get; init; }
        public IProcessRunner? Runner { get; init; }
        public Task CheckAdminAsync() => Task.CompletedTask;
        public Task<TailnetStatus> TailnetAsync() => Runner == null ? Task.FromResult(new TailnetStatus(!Installed ? TailnetStatus.NotInstalled : Running ? "Running" : "NeedsLogin", null, null)) : TailscaleService.ReadStatusAsync(Runner);
        public Task<MachineState> InspectAsync(string folder) => Task.FromResult(new MachineState(Service,
            Actions.Contains("create user"), Actions.Contains("create folder"), Actions.Contains("create files"), Actions.Contains("firewall on"), false, Actions.Contains("grant")));
        public string? Read(string path) => Files.GetValueOrDefault(path);
        public void Write(string path, string? text)
        {
            Actions.Add("write " + path);
            if (text == null) Files.Remove(path);
            else Files[path] = text;
        }

        private Task Log(string action) { Actions.Add(action); return Task.CompletedTask; }
        public Task JoinAsync() { Running = true; return Log("join"); }
        public Task InstallTailscaleAsync() { Installed = true; return Log("install tailscale"); }
        public Task LogoutAsync() => Log("logout");
        public Task InstallServerAsync() => Log("install");
        public Task StartServerAsync() => Log("start");
        public Task ValidateAsync() => Invalid ? throw new InvalidDataException() : Log("validate");
        public Task RestartAsync() => Log("restart");
        public Task CreateUserAsync(string folder) => Log("create user");
        public Task RemoveUserAsync() => Log("delete user");
        public Task CreateFolderAsync(string path, bool writable) => Log(writable ? "create files" : "create folder");
        public bool RemoveIfEmpty(string path) { Actions.Add("remove " + path); return !Nonempty; }
        public Task GrantAccessAsync(string folder, bool grant) => Log(grant ? "grant" : "revoke");
        public Task SetFirewallAsync(bool enable, bool changeDefault) => Log(enable ? "firewall on" : "firewall off");
    }
}
