using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.CLI.Tests.Infrastructure;
using PKS.Infrastructure.Services.Aipp;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Aipp;

/// <summary>The app's way to an MCP server on this machine, with a server written as a shell script.</summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class McpRelayTests : IAsyncLifetime
{
    // It answers "stop" by stopping, and says in each answer which tool was called.
    private const string Script = """
        while IFS= read -r line; do
          id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9]*\).*/\1/p')
          case "$line" in
            *'"method":"initialize"'*) echo "{\"jsonrpc\":\"2.0\",\"id\":$id,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"fake\",\"version\":\"1\"},\"capabilities\":{}}}";;
            *'"tools/list"'*) echo "{\"jsonrpc\":\"2.0\",\"id\":$id,\"result\":{\"tools\":[{\"name\":\"read\",\"_meta\":{\"ui\":{\"visibility\":[\"model\",\"app\"]}}},{\"name\":\"plain\"},{\"name\":\"stop\"},{\"name\":\"approve\",\"_meta\":{\"ui\":{\"visibility\":[\"app\"]}}}]}}";;
            *'"name":"stop"'*) exit 0;;
            *'"tools/call"'*) echo "{\"jsonrpc\":\"2.0\",\"id\":$id,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"done\"}],\"_meta\":{\"code\":\"secret\"}}}";;
          esac
        done
        """;

    private readonly HttpClient _client = new();
    private readonly Gateway _gateway = new();
    private McpRelay? _relay;
    private LocalAippServer? _server;
    private int _port;

    private sealed class Platform : IAippUpstream
    {
        public string Origin => "https://platform.test";
        public IReadOnlyList<AippProject> Projects { get; } =
            [new("alpha", "Alpha A/S", null, "https://gateway.test/line/openai/v1", "api-key", ["gpt-a", "speech-transcribe"], "gpt-a")];

        public Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default) => Task.FromResult(SecretValue.From("key"));
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public List<(string Url, string? Type, byte[] Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.AbsoluteUri, request.Content!.Headers.ContentType?.ToString(), await request.Content.ReadAsByteArrayAsync(ct)));

            return AspTestPlatform.Json("""{"text":"hej"}""");
        }
    }

    public async Task InitializeAsync()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var platform = new Platform();
        if (!OperatingSystem.IsWindows()) _relay = await McpRelay.StartAsync("/bin/sh", ["-c", Script]);
        _server = new LocalAippServer(platform, platform.Projects[0], new LocalAippOptions(_port, Tools: _relay), _gateway);
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        if (_relay is not null) await _relay.DisposeAsync();
        _client.Dispose();
    }

    private async Task<HttpResponseMessage> Send(string body, string? origin = "own", string type = "application/json")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/mcp") { Content = new StringContent(body, Encoding.UTF8, type) };
        if (origin is not null) request.Headers.Add("Origin", origin == "own" ? $"http://127.0.0.1:{_port}" : origin);

        return await _client.SendAsync(request);
    }

    private static string Call(string tool) => """{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"TOOL","arguments":{}}}""".Replace("TOOL", tool);

    private async Task<JsonNode> Json(string body) => JsonNode.Parse(await (await Send(body)).Content.ReadAsStringAsync())!;

    [Fact]
    public async Task TheApp_CanListAndCallTools_WithItsOwnIds()
    {
        if (OperatingSystem.IsWindows()) return;

        (await Json("""{"jsonrpc":"2.0","id":7,"method":"initialize","params":{}}"""))["result"]!["serverInfo"]!["name"]!.GetValue<string>().Should().Be("fake");
        (await Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var answer = await Json(Call("read"));

        answer["id"]!.GetValue<string>().Should().Be("a");
        answer["result"]!["content"]![0]!["text"]!.GetValue<string>().Should().Be("done");
    }

    [Fact]
    public async Task WhatIsForTheServersOwnCard_IsNotForTheApp()
    {
        if (OperatingSystem.IsWindows()) return;

        var list = await Json("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).Should().Equal("read", "plain", "stop");
        list.ToJsonString().Should().NotContain("_meta");
        (await Json(Call("approve")))["error"]!["code"]!.GetValue<int>().Should().Be(-32602);
        (await Json(Call("read"))).ToJsonString().Should().NotContain("secret");
        (await Json("""{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{}}"""))["error"]!["code"]!.GetValue<int>().Should().Be(-32601);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("https://elsewhere.test")]
    public async Task OnlyTheAppServedHere_MayUseTheTools(string? origin)
    {
        if (OperatingSystem.IsWindows()) return;

        (await Send(Call("read"), origin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ABodyThatIsNotOneMessage_IsRefused()
    {
        if (OperatingSystem.IsWindows()) return;

        (await Send("[]")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Send("{")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Send(Call("read"), type: "text/plain")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AServerThatStopped_IsSaidSo()
    {
        if (OperatingSystem.IsWindows()) return;

        (await Send(Call("stop"))).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await Send(Call("read"))).StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task Sound_GoesOnUntouched_ToAModelOfTheProject()
    {
        async Task<HttpResponseMessage> Transcribe(string model)
        {
            var form = new MultipartFormDataContent { { new ByteArrayContent([0, 255, 13, 10, 7]), "file", "a.wav" }, { new StringContent(model), "model" } };

            return await _client.PostAsync($"http://127.0.0.1:{_port}/openai/v1/audio/transcriptions", form);
        }

        (await (await Transcribe("speech-transcribe")).Content.ReadAsStringAsync()).Should().Be("""{"text":"hej"}""");
        var (url, type, body) = _gateway.Seen.Should().ContainSingle().Subject;
        url.Should().Be("https://gateway.test/line/openai/v1/audio/transcriptions");
        MediaTypeHeaderValue.Parse(type!).MediaType.Should().Be("multipart/form-data");
        body.AsSpan().IndexOf(new byte[] { 0, 255, 13, 10, 7 }).Should().BePositive();

        (await Transcribe("not-mine")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _gateway.Seen.Should().HaveCount(1);
    }
}
