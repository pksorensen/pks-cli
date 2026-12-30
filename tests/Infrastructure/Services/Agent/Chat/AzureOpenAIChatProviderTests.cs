using System.Text.Json;
using Azure;
using FluentAssertions;
using OpenAI.Chat;
using PKS.Infrastructure.Services.Agent.Chat;
using Xunit;
using NeutralChat = PKS.Infrastructure.Services.Agent.Chat;

namespace PKS.CLI.Tests.Infrastructure.Services.Agent.Chat;

public class AzureOpenAIChatProviderTests
{
    private static JsonElement ParseJson(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConvertMessages_SystemPromptOnly_PrependsSystemMessage()
    {
        var result = AzureOpenAIChatProvider.ConvertMessages(
            Array.Empty<NeutralChat.ChatMessage>(),
            "you are helpful");

        result.Should().HaveCount(1);
        result[0].Should().BeOfType<SystemChatMessage>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConvertMessages_UserText_BecomesUserChatMessage()
    {
        var messages = new NeutralChat.ChatMessage[]
        {
            new(ChatRole.User, new ChatContentBlock[] { new TextBlock("hello") }),
        };

        var result = AzureOpenAIChatProvider.ConvertMessages(messages, string.Empty);

        result.Should().HaveCount(1);
        var user = result[0].Should().BeOfType<UserChatMessage>().Subject;
        user.Content.Should().ContainSingle();
        user.Content[0].Text.Should().Be("hello");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConvertMessages_AssistantWithToolUse_EmitsAssistantWithToolCall()
    {
        var args = ParseJson("""{"path":"foo.txt"}""");
        var messages = new NeutralChat.ChatMessage[]
        {
            new(ChatRole.Assistant, new ChatContentBlock[]
            {
                new TextBlock("ok"),
                new ToolUseBlock("call_1", "read", args),
            }),
        };

        var result = AzureOpenAIChatProvider.ConvertMessages(messages, string.Empty);

        result.Should().HaveCount(1);
        var asst = result[0].Should().BeOfType<AssistantChatMessage>().Subject;
        asst.ToolCalls.Should().HaveCount(1);
        asst.ToolCalls[0].FunctionName.Should().Be("read");
        asst.ToolCalls[0].FunctionArguments.ToString().Should().Contain("\"path\":\"foo.txt\"");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConvertMessages_ToolResults_EmitOneToolChatMessagePerResult()
    {
        var messages = new NeutralChat.ChatMessage[]
        {
            new(ChatRole.Tool, new ChatContentBlock[]
            {
                new ToolResultBlock("call_1", "contents", false),
                new ToolResultBlock("call_2", "more", false),
            }),
        };

        var result = AzureOpenAIChatProvider.ConvertMessages(messages, string.Empty);

        result.Should().HaveCount(2);
        result[0].Should().BeOfType<ToolChatMessage>();
        result[1].Should().BeOfType<ToolChatMessage>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ConvertTools_PassesSchemaThrough()
    {
        var schemaJson = """{"type":"object","properties":{"path":{"type":"string"}}}""";
        var schema = ParseJson(schemaJson);
        var tools = new[]
        {
            new ChatToolDefinition("read", "Read a file", schema),
        };

        var result = AzureOpenAIChatProvider.ConvertTools(tools);

        result.Should().HaveCount(1);
        result[0].FunctionName.Should().Be("read");
        result[0].FunctionParameters.ToString().Should().Be(schema.GetRawText());
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void Constructor_StoresProviderId()
    {
        var provider = new AzureOpenAIChatProvider(new Uri("https://x.invalid"), new AzureKeyCredential("k"), new HttpClient());
        provider.ProviderId.Should().Be("azure-openai");
    }

    /// <summary>A deployment that refuses tools in Chat Completions and takes them in Responses.</summary>
    private sealed class ReasoningDeployment(string refusal, string? responses = null) : HttpMessageHandler
    {
        public List<(string Path, JsonElement Body, string? Key)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = ParseJson(await request.Content!.ReadAsStringAsync(ct));
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((path, body, request.Headers.TryGetValues("api-key", out var key) ? key.Single() : null));

            if (path == "/openai/v1/responses") return Answer(responses ?? ToolCallStream, "text/event-stream");
            if (body.TryGetProperty("tools", out _)) return Answer(refusal, "application/json", System.Net.HttpStatusCode.BadRequest);
            return Answer("""
                data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"hej"},"finish_reason":"stop"}]}

                data: [DONE]


                """, "text/event-stream");
        }

        private static HttpResponseMessage Answer(string text, string type, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(text, null, type) };
    }

    private const string ToolsRefused =
        """{"error":{"message":"Function tools with reasoning_effort are not supported for m in /v1/chat/completions. To use function tools, use /v1/responses or set reasoning_effort to 'none'.","type":"invalid_request_error","param":"reasoning_effort","code":null}}""";

    private const string ToolCallStream = """
        event: response.output_item.added
        data: {"type":"response.output_item.added","output_index":0,"item":{"id":"rs_1","type":"reasoning"}}

        data: {"type":"response.output_text.delta","item_id":"msg_1","delta":"Jeg ser efter."}

        data: {"type":"response.output_item.added","output_index":2,"item":{"id":"fc_1","type":"function_call","call_id":"call_1","name":"list","arguments":""}}

        data: {"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"{\"q\":"}

        data: {"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"1}"}

        data: {"type":"response.completed","response":{"usage":{"input_tokens":7,"output_tokens":3}}}


        """;

    private static async Task<List<ChatStreamEvent>> AskAsync(ReasoningDeployment deployment, string host, bool tools)
    {
        var provider = new AzureOpenAIChatProvider(new Uri($"https://{host}.test"), new AzureKeyCredential("k"), new HttpClient(deployment));
        var request = new ChatRequest(
            [
                NeutralChat.ChatMessage.User("hi"),
                new(ChatRole.Assistant, [new TextBlock("one moment"), new ToolUseBlock("call_0", "list", ParseJson("""{"q":0}"""))]),
                new(ChatRole.Tool, [new ToolResultBlock("call_0", "nothing", false)]),
            ],
            "be brief",
            tools ? [new ChatToolDefinition("list", "lists", ParseJson("""{"type":"object","properties":{}}"""))] : [], 100);
        var events = new List<ChatStreamEvent>();
        await foreach (var e in provider.StreamAsync(request, "m", CancellationToken.None)) events.Add(e);
        return events;
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task RefusedTools_GoOverTheResponsesApi_AndThatIsRemembered()
    {
        var deployment = new ReasoningDeployment(ToolsRefused);

        var events = await AskAsync(deployment, "refuses", tools: true);

        events.Should().Equal(
            new TextDeltaEvent("Jeg ser efter."),
            new ToolUseStartEvent("call_1", "list"),
            new ToolUseDeltaEvent("call_1", "{\"q\":"),
            new ToolUseDeltaEvent("call_1", "1}"),
            new MessageStopEvent(NeutralChat.ChatFinishReason.ToolCalls, new ChatUsage(7, 3)));
        deployment.Requests.Should().HaveCount(2);
        deployment.Requests[1].Path.Should().Be("/openai/v1/responses");
        deployment.Requests[1].Key.Should().Be("k");

        await AskAsync(deployment, "refuses", tools: true);
        deployment.Requests.Should().HaveCount(3, "the second turn knows the answer already");
        deployment.Requests[2].Path.Should().Be("/openai/v1/responses");

        (await AskAsync(deployment, "refuses", tools: false)).First().Should().Be(new TextDeltaEvent("hej"));
        deployment.Requests[3].Path.Should().EndWith("/chat/completions", "a request without tools works where it always did");
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task TheWholeConversationIsSent_AndNothingIsStoredUpstream()
    {
        var deployment = new ReasoningDeployment(ToolsRefused);
        await AskAsync(deployment, "history", tools: true);

        var body = deployment.Requests[1].Body;
        body.GetProperty("store").GetBoolean().Should().BeFalse();
        body.GetProperty("instructions").GetString().Should().Be("be brief");
        body.GetProperty("max_output_tokens").GetInt32().Should().Be(100);
        body.GetProperty("tools")[0].GetProperty("strict").GetBoolean().Should().BeFalse();
        body.GetProperty("input").GetRawText().Should().Be(
            """[{"role":"user","content":"hi"},{"role":"assistant","content":"one moment"},{"type":"function_call","call_id":"call_0","name":"list","arguments":"{\u0022q\u0022:0}"},{"type":"function_call_output","call_id":"call_0","output":"nothing"}]""");
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task AnotherRefusal_IsPassedOn_WithoutASecondTry()
    {
        var deployment = new ReasoningDeployment("""{"error":{"message":"content filter","type":"invalid_request_error","param":null,"code":null}}""");

        var ask = () => AskAsync(deployment, "other", tools: true);

        await ask.Should().ThrowAsync<System.ClientModel.ClientResultException>();
        deployment.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"type":"response.failed","response":{"error":{"code":"server_error","message":"out of capacity"}}}""", "out of capacity")]
    [InlineData("""{"type":"error","message":"too many requests"}""", "too many requests")]
    [InlineData("""{"type":"response.created"}""", "The model's answer stopped before it was finished.")]
    [Trait("Category", "Core")]
    public async Task AnAnswerThatBreaksOff_IsAnError_NotAnEmptyAnswer(string line, string expected)
    {
        var deployment = new ReasoningDeployment(ToolsRefused, $"data: {line}\n\n");

        var ask = () => AskAsync(deployment, "breaks" + expected.Length, tools: true);

        (await ask.Should().ThrowAsync<HttpRequestException>()).WithMessage(expected);
    }
}
