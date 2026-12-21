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

/// <summary>The real server on a free port, with a gateway that is played by a handler.</summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class LocalAippServerTests : IAsyncLifetime
{
    private const string Chat = """{"model":"default","messages":[{"role":"user","content":"Answer with SMOKE_OK"}],"stream":false}""";
    private const string ChatAnswer = """{"choices":[{"message":{"role":"assistant","content":"SMOKE_OK"}}]}""";

    private readonly Gateway _gateway = new();
    private readonly Platform _platform = new();
    private readonly List<LocalAippCall> _calls = [];
    private readonly string _app = Path.Combine(Path.GetTempPath(), $"pks-aipp-{Guid.NewGuid():N}.html");
    private readonly HttpClient _client = new();
    private readonly LocalAippServer _server;
    private readonly int _port;

    public LocalAippServerTests()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        File.WriteAllText(_app, "<h1>one</h1>");
        _server = new LocalAippServer(_platform, _platform.Projects[0], new LocalAippOptions(_port, _app, c => { lock (_calls) _calls.Add(c); }, "my-app"), _gateway);
    }

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _client.Dispose();
        File.Delete(_app);
    }

    private sealed class Platform : IAippUpstream
    {
        public int Keys { get; private set; }
        public string Origin => "https://platform.test";
        public IReadOnlyList<AippProject> Projects { get; } =
            [new("alpha", "Alpha A/S", null, "https://gateway.test/line/openai/v1", "Ocp-Apim-Subscription-Key", ["gpt-a", "gpt-b"], "gpt-b")];

        public Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default) => Task.FromResult(SecretValue.From($"key-{++Keys}"));
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public List<(string Url, Dictionary<string, string> Headers, string Body)> Seen { get; } = [];
        public Func<string?, HttpResponseMessage> Answer { get; set; } = _ => AspTestPlatform.Json(ChatAnswer);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Seen.Add((request.RequestUri!.AbsoluteUri, headers, await request.Content!.ReadAsStringAsync(ct)));

            return Answer(headers.GetValueOrDefault("Ocp-Apim-Subscription-Key"));
        }
    }

    private async Task<HttpResponseMessage> Send(string path, string? body = null, Action<HttpRequestMessage>? change = null)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{_port}{path}");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        change?.Invoke(request);

        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [Theory]
    [InlineData("/openai/v1/chat/completions")]
    [InlineData("/v1/chat/completions")]
    public async Task ACallWithoutAKey_IsAnsweredByTheDefaultModel(string path)
    {
        var response = await Send(path, Chat);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response))["choices"]![0]!["message"]!["content"]!.GetValue<string>().Should().Be("SMOKE_OK");
        var (url, headers, body) = _gateway.Seen.Should().ContainSingle().Subject;
        url.Should().Be("https://gateway.test/line/openai/v1/chat/completions");
        headers["Ocp-Apim-Subscription-Key"].Should().Be("key-1");
        JsonNode.Parse(body)!["model"]!.GetValue<string>().Should().Be("gpt-b");
    }

    [Fact]
    public async Task TheNameTheAppChoseItself_MeansTheDefaultModel()
    {
        await Send("/v1/chat/completions", Chat.Replace("\"default\"", "\"my-app\""));

        JsonNode.Parse(_gateway.Seen.Single().Body)!["model"]!.GetValue<string>().Should().Be("gpt-b");
    }

    [Fact]
    public async Task ANamedModel_AndTheBody_GoOnUntouched()
    {
        const string body = """{ "model": "gpt-a",  "input": "blåbær" }""";

        await Send("/openai/v1/responses", body);

        _gateway.Seen.Single().Url.Should().EndWith("/openai/v1/responses");
        _gateway.Seen.Single().Body.Should().Be(body);
    }

    [Fact]
    public async Task NoHeaderOfTheCaller_ReachesTheGateway()
    {
        await Send("/openai/v1/chat/completions", Chat, r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "caller");
            r.Headers.Add("Ocp-Apim-Subscription-Key", "caller");
            r.Headers.Add("Cookie", "a=caller");
            r.Headers.Add("X-Anything", "caller");
        });

        _gateway.Seen.Single().Headers.Values.Should().NotContain(v => v.Contains("caller"));
    }

    [Theory]
    [InlineData("https://evil.test")]
    [InlineData("null")]
    [InlineData("http://127.0.0.1:1")]
    public async Task AnotherOrigin_IsRefused_AndGetsNoCorsHeader(string origin)
    {
        var response = await Send("/openai/v1/chat/completions", Chat, r => r.Headers.TryAddWithoutValidation("Origin", origin));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.Should().NotContain(h => h.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
        _gateway.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task ItsOwnOrigin_IsLetIn()
        => (await Send("/openai/v1/chat/completions", Chat, r => r.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{_port}")))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    [Theory]
    [InlineData("/")]
    [InlineData("/openai/v1/models")]
    public async Task AnotherHostName_IsRefused(string path)
        => (await Send(path, change: r => r.Headers.Host = $"rebound.test:{_port}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

    [Fact]
    public async Task ARotatedKey_IsFetchedAgain_Once()
    {
        _gateway.Answer = key => key == "key-1" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : AspTestPlatform.Json(ChatAnswer);
        (await Send("/v1/chat/completions", Chat)).StatusCode.Should().Be(HttpStatusCode.OK);
        _platform.Keys.Should().Be(2);

        _gateway.Seen.Clear();
        _gateway.Answer = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        (await Send("/v1/chat/completions", Chat)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _gateway.Seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task ARedirect_IsNotFollowed()
    {
        _gateway.Answer = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.test/") } };

        var response = await Send("/v1/chat/completions", Chat);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        response.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task AnErrorOfTheGateway_IsPassedOnAsItIs()
    {
        _gateway.Answer = _ =>
        {
            var busy = AspTestPlatform.Json("""{"error":{"message":"slow down"}}""", HttpStatusCode.TooManyRequests);
            busy.Headers.Add("Retry-After", "7");

            return busy;
        };

        var response = await Send("/v1/chat/completions", Chat);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.GetValues("Retry-After").Should().Equal("7");
        (await Json(response))["error"]!["message"]!.GetValue<string>().Should().Be("slow down");
    }

    [Fact]
    public async Task AStreamedAnswer_ArrivesWhileItIsWritten()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        _gateway.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new("text/event-stream") } },
        };
        await pipe.Writer.WriteAsync("data: one\n\n"u8.ToArray());

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await Send("/v1/chat/completions", Chat).WaitAsync(limit.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(limit.Token));

        (await reader.ReadLineAsync(limit.Token)).Should().Be("data: one", "the answer is not finished yet");
        await pipe.Writer.WriteAsync("data: [DONE]\n\n"u8.ToArray());
        await pipe.Writer.CompleteAsync();
        (await reader.ReadToEndAsync(limit.Token)).Should().Contain("[DONE]");
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("[1]")]
    public async Task ABodyThatIsNoRequest_StopsHere(string body)
    {
        (await Send("/v1/chat/completions", body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _gateway.Seen.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/v1/files")]
    [InlineData("/v1/chat/completions/../../../admin")]
    [InlineData("/anything")]
    public async Task OnlyTheModelCalls_AreRelayed(string path)
    {
        (await Send(path, Chat)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _gateway.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_SaysWhereTheModelsAre_AndThatThereIsNoSignIn()
    {
        var document = await Json(await Send("/.well-known/ai-platform"));

        document["contract"]!.GetValue<string>().Should().Be("ai-platform/1");
        document["conformance"]!.GetValue<string>().Should().Be("inference");
        document["auth"].Should().BeNull();
        document["controlPlane"].Should().BeNull();
        document["inference"]!["openai"]!["baseUrl"]!.GetValue<string>().Should().Be($"http://127.0.0.1:{_port}/openai/v1");
    }

    [Fact]
    public async Task TheModels_AreThoseOfTheProject()
        => (await Json(await Send("/v1/models")))["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>())
            .Should().Equal("default", "my-app", "gpt-a", "gpt-b");

    [Fact]
    public async Task TheApp_IsReadAgainOnEachLoad_AndMayOnlyTalkToThisService()
    {
        (await (await Send("/")).Content.ReadAsStringAsync()).Should().Be("<h1>one</h1>");
        File.WriteAllText(_app, "<h1>two</h1>");

        var response = await Send("/");

        (await response.Content.ReadAsStringAsync()).Should().Be("<h1>two</h1>");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("connect-src 'self'").And.Contain("frame-ancestors 'none'");
    }

    [Fact]
    public async Task TheLog_NamesTheModelAndNotTheContent()
    {
        await Send("/v1/chat/completions", Chat);
        for (var i = 0; i < 100 && _calls.Count == 0; i++) await Task.Delay(20);

        var call = _calls.Should().ContainSingle().Subject;
        call.Should().BeEquivalentTo(new { Path = "chat/completions", Model = "gpt-b", Status = 200 });
        call.ToString().Should().NotContain("SMOKE_OK");
    }
}
