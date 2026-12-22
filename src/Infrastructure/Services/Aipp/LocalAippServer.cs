using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Aipp;

/// <param name="AppPath">One HTML file, served at <c>/</c>. Read again on each load, so an edit shows after a refresh.</param>
/// <param name="Alias">One more model name that means the default, for an app that was written with a name of its own.</param>
/// <param name="Tools">An MCP server on this machine that the app may use at <c>/mcp</c>.</param>
/// <param name="OnCall">Told about each model call: path, model, status and time. Never what was said.</param>
public sealed record LocalAippOptions(int Port, string? AppPath = null, Action<LocalAippCall>? OnCall = null, string? Alias = null, McpRelay? Tools = null);

public sealed record LocalAippCall(string Path, string? Model, int Status, TimeSpan Elapsed);

/// <summary>
/// An AI platform (ai-platform/1, level <c>inference</c>) on this machine that asks for no key, with the
/// person's own project at a real platform behind it.
///
/// <para>
/// No key means that whoever can reach it can use the person's models, so who can reach it is the whole
/// protection. It listens on 127.0.0.1 only. A web page anywhere can still make this browser send a
/// request here, so the <c>Host</c> has to be this address (a foreign name can be made to point at
/// 127.0.0.1), and an <c>Origin</c> has to be this one. A file opened from disk has the origin
/// <c>null</c>, which any page can also get, so the app is served from here instead: <see cref="LocalAippOptions.AppPath"/>.
/// </para>
/// </summary>
public sealed class LocalAippServer : IAsyncDisposable
{
    /// <summary>The model name that means "the project's default", so an app need not know the names.</summary>
    public const string DefaultModel = "default";

    private const long LargestBody = 64L * 1024 * 1024;
    private static readonly string[] Operations = ["chat/completions", "responses"];
    private const string Transcriptions = "audio/transcriptions";
    private static readonly string[] AnswerHeaders = ["Retry-After", "x-request-id", "apim-request-id"];

    private readonly IAippUpstream _upstream;
    private readonly AippProject _project;
    private readonly LocalAippOptions _options;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _keyGate = new(1, 1);
    private SecretValue _key;
    private WebApplication? _app;

