using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Moq;
using PKS.Commands.Agentics.Threads;
using PKS.Infrastructure.Services.Agentics;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Commands.Agentics;

[Trait("Category", "Core")]
public class AgenticsThreadCommandTests
{
    private sealed class Server : HttpMessageHandler
    {
        public List<(string Method, string Path, string? Token, string? Body)> Calls { get; } = [];
        public string Ask { get; set; } = "null";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add((r.Method.Method, r.RequestUri!.PathAndQuery, r.Headers.Authorization?.Parameter, r.Content is null ? null : await r.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent("""{"id":"t-1","ask":ASK,"machines":[{"runnerId":"r-1","name":"box","online":true},{"runnerId":"r-2","name":"old","online":false}]}""".Replace("ASK", Ask)),
            };
        }
    }

    private readonly Server _server = new();
    private readonly Mock<IAgenticsAuthService> _auth = new(MockBehavior.Strict);
    private readonly TestConsole _console = new();

    private Task<int> Run(AgenticsThreadCommand.Settings settings, string? token = "person")
    {
        // Strict: asking for anything but the person's own token fails the test.
        _auth.Setup(a => a.GetUserTokenAsync("https://agentics.dk", null)).ReturnsAsync(token);
        return new AgenticsThreadCommand(_auth.Object, _console, new HttpClient(_server)).ExecuteAsync(null!, settings);
    }

    [Fact]
    public async Task Start_PicksTheMachineThatIsOnline()
    {
        (await Run(new() { Action = "start", Project = "acme/widget", First = "Hello", Model = "haiku" })).Should().Be(0);

        _server.Calls.Select(c => (c.Method, c.Path)).Should().Equal(
            ("GET", "/api/owners/acme/projects/widget/threads/hosts"), ("POST", "/api/owners/acme/projects/widget/threads"));
        _server.Calls.Should().OnlyContain(c => c.Token == "person");
        var body = JsonNode.Parse(_server.Calls[1].Body!)!;
        ((string)body["runnerId"]!).Should().Be("r-1");
        ((string)body["text"]!).Should().Be("Hello");
        ((string)body["agent"]!).Should().Be("claude");
        ((string)body["model"]!).Should().Be("haiku");
    }

    [Fact]
    public async Task Send_WritesToTheThread()
    {
        (await Run(new() { Action = "send", Project = "acme/widget", First = "t-1", Second = "Go on" })).Should().Be(0);

        _server.Calls.Should().ContainSingle().Which.Path.Should().Be("/api/owners/acme/projects/widget/threads/t-1/messages");
        _server.Calls[0].Body.Should().Contain("Go on");
    }

    [Fact]
    public async Task Answer_GoesToTheQuestionThatIsOpen()
    {
        _server.Ask = """{"toolUseId":"q-1","questions":[{"question":"Which season?"},{"question":"Which drinks?"}]}""";
        (await Run(new() { Action = "answer", Project = "acme/widget", First = "t-1", Second = "Winter\nTea, Water" })).Should().Be(0);

        _server.Calls.Select(c => (c.Method, c.Path)).Should().Equal(
            ("GET", "/api/owners/acme/projects/widget/threads/t-1"), ("POST", "/api/owners/acme/projects/widget/threads/t-1/answer"));
        var body = JsonNode.Parse(_server.Calls[1].Body!)!;
        ((string)body["toolUseId"]!).Should().Be("q-1");
        ((string)body["answer"]!).Should().Be("Which season?\nWinter\n\nWhich drinks?\nTea, Water");
    }

    [Theory]
    [InlineData("null", "Green")]
    [InlineData("""{"toolUseId":"q-1","questions":[{"question":"A?"},{"question":"B?"}]}""", "only one line")]
    public async Task Answer_WithoutAQuestionOrALineForEach_SendsNothing(string ask, string text)
    {
        _server.Ask = ask;
        (await Run(new() { Action = "answer", Project = "acme/widget", First = "t-1", Second = text })).Should().Be(1);
        _server.Calls.Should().OnlyContain(c => c.Method == "GET");
    }

    [Theory]
    [InlineData("start", "acme", "Hello")]
    [InlineData("start", "acme/widget", null)]
    [InlineData("send", "acme/widget", "t-1")]
    [InlineData("show", "acme/widget", null)]
    [InlineData("answer", "acme/widget", "t-1")]
    [InlineData("dance", "acme/widget", null)]
    public async Task IncompleteOrUnknownInput_IsRefused(string action, string project, string? first)
        => (await Run(new() { Action = action, Project = project, First = first })).Should().Be(1);

    [Fact]
    public async Task NotSignedIn_CallsNobody()
    {
        (await Run(new() { Action = "list", Project = "acme/widget" }, token: null)).Should().Be(1);
        _server.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task TheServersRefusal_IsShown()
    {
        _server.Status = HttpStatusCode.Conflict;
        (await Run(new() { Action = "stop", Project = "acme/widget", First = "t-1" })).Should().Be(1);
        _console.Output.Should().Contain("409");
    }

    [Theory]
    [InlineData("old", "r-2")]
    [InlineData("r-2", "r-2")]
    public void ANamedMachine_IsUsedAlsoWhenItIsOffline(string wanted, string expected)
        => AgenticsThreadCommand.ChooseMachine(
            [JsonNode.Parse("""{"runnerId":"r-1","name":"box","online":true}"""), JsonNode.Parse("""{"runnerId":"r-2","name":"old","online":false}""")],
            wanted).Should().Be(expected);
}
