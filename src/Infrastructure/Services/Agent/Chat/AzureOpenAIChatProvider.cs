using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Azure;
using Azure.AI.OpenAI;
using Azure.AI.OpenAI.Chat;
using OpenAI.Chat;
using NeutralChat = PKS.Infrastructure.Services.Agent.Chat;

namespace PKS.Infrastructure.Services.Agent.Chat;

public sealed class AzureOpenAIChatProvider : IChatProvider
{
    private const string CognitiveScope = "https://cognitiveservices.azure.com/.default";

    // Deployments that have refused tools in Chat Completions. Static: a provider lives for one request.
    private static readonly ConcurrentDictionary<string, bool> ToolsNeedResponses = new(StringComparer.OrdinalIgnoreCase);

    private readonly AzureOpenAIClient _client;
    private readonly Uri _endpoint;
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, ValueTask<(string Name, string Value)>> _authHeader;

    public AzureOpenAIChatProvider(Uri endpoint, AzureKeyCredential credential, HttpClient http)
    {
        _endpoint = endpoint;
        _http = http;
        _client = new AzureOpenAIClient(endpoint, credential, Options(http));
        _authHeader = _ => new(("api-key", credential.Key));
    }

    public AzureOpenAIChatProvider(Uri endpoint, global::Azure.Core.TokenCredential credential, HttpClient http)
    {
        _endpoint = endpoint;
        _http = http;
        _client = new AzureOpenAIClient(endpoint, credential, Options(http));
        _authHeader = async ct =>
            ("Authorization", "Bearer " + (await credential.GetTokenAsync(new([CognitiveScope]), ct).ConfigureAwait(false)).Token);
    }

    private static AzureOpenAIClientOptions Options(HttpClient http) => new() { Transport = new HttpClientPipelineTransport(http) };

    public string ProviderId => "azure-openai";

    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        ChatRequest request,
        string modelId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var deployment = $"{_endpoint}|{modelId}";
        if (request.Tools.Count > 0 && ToolsNeedResponses.ContainsKey(deployment))
        {
            await foreach (var e in StreamResponsesAsync(request, modelId, cancellationToken).ConfigureAwait(false)) yield return e;
            yield break;
        }

        var chatClient = _client.GetChatClient(modelId);

        var messages = ConvertMessages(request.Messages, request.SystemPrompt);
        var tools = ConvertTools(request.Tools);

        var options = new ChatCompletionOptions
        {
            MaxOutputTokenCount = request.MaxOutputTokens,
        };
        foreach (var tool in tools)
        {
            options.Tools.Add(tool);
        }

#pragma warning disable AOAI001
        options.SetNewMaxCompletionTokensPropertyEnabled(true);
#pragma warning restore AOAI001

        var pending = new Dictionary<int, (string Id, string Name, StringBuilder ArgsJson)>();

        // The newest GPT models refuse tools here as long as they reason ("Function tools with
        // reasoning_effort are not supported"), and some of them cannot stop reasoning. The refusal
        // comes before the first token, so the turn goes over the Responses API instead.
        await using var updates = chatClient.CompleteChatStreamingAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        var more = false;
        var refused = false;
        try
        {
            more = await updates.MoveNextAsync().ConfigureAwait(false);
        }
        catch (ClientResultException ex) when (request.Tools.Count > 0 && RefusesToolsWithReasoning(ex))
        {
            refused = true;
        }

        if (refused)
        {
            ToolsNeedResponses[deployment] = true;
            await foreach (var e in StreamResponsesAsync(request, modelId, cancellationToken).ConfigureAwait(false)) yield return e;
            yield break;
        }

