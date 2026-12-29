using System.Net;
using FluentAssertions;
using Moq;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Commands.Agentics.Runner;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AgenticsRunnerUnregisterCommandTests
{
    private readonly AgenticsRunnerConfiguration _configuration = new();
    private readonly Mock<IAgenticsRunnerConfigurationService> _configService = new();
    private readonly Mock<ILocalRunnerStore> _store = new();
    private readonly Mock<ILocalRunnerSupervisor> _supervisor = new();
    private readonly List<string> _requests = [];
    private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
    private readonly TestConsole _console = new();

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private void Register(string project, string? sshTarget = null) => _configuration.Registrations.Add(new AgenticsRunnerRegistration
    {
        Id = $"id-{project}",
        Token = $"token-{project}",
        Owner = "acme",
        Project = project,
        Server = "https://agentics.test",
        Profile = new RunnerProfile { SshTargetLabel = sshTarget },
    });

    /// <summary>Through the real parser: whether <c>--all</c> is accepted alone is part of the contract.</summary>
    private int Run(params string[] args)
    {
        _configService.Setup(c => c.LoadAsync()).ReturnsAsync(_configuration);
        var http = new Mock<IHttpClientFactory>();
        http.Setup(h => h.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Handler(request =>
        {
            _requests.Add($"{request.Method} {request.RequestUri} {request.Headers.Authorization}");
            return _respond(request);
        })));

        var registrar = new Mock<ITypeRegistrar>();
        var resolver = new Mock<ITypeResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<Type>())).Returns((Type? type) =>
            type == typeof(AgenticsRunnerUnregisterCommand)
                ? new AgenticsRunnerUnregisterCommand(_configService.Object, _store.Object, _supervisor.Object, _console, http.Object)
                : type is { IsClass: true, IsAbstract: false } && type.GetConstructor(Type.EmptyTypes) != null
                    ? Activator.CreateInstance(type)
                    : null);
        registrar.Setup(r => r.Build()).Returns(resolver.Object);

        var app = new CommandApp<AgenticsRunnerUnregisterCommand>(registrar.Object);
        app.Configure(c => c.ConfigureConsole(_console));
        return app.Run(args);
    }

    [Fact]
    public void All_DeletesEveryRunnerWithItsOwnToken()
    {
        Register("one");
        Register("two");

        Run("--all").Should().Be(0);

        _requests.Should().Equal(
            "DELETE https://agentics.test/api/owners/acme/projects/one/runners/id-one Bearer token-one",
            "DELETE https://agentics.test/api/owners/acme/projects/two/runners/id-two Bearer token-two");
        _configuration.Registrations.Should().BeEmpty();
        _configService.Verify(c => c.SaveAsync(_configuration), Times.Exactly(2));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public void All_RunnerTheServerNoLongerKnows_CountsAsRemoved(HttpStatusCode status)
    {
        Register("one");
        _respond = _ => new HttpResponseMessage(status);

        Run("--all").Should().Be(0);

        _configuration.Registrations.Should().BeEmpty();
    }

    [Fact]
    public void All_KeepsWhatCouldNotBeRemoved_TakesTheRest_AndExits1()
    {
        Register("broken");
        Register("offline");
        Register("fine");
        _respond = request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("broken") => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            var p when p.Contains("offline") => throw new HttpRequestException("no route"),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        };

        Run("--all").Should().Be(1);

        _configuration.Registrations.Select(r => r.Project).Should().Equal("broken", "offline");
    }

    [Fact]
    public void All_LeavesARunnerThatWasHandedToAnotherMachine()
    {
        Register("remote", sshTarget: "my-server");

        Run("--all").Should().Be(0);

        _requests.Should().BeEmpty();
        _configuration.Registrations.Should().ContainSingle();
    }

    [Fact]
    public void All_WithNothingRegistered_Succeeds() => Run("--all").Should().Be(0);

    [Fact]
    public void All_StopsABackgroundRunnerFirst()
    {
        Register("one");
        var record = new LocalRunnerRecord { Owner = "acme", Project = "one" };
        _store.Setup(s => s.FindAsync("acme", "one", It.IsAny<CancellationToken>())).ReturnsAsync(record);
        _supervisor.Setup(s => s.IsAliveAsync(record, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        Run("--all").Should().Be(0);

        _supervisor.Verify(s => s.StopAsync(record, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.RemoveAsync("acme", "one", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("--all", "acme/one")]
    [InlineData("--all", "--keep-running")]
    [InlineData]
    public void UnclearRequest_DoesNothing(params string[] args)
    {
        Register("one");

        Run(args).Should().Be(1);

        _requests.Should().BeEmpty();
        _configuration.Registrations.Should().ContainSingle();
    }

    [Fact]
    public void ByName_StaysLocal()
    {
        Register("one");
        Register("two");

        Run("acme/one").Should().Be(0);

        _requests.Should().BeEmpty();
        _configuration.Registrations.Should().ContainSingle().Which.Project.Should().Be("two");
    }
}
