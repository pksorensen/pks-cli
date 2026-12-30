using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Agent.Foundry;

namespace PKS.Infrastructure.Services.Agent.Chat;

/// <summary>
/// One chat turn over the Responses API (<c>/openai/v1/responses</c>), the only address where the newest
/// GPT models take tools while they reason. Nothing is stored upstream: every turn sends its history.
/// </summary>
internal static class FoundryResponsesChat
{
    public static async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        HttpClient http,
        Uri endpoint,
        (string Name, string Value) authHeader,
        ChatRequest request,
        string modelId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, FoundryResponsesEndpoint.BuildResponsesUrl(endpoint.AbsoluteUri))
        {
            Content = new StringContent(BuildBody(request, modelId).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.TryAddWithoutValidation(authHeader.Name, authHeader.Value);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {ErrorText(error)}", null, response.StatusCode);
        }

        // Deltas name the output item; the tool result that comes back names the call.
        var callOfItem = new Dictionary<string, string>();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line["data:".Length..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;

            using var doc = JsonDocument.Parse(data);
            var e = doc.RootElement;
            switch (Text(e, "type"))
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    yield return new TextDeltaEvent(Text(e, "delta"));
                    break;
                case "response.output_item.added" when e.GetProperty("item") is var item && Text(item, "type") == "function_call":
                    var callId = Text(item, "call_id");
                    callOfItem[Text(item, "id")] = callId;
                    yield return new ToolUseStartEvent(callId, Text(item, "name"));
                    break;
                case "response.function_call_arguments.delta" when callOfItem.TryGetValue(Text(e, "item_id"), out var call):
                    yield return new ToolUseDeltaEvent(call, Text(e, "delta"));
                    break;
                case "response.completed":
                    yield return new MessageStopEvent(callOfItem.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop, Usage(e));
                    yield break;
                case "response.incomplete":
                    yield return new MessageStopEvent(
                        data.Contains("\"content_filter\"", StringComparison.Ordinal) ? ChatFinishReason.ContentFilter : ChatFinishReason.MaxTokens, Usage(e));
                    yield break;
                case "response.failed":
                    throw new HttpRequestException(ErrorText(e.GetProperty("response").GetRawText()));
                case "error":
                    throw new HttpRequestException(ErrorText(data));
            }
        }

        throw new HttpRequestException("The model's answer stopped before it was finished.");
    }

    internal static JsonObject BuildBody(ChatRequest request, string modelId)
    {
        var input = new JsonArray();
        foreach (var message in request.Messages)
        {
            var text = string.Concat(message.Content.OfType<TextBlock>().Select(t => t.Text));
            if (text.Length > 0 && message.Role != ChatRole.Tool)
                input.Add(new JsonObject { ["role"] = message.Role.ToString().ToLowerInvariant(), ["content"] = text });
            foreach (var call in message.Content.OfType<ToolUseBlock>())
                input.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments.GetRawText(),
                });
            foreach (var result in message.Content.OfType<ToolResultBlock>())
                input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = result.ToolUseId, ["output"] = result.Content });
        }

        var tools = new JsonArray();
        foreach (var tool in request.Tools)
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = JsonNode.Parse(tool.InputSchema.GetRawText()),
                // The default here is strict, which would make every optional argument required.
                ["strict"] = false,
            });

        var body = new JsonObject
        {
            ["model"] = modelId,
            ["store"] = false,
            ["stream"] = true,
            ["max_output_tokens"] = request.MaxOutputTokens,
            ["input"] = input,
        };
        if (tools.Count > 0) body["tools"] = tools;
        if (!string.IsNullOrEmpty(request.SystemPrompt)) body["instructions"] = request.SystemPrompt;
        return body;
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static ChatUsage? Usage(JsonElement e) =>
        e.GetProperty("response").TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
            ? new ChatUsage(usage.GetProperty("input_tokens").GetInt32(), usage.GetProperty("output_tokens").GetInt32())
            : null;

    private static string ErrorText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var error = doc.RootElement.TryGetProperty("error", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : doc.RootElement;
            if (Text(error, "message") is { Length: > 0 } message) return message;
        }
        catch (JsonException) { /* not JSON: shown as it came */ }
        return json.Length > 500 ? json[..500] : json;
    }
}
