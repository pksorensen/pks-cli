using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PKS.Commands.Machine;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Machine;

[Trait("Category", "Unit")]
public class MachineCommandTests
{
    private const string Status = """
        {"BackendState":"Running", "Self":{"HostName":"desktop","DNSName":"desktop.tail.net.","Online":true},
         "Peer":{"key":{"HostName":"Lab","DNSName":"lab.tail.net.","Online":true}}}
        """;
    private readonly TestConsole _console = new();
    private readonly Mock<IActionGuard> _guard = new();

    private CommandApp App()
    {
        var runner = new Mock<IProcessRunner>(MockBehavior.Strict);
        runner.Setup(service => service.RunAsync("tailscale", "status --json", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessResult(0, Status, ""));
        var signer = new MachineHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(MachineHandler.Prefix + "machines", request.RequestUri!.AbsolutePath);
            const string machines = """
                {"machines":[{"name":"lab","label":"Lab PC","profiles":["files"],"os":"linux"},
                  {"name":"spare","label":"Spare","profiles":["shell"],"os":"windows"}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(machines) });
        }).CreateSigner();
        var services = new ServiceCollection().AddSingleton(runner.Object).AddSingleton(_guard.Object).AddSingleton(signer);
        var app = new CommandApp(new TypeRegistrar(services));
        app.Configure(config =>
        {
            config.ConfigureConsole(_console);
            config.AddBranch("machine", branch =>
            {
                branch.AddCommand<MachineListCommand>("list");
                branch.AddCommand<MachineConnectCommand>("connect");
            });
        });
        return app;
    }

    [Fact]
    public async Task List_merges_self_and_peers_and_marks_one_sided_entries()
    {
        Assert.Equal(0, await App().RunAsync(["machine", "list", "--signer", MachineHandler.Url, "--owner", "alice"]));
        Assert.Contains("Lab PC", _console.Output);
        Assert.Contains("lab.tail.net", _console.Output);
        Assert.Contains("signer only", _console.Output);
        Assert.Contains("tailnet only", _console.Output);
    }

    [Fact]
    public async Task Command_after_separator_reaches_the_SSH_guard_before_signing()
    {
        _guard.Setup(service => service.RequireAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActionGuardDeniedException(ActionIds.SshConnect, "stop here"));
        var result = await App().RunAsync(["machine", "connect", "lab", "--signer", MachineHandler.Url, "--profile", "command", "--", "hostname", "--short"]);
        Assert.Equal(1, result);
        Assert.Contains("stop here", _console.Output);
        _guard.Verify(service => service.RequireAsync(It.Is<ActionRequest>(request => request.Summary == "command access to sa-agentics@lab.tail.net"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Unknown_or_ambiguous_hosts_do_not_fall_back_to_public_DNS()
    {
        var peer = new TailnetDevice("Lab", "lab.tail.net.", true, []);
        var status = new TailnetStatus("Running", peer, new() { ["peer"] = peer });
        Assert.Throws<InvalidOperationException>(() => status.Resolve("missing"));
        Assert.Throws<InvalidOperationException>(() => status.Resolve("lab"));
    }
}