        for (; more; more = await updates.MoveNextAsync().ConfigureAwait(false))
        {
            var update = updates.Current;
            if (update.ContentUpdate != null)
            {
                foreach (var part in update.ContentUpdate)
                {
                    var text = part.Text;
                    if (!string.IsNullOrEmpty(text))
                    {
                        yield return new TextDeltaEvent(text);
                    }
                }
            }

            if (update.ToolCallUpdates != null)
            {
                foreach (var toolUpdate in update.ToolCallUpdates)
                {
                    var idx = toolUpdate.Index;
                    if (!pending.TryGetValue(idx, out var entry))
                    {
                        entry = (toolUpdate.ToolCallId ?? string.Empty, toolUpdate.FunctionName ?? string.Empty, new StringBuilder());
                        pending[idx] = entry;
                        if (!string.IsNullOrEmpty(toolUpdate.ToolCallId))
                        {
                            yield return new ToolUseStartEvent(toolUpdate.ToolCallId!, toolUpdate.FunctionName ?? string.Empty);
                        }
                    }
                    else if (string.IsNullOrEmpty(entry.Id) && !string.IsNullOrEmpty(toolUpdate.ToolCallId))
                    {
                        entry = (toolUpdate.ToolCallId!, toolUpdate.FunctionName ?? entry.Name, entry.ArgsJson);
                        pending[idx] = entry;
                        yield return new ToolUseStartEvent(entry.Id, entry.Name);
                    }

                    if (toolUpdate.FunctionArgumentsUpdate != null
                        && toolUpdate.FunctionArgumentsUpdate.ToMemory().Length > 0)
                    {
                        var delta = toolUpdate.FunctionArgumentsUpdate.ToString();
                        if (!string.IsNullOrEmpty(delta))
                        {
                            entry.ArgsJson.Append(delta);
                            pending[idx] = entry;
                            if (!string.IsNullOrEmpty(entry.Id))
                            {
                                yield return new ToolUseDeltaEvent(entry.Id, delta);
                            }
                        }
                    }
                }
            }

            if (update.FinishReason.HasValue)
            {
                var reason = MapFinishReason(update.FinishReason.Value);
                ChatUsage? usage = null;
                if (update.Usage != null)
                {
                    usage = new ChatUsage(update.Usage.InputTokenCount, update.Usage.OutputTokenCount);
                }
                yield return new MessageStopEvent(reason, usage);
            }
        }
    }

    private async IAsyncEnumerable<ChatStreamEvent> StreamResponsesAsync(
        ChatRequest request, string modelId, [EnumeratorCancellation] CancellationToken ct)
    {
        var auth = await _authHeader(ct).ConfigureAwait(false);
        await foreach (var e in FoundryResponsesChat.StreamAsync(_http, _endpoint, auth, request, modelId, ct).ConfigureAwait(false))
            yield return e;
    }

    private static bool RefusesToolsWithReasoning(ClientResultException ex) =>
        ex.Status == 400
        && (ex.GetRawResponse()?.Content.ToString() ?? ex.Message).Contains("reasoning_effort", StringComparison.Ordinal);

    private static NeutralChat.ChatFinishReason MapFinishReason(OpenAI.Chat.ChatFinishReason reason) => reason switch
    {
        OpenAI.Chat.ChatFinishReason.Stop => NeutralChat.ChatFinishReason.Stop,
        OpenAI.Chat.ChatFinishReason.ToolCalls => NeutralChat.ChatFinishReason.ToolCalls,
        OpenAI.Chat.ChatFinishReason.Length => NeutralChat.ChatFinishReason.MaxTokens,
        OpenAI.Chat.ChatFinishReason.ContentFilter => NeutralChat.ChatFinishReason.ContentFilter,
        _ => NeutralChat.ChatFinishReason.Stop,
    };

    internal static List<OpenAI.Chat.ChatMessage> ConvertMessages(
        IReadOnlyList<NeutralChat.ChatMessage> messages,
        string systemPrompt)
    {
        var result = new List<OpenAI.Chat.ChatMessage>();

        if (!string.IsNullOrEmpty(systemPrompt))
        {
            result.Add(new SystemChatMessage(systemPrompt));
        }

        foreach (var msg in messages)
        {
            switch (msg.Role)
            {
                case ChatRole.System:
                    {
                        var text = string.Concat(msg.Content.OfType<TextBlock>().Select(t => t.Text));
                        result.Add(new SystemChatMessage(text));
                        break;
                    }
                case ChatRole.User:
                    {
                        var text = string.Concat(msg.Content.OfType<TextBlock>().Select(t => t.Text));
                        result.Add(new UserChatMessage(text));
                        break;
                    }
                case ChatRole.Assistant:
                    {
                        var text = string.Concat(msg.Content.OfType<TextBlock>().Select(t => t.Text));
                        var toolUses = msg.Content.OfType<ToolUseBlock>().ToList();
                        var toolCalls = toolUses.Select(tu =>
                            ChatToolCall.CreateFunctionToolCall(
                                tu.Id,
                                tu.Name,
                                BinaryData.FromString(tu.Arguments.GetRawText()))).ToList();

                        AssistantChatMessage assistant;
                        if (toolCalls.Count > 0)
                        {
                            assistant = new AssistantChatMessage(toolCalls);
                            if (!string.IsNullOrEmpty(text))
                            {
                                assistant.Content.Add(ChatMessageContentPart.CreateTextPart(text));
                            }
                        }
                        else
                        {
                            assistant = new AssistantChatMessage(text);
                        }
                        result.Add(assistant);
                        break;
                    }
                case ChatRole.Tool:
                    {
                        foreach (var trb in msg.Content.OfType<ToolResultBlock>())
                        {
                            result.Add(new ToolChatMessage(trb.ToolUseId, trb.Content));
                        }
                        break;
                    }
            }
        }

        return result;
    }

    internal static List<ChatTool> ConvertTools(IReadOnlyList<ChatToolDefinition> tools)
    {
        var result = new List<ChatTool>(tools.Count);
        foreach (var t in tools)
        {
            result.Add(ChatTool.CreateFunctionTool(
                t.Name,
                t.Description,
                BinaryData.FromString(t.InputSchema.GetRawText())));
        }
        return result;
    }
}
