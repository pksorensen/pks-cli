using System.Net;
using System.Text;
using FluentAssertions;
using Moq;
using PKS.Commands.Agentics;
using PKS.Infrastructure.Services.Agentics;
using Spectre.Console.Cli;
using Xunit;

namespace PKS.CLI.Tests.Commands.Agentics;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class AgenticsProjectsCommandTests
{
    [Fact]
    public async Task Prints_one_plain_line_per_project()
    {
        var (code, output, handler) = await Run("token", HttpStatusCode.OK,
            """[{"owner":"demo","id":"side","name":"Forårs\u001b[31m\nside","features":{}},{"owner":"demo","id":"b"}]""");

        code.Should().Be(0);
        output.ReplaceLineEndings("\n").Should().Be("demo/side\tForårs[31mside\ndemo/b\tb\n");
        handler.Url.Should().Be("https://agentics.dk/api/me/projects");
        handler.Bearer.Should().Be("token");
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK, "[]", 2)]
    [InlineData("t", HttpStatusCode.Unauthorized, "", 2)]
    [InlineData("t", HttpStatusCode.Forbidden, "", 2)]
    [InlineData("t", HttpStatusCode.BadGateway, "", 1)]
    [InlineData("t", HttpStatusCode.OK, "<html>", 1)]
    [InlineData("t", HttpStatusCode.OK, """{"error":"x"}""", 1)]
    [InlineData("t", HttpStatusCode.OK, "[]", 0)]
    public async Task The_exit_code_tells_a_missing_login_from_other_errors(string? token, HttpStatusCode status, string body, int expected)
    {
        var (code, output, _) = await Run(token, status, body);

        code.Should().Be(expected);
        output.Should().BeEmpty();
    }

    private static async Task<(int, string, Handler)> Run(string? token, HttpStatusCode status, string body)
    {
        var auth = new Mock<IAgenticsAuthService>();
        auth.Setup(a => a.GetUserTokenAsync(It.IsAny<string>(), null)).ReturnsAsync(token);
        var handler = new Handler(status, body);
        var output = new StringWriter();
        var command = new AgenticsProjectsCommand(auth.Object, handler, output, new StringWriter());
        var context = new CommandContext(Mock.Of<IRemainingArguments>(), "projects", null);

        return (await command.ExecuteAsync(context, new AgenticsProjectsCommand.Settings { Server = "agentics.dk" }), output.ToString(), handler);
    }

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Bearer { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString();
            Bearer = request.Headers.Authorization?.Parameter;

            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
