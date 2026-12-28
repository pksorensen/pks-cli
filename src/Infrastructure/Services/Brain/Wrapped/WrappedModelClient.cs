using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Brain.Wrapped;

/// The three model calls Wrapped makes. An interface so the pipeline can be
/// exercised without Foundry.
public interface IWrappedModelClient
{
    /// Checks that a Foundry session exists; returns a human-readable reason when not.
    Task<string?> CheckReadyAsync(CancellationToken ct = default);

    Task<WrappedCompletion> CompleteAsync(string prompt, int maxTokens, CancellationToken ct = default);

    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default);

    /// A 4:3 JPEG. Foundry's gpt-image-2 offers png, jpeg, gif and svg — not WebP —
    /// so the pipeline converts it (<see cref="WrappedWebpConverter"/>).
    Task<byte[]> ImageAsync(string prompt, CancellationToken ct = default);
}

public sealed record WrappedCompletion(string Text, int InputTokens, int OutputTokens);

/// Foundry-backed client: Claude Haiku through `/anthropic/v1/messages`,
/// text-embedding-3-large and gpt-image-2 through the OpenAI surface, all on the
/// resource `pks foundry init` selected, with the bearer token `pks foundry token`
/// hands out (the cognitive-services scope).
public sealed class FoundryWrappedModelClient(
    HttpClient http,
    IAzureFoundryAuthService auth,
    AzureFoundryAuthConfig config) : IWrappedModelClient
{
    public const string SummaryModel = "claude-haiku-4-5";
    public const string EmbeddingModel = "text-embedding-3-large";
    public const string ImageModel = "gpt-image-2";
    public const string ImageSize = "1024x768";

    private string? _resource;
    private string? _token;
    private DateTimeOffset _tokenAt;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    public async Task<string?> CheckReadyAsync(CancellationToken ct = default)
    {
        if (!await auth.IsAuthenticatedAsync())
            return "Not signed in to Azure AI Foundry. Run `pks foundry init` first.";
        var creds = await auth.GetStoredCredentialsAsync();
        if (string.IsNullOrWhiteSpace(creds?.SelectedResourceName))
            return "No Foundry resource is selected. Run `pks foundry select`.";
        _resource = creds.SelectedResourceName;
        return await TokenAsync(false, ct) is null ? "Could not get a Foundry access token. Try `pks foundry init --force`." : null;
    }

    private string Host => $"https://{_resource ?? throw new InvalidOperationException("CheckReadyAsync first")}.services.ai.azure.com";

    private async Task<string?> TokenAsync(bool force, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (force || _token is null || DateTimeOffset.UtcNow - _tokenAt > TimeSpan.FromMinutes(30))
            {
                _token = await auth.GetAccessTokenAsync(config.CognitiveScope, ct);
                _tokenAt = DateTimeOffset.UtcNow;
            }

            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<WrappedCompletion> CompleteAsync(string prompt, int maxTokens, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["model"] = SummaryModel,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
        }.ToJsonString();
        var json = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{Host}/anthropic/v1/messages")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            return req;
        }, ct);
        using var doc = JsonDocument.Parse(json);
        var text = new StringBuilder();
        foreach (var c in doc.RootElement.GetProperty("content").EnumerateArray())
            if (c.TryGetProperty("type", out var t) && t.GetString() == "text")
                text.Append(c.GetProperty("text").GetString());
        var usage = doc.RootElement.TryGetProperty("usage", out var u) ? u : default;
        return new WrappedCompletion(text.ToString(),
            usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("input_tokens", out var i) ? i.GetInt32() : 0,
            usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("output_tokens", out var o) ? o.GetInt32() : 0);
    }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new { model = EmbeddingModel, input = texts });
        var json = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{Host}/openai/v1/embeddings")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data").EnumerateArray()
            .OrderBy(d => d.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0)
            .Select(d => d.GetProperty("embedding").EnumerateArray().Select(x => x.GetSingle()).ToArray())
            .ToList();
        if (data.Count != texts.Count) throw new InvalidOperationException($"Embeddings: asked for {texts.Count}, got {data.Count}");
        return data;
    }

    public async Task<byte[]> ImageAsync(string prompt, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["prompt"] = prompt,
            ["size"] = ImageSize,
            ["n"] = 1,
            ["quality"] = "low",
            ["output_format"] = "jpeg",
            ["output_compression"] = 90,
        });
        var json = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post,
            $"{Host}/openai/deployments/{ImageModel}/images/generations?api-version=2025-04-01-preview")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct, attempts: 4);
        using var doc = JsonDocument.Parse(json);
        var first = doc.RootElement.GetProperty("data")[0];
        var bytes = first.TryGetProperty("b64_json", out var b64)
            ? Convert.FromBase64String(b64.GetString() ?? "")
            : await http.GetByteArrayAsync(first.GetProperty("url").GetString(), ct);
        if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8)
            throw new InvalidOperationException("The image service did not return a JPEG.");
        return bytes;
    }

    /// Retries the transient failures (429, 5xx, 529, timeouts) with a growing
    /// pause, and renews the token once on a 401.
    private async Task<string> SendAsync(Func<HttpRequestMessage> make, CancellationToken ct, int attempts = 6)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            using var req = make();
            var token = await TokenAsync(attempt > 0 && attempt % 3 == 0, ct);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try
            {
                using var resp = await http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return text;
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    await TokenAsync(true, ct);
                    last = new HttpRequestException($"401 from Foundry");
                    continue;
                }

                var code = (int)resp.StatusCode;
                if (code is not (429 or 500 or 502 or 503 or 504 or 529))
                    throw new InvalidOperationException($"Foundry {code}: {Trim(text)}");
                last = new HttpRequestException($"Foundry {code}: {Trim(text)}", null, resp.StatusCode);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            {
                last = ex;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
            }
        }

        throw last ?? new HttpRequestException("Foundry call failed");
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;
}