    public LocalAippServer(IAippUpstream upstream, AippProject project, LocalAippOptions options, HttpMessageHandler? handler = null)
    {
        (_upstream, _project, _options) = (upstream, project, options);
        // A redirect would carry the key header to wherever it points.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private IEnumerable<string> Standard => _options.Alias is { Length: > 0 } alias && alias != DefaultModel ? [DefaultModel, alias] : [DefaultModel];

    public string Address => $"http://127.0.0.1:{_options.Port}";

    /// <summary>Gets the key first, so that a project without one fails here and not in the app.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        _key = await _upstream.KeyAsync(_project, ct);

        var builder = WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.UseSetting("suppressStatusMessages", "true");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, _options.Port);
            k.Limits.MaxRequestBodySize = LargestBody;
        });
        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync(ct);
    }

    public Task WaitForShutdownAsync(CancellationToken ct = default) => _app!.WaitForShutdownAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _http.Dispose();
    }

    // ---- requests ----

    private async Task HandleAsync(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        if (Refusal(ctx.Request) is { } refusal)
        {
            await ErrorAsync(ctx, 403, "forbidden", refusal);

            return;
        }

        var path = ctx.Request.Path.Value ?? "/";
        var isGet = HttpMethods.IsGet(ctx.Request.Method);
        if (isGet && path == "/") await AppAsync(ctx);
        else if (isGet && path == "/.well-known/ai-platform") await JsonAsync(ctx, Discovery());
        else if (path == "/mcp" && _options.Tools is { } tools) await ToolsAsync(ctx, tools);
        else if (Operation(path) is { } operation)
        {
            if (isGet && operation == "models") await JsonAsync(ctx, Models());
            else if (HttpMethods.IsPost(ctx.Request.Method) && Operations.Contains(operation)) await RelayAsync(ctx, operation);
            else if (HttpMethods.IsPost(ctx.Request.Method) && operation == Transcriptions) await RelayAsync(ctx, operation);
            else await ErrorAsync(ctx, 404, "not_found", $"There is no {ctx.Request.Method} {path} here.");
        }
        else await ErrorAsync(ctx, 404, "not_found", $"There is no {ctx.Request.Method} {path} here.");
    }

    /// <summary>Why this request is not from this machine's own app or tools, or null when it may go on.</summary>
    private string? Refusal(HttpRequest request)
    {
        string[] hosts = [$"127.0.0.1:{_options.Port}", $"localhost:{_options.Port}"];
        if (!hosts.Contains(request.Host.Value, StringComparer.OrdinalIgnoreCase))
            return $"Use {Address}. This service answers to no other name.";

        var origin = request.Headers.Origin.ToString();
        if (origin == "null")
            return $"The app was opened as a file. Start pks aipp with --app and open {Address}/ instead.";
        if (origin.Length > 0 && !hosts.Any(h => string.Equals(origin, $"http://{h}", StringComparison.OrdinalIgnoreCase)))
            return "Only the app served from here may call this service from a browser.";

        return null;
    }

    /// <summary>The path after <c>/openai/v1/</c>, which is where the protocol puts it, or after <c>/v1/</c>.</summary>
    private static string? Operation(string path)
    {
        foreach (var root in new[] { "/openai/v1/", "/v1/" })
            if (path.StartsWith(root, StringComparison.Ordinal)) return path[root.Length..];

        return null;
    }

    private async Task AppAsync(HttpContext ctx)
    {
        if (_options.AppPath is not { } file)
        {
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync($"pks aipp: {_project.DisplayName}\nOpenAI-compatible base: {Address}/openai/v1\nNo app is served. Start with --app <file.html> to open one here.\n");

            return;
        }

        byte[] html;
        try
        {
            html = await File.ReadAllBytesAsync(file, ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ErrorAsync(ctx, 404, "app_not_found", $"I cannot read {Path.GetFileName(file)}.");

            return;
        }

        ctx.Response.ContentType = "text/html; charset=utf-8";
        // Whoever can edit the file decides what it does with the person's models. It may talk to this
        // service and to nothing else, so it cannot send on what it reads.
        ctx.Response.Headers.ContentSecurityPolicy =
            "default-src 'self' data: blob:; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; "
            + "connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        await ctx.Response.Body.WriteAsync(html, ctx.RequestAborted);
    }

    // ---- what is here ----

    private JsonObject Discovery() => new()
    {
        ["contract"] = "ai-platform/1",
        ["conformance"] = "inference",
        ["platform"] = new JsonObject
        {
            ["id"] = Address,
            ["name"] = $"{_project.DisplayName} (local)",
            ["operator"] = _upstream.Origin,
            ["instance"] = "dev",
            ["implementation"] = "pks-cli",
        },
        ["auth"] = null,
        ["controlPlane"] = null,
        ["inference"] = new JsonObject { ["openai"] = new JsonObject { ["baseUrl"] = $"{Address}/openai/v1" } },
        // Empty: no header is asked for. The protocol has no rule for that yet.
        ["credentials"] = new JsonObject { ["keyPrefix"] = null, ["keyHeaders"] = new JsonArray() },
        ["models"] = new JsonObject { ["protocols"] = new JsonArray("openai.chat", "openai.responses") },
    };

    private JsonObject Models()
    {
        string[] names = _project.DefaultModel is null ? [.. _project.Models] : [.. Standard, .. _project.Models];

        return new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray([.. names.Select(n => (JsonNode)new JsonObject
            {
                ["id"] = n, ["object"] = "model", ["created"] = 0, ["owned_by"] = _project.Id,
            })]),
        };
    }

    // ---- the relay ----

    private async Task RelayAsync(HttpContext ctx, string operation)
    {
        var watch = Stopwatch.StartNew();
        string? model = null;
        try
        {
            var (body, name, problem) = operation == Transcriptions ? await ReadAudioAsync(ctx.Request, ctx.RequestAborted) : await ReadBodyAsync(ctx.Request, ctx.RequestAborted);
            model = name;
            if (body is null)
            {
                await ErrorAsync(ctx, 400, "invalid_request", problem!);

                return;
            }

            var key = _key;
            using var first = await SendAsync(operation, body, key, ctx);
            if (first.StatusCode != HttpStatusCode.Unauthorized)
            {
                await AnswerAsync(ctx, first);

                return;
            }

            // A rotated key. Once: a second refusal is the platform's answer.
            using var second = await SendAsync(operation, body, await NewKeyAsync(key, ctx.RequestAborted), ctx);
            await AnswerAsync(ctx, second);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The app stopped listening.
        }
        catch (Exception ex) when (ex is AippException or HttpRequestException or IOException && !ctx.Response.HasStarted)
        {
            await ErrorAsync(ctx, 502, "upstream_unavailable", ex is AippException ? ex.Message : $"I cannot reach the gateway of {_upstream.Origin}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Half an answer has been sent. Cutting it off is what tells the app that it is not whole.
            ctx.Abort();
        }
        finally
        {
            _options.OnCall?.Invoke(new LocalAippCall(operation, model, ctx.Response.StatusCode, watch.Elapsed));
        }
    }

    private async Task<(byte[]? Body, string? Model, string? Problem)> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        try
        {
            await request.Body.CopyToAsync(buffer, ct);
            if (JsonNode.Parse(buffer.ToArray()) is not JsonObject json) return (null, null, "The body has to be a JSON object.");

            var asked = json["model"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            if (asked is { Length: > 0 } && !Standard.Contains(asked)) return (buffer.ToArray(), asked, null);
            if (_project.DefaultModel is not { } standard) return (null, null, "Name a model. This project has no default.");

            json["model"] = standard;

            return (Encoding.UTF8.GetBytes(json.ToJsonString()), standard, null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or BadHttpRequestException)
        {
            return (null, null, "I cannot read the body as JSON.");
        }
    }

    /// <summary>
    /// A form with sound in it goes on byte for byte. The model has to be named, and to be one of the project's:
    /// the default is a model for text.
    /// </summary>
    private async Task<(byte[]? Body, string? Model, string? Problem)> ReadAudioAsync(HttpRequest request, CancellationToken ct)
    {
        try
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer, ct);
            request.Body = new MemoryStream(buffer.ToArray());
            if (!request.HasFormContentType) return (null, null, "Send the sound as multipart/form-data.");

            var names = (await request.ReadFormAsync(ct))["model"];
            if (names.Count != 1 || _project.Models.FirstOrDefault(m => m == names[0]) is not { } model)
                return (null, null, $"Name one of the project's models that transcribe. It has {string.Join(", ", _project.Models)}.");

            return (buffer.ToArray(), model, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return (null, null, "I cannot read the form.");
        }
    }

    // ---- the tools ----

    /// <summary>
    /// MCP over HTTP, without a session: one message in, one answer out. Only for the app served from here.
    /// Other programs can start the MCP server themselves.
    /// </summary>
    private async Task ToolsAsync(HttpContext ctx, McpRelay tools)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.Headers.Allow = "POST";
            await ErrorAsync(ctx, 405, "method_not_allowed", "Send a POST. There is no stream to listen to here.");

            return;
        }

        if (ctx.Request.Headers.Origin.Count == 0)
        {
            await ErrorAsync(ctx, 403, "forbidden", "Only the app served from here may use the tools.");

            return;
        }

        var watch = Stopwatch.StartNew();
        string? tool = null;
        try
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            if (!ctx.Request.HasJsonContentType() || JsonNode.Parse(await reader.ReadToEndAsync(ctx.RequestAborted)) is not JsonObject message)
            {
                await ErrorAsync(ctx, 400, "invalid_request", "Send one JSON-RPC message as application/json.");

                return;
            }

            tool = message["params"] is JsonObject p && p["name"] is JsonValue v && v.TryGetValue<string>(out var name) && name.Length <= 128 ? name : null;
            if (await tools.AnswerAsync(message, ctx.RequestAborted) is { } answer) await JsonAsync(ctx, answer);
            else ctx.Response.StatusCode = 202;
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The app stopped listening.
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException && ex is not AippException)
        {
            await ErrorAsync(ctx, 400, "invalid_request", "I cannot read the body as a JSON-RPC message.");
        }
        catch (Exception ex) when (ex is AippException or IOException)
        {
            await ErrorAsync(ctx, 502, "tools_unavailable", ex is AippException ? ex.Message : "The program behind the tools has stopped.");
        }
        finally
        {
            if (tool is not null) _options.OnCall?.Invoke(new LocalAippCall("mcp", tool, ctx.Response.StatusCode, watch.Elapsed));
        }
    }

    /// <summary>Only the body and what kind of answer is wanted. No header of the caller's goes on, a key least of all.</summary>
    private async Task<HttpResponseMessage> SendAsync(string operation, byte[] body, SecretValue key, HttpContext ctx)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_project.BaseUrl}/{operation}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = operation == Transcriptions
            ? MediaTypeHeaderValue.Parse(ctx.Request.ContentType!)
            : new MediaTypeHeaderValue("application/json");
        if (ctx.Request.Headers.Accept.ToString() is { Length: > 0 } accept) request.Headers.TryAddWithoutValidation("Accept", accept);
        if (_project.KeyHeader is { } header) request.Headers.TryAddWithoutValidation(header, key.Reveal());
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Reveal());

        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        if ((int)response.StatusCode is < 300 or >= 400) return response;

        response.Dispose();
        throw new AippException($"The gateway of {_upstream.Origin} answered with a redirect, and I do not follow one with your key.");
    }

    private async Task<SecretValue> NewKeyAsync(SecretValue refused, CancellationToken ct)
    {
        await _keyGate.WaitAsync(ct);
        try
        {
            // Another call may have replaced it while this one waited.
            if (_key == refused) _key = await _upstream.KeyAsync(_project, ct);

            return _key;
        }
        finally
        {
            _keyGate.Release();
        }
    }

    private static async Task AnswerAsync(HttpContext ctx, HttpResponseMessage upstream)
    {
        ctx.Response.StatusCode = (int)upstream.StatusCode;
        ctx.Response.ContentType = upstream.Content.Headers.ContentType?.ToString();
        foreach (var name in AnswerHeaders)
            if (upstream.Headers.TryGetValues(name, out var values)) ctx.Response.Headers[name] = values.ToArray();

        // Each write to the body is sent at once, so a streamed answer arrives as it is written.
        await upstream.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static Task JsonAsync(HttpContext ctx, JsonObject body)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";

        return ctx.Response.WriteAsync(body.ToJsonString());
    }

    private static Task ErrorAsync(HttpContext ctx, int status, string code, string message)
    {
        ctx.Response.StatusCode = status;

        return JsonAsync(ctx, new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = "pks_aipp", ["code"] = code },
        });
    }
}
