using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Aipp;

/// <summary>
/// Gives the app at <c>/</c> the tools of one MCP server that runs on this machine over stdio. It adds no
/// tool and knows none of them.
///
/// <para>
/// The app's code is often written by the agent whose changes the person is to approve. So a tool that is
/// only for the server's own card (<c>_meta.ui.visibility</c> without <c>"model"</c>) is neither listed nor
/// called from here, and <c>_meta</c>, where such a card gets what it needs to answer, is left out.
/// </para>
/// </summary>
public sealed class McpRelay : IAsyncDisposable
{
    private static readonly string[] Methods = ["ping", "tools/list", "tools/call"];
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);

    private readonly Process _process;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _open = new();
    private long _last;
    private JsonObject _hello = [];
    private volatile bool _ended;

    private McpRelay(Process process) => _process = process;

    public string Name => _hello["serverInfo"]?["name"]?.GetValue<string>() ?? "MCP server";

    public static async Task<McpRelay> StartAsync(string command, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(command, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) info.Environment[name] = value;

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new AippException($"I cannot start {command}.");
        }
        catch (Win32Exception)
        {
            throw new AippException($"I cannot start {command}. Is it installed?");
        }

        var relay = new McpRelay(process);
        var errors = new ConcurrentQueue<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            errors.Enqueue(e.Data);
            while (errors.Count > 5) errors.TryDequeue(out string? _);
        };
        process.BeginErrorReadLine();
        _ = Task.Run(relay.ReadAsync, CancellationToken.None);
        try
        {
            var answer = await relay.AskAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "pks-aipp", ["version"] = "1" },
            }, ct);
            relay._hello = answer["result"] as JsonObject ?? throw new AippException($"{Path.GetFileName(command)} did not answer as an MCP server.");
            await relay.WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);
        }
        catch (Exception ex) when (ex is AippException or IOException)
        {
            await Task.Delay(100, CancellationToken.None);
            var said = errors.LastOrDefault();
            await relay.DisposeAsync();
            throw new AippException(said is null ? ex.Message : $"{Path.GetFileName(command)}: {said}");
        }

        return relay;
    }

    /// <summary>Answers one message of the app's, or null when it asked for no answer.</summary>
    public async Task<JsonObject?> AnswerAsync(JsonObject message, CancellationToken ct)
    {
        var id = message["id"]?.DeepClone();
        if (id is null) return null; // initialized, cancelled: this service said hello itself, and answers in full.

        var method = message["method"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : "";
        var parameters = message["params"] as JsonObject ?? [];
        if (method == "initialize")
        {
            var hello = new JsonObject
            {
                ["protocolVersion"] = _hello["protocolVersion"]?.DeepClone(),
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = _hello["serverInfo"]?.DeepClone(),
            };
            if (_hello["instructions"] is { } instructions) hello["instructions"] = instructions.DeepClone();

            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = hello };
        }

        if (!Methods.Contains(method)) return Error(id, -32601, $"Method not found: {method}");
        if (method == "tools/call")
        {
            // Asked each time: a server may change its tools.
            var name = parameters["name"] is JsonValue n && n.TryGetValue<string>(out var called) ? called : "";
            var tools = (await AskAsync("tools/list", [], ct))["result"]?["tools"] as JsonArray ?? [];
            if (!tools.Any(t => t?["name"]?.GetValue<string>() == name && ForModel(t)))
                return Error(id, -32602, $"There is no tool called {name} here.");
        }

        var answer = await AskAsync(method, (JsonObject)parameters.DeepClone(), ct);
        answer["id"] = id;
        if (answer["result"] is JsonObject result)
        {
            result.Remove("_meta");
            if (method == "tools/list" && result["tools"] is JsonArray all)
                result["tools"] = new JsonArray([.. all.Where(ForModel).Select(t =>
                {
                    var tool = t!.DeepClone();
                    (tool as JsonObject)?.Remove("_meta");

                    return tool;
                })]);
        }

        return answer;
    }

    private static bool ForModel(JsonNode? tool) =>
        tool?["_meta"]?["ui"]?["visibility"] is not JsonArray seen || seen.Any(v => v is JsonValue s && s.TryGetValue<string>(out var who) && who == "model");

    private static JsonObject Error(JsonNode id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private async Task<JsonObject> AskAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _open[id] = answer;
        try
        {
            if (_ended) throw new AippException("The program behind the tools has stopped. Start pks aipp again.");
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);

            return await answer.Task.WaitAsync(Longest, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            throw new AippException(ex is TimeoutException ? "The program behind the tools did not answer in time." : "The program behind the tools has stopped. Start pks aipp again.");
        }
        finally
        {
            _open.TryRemove(id, out _);
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        await _writing.WaitAsync(ct);
        try
        {
            // Not with the caller's token: half a line would spoil the next one.
            await _process.StandardInput.WriteAsync(message.ToJsonString() + "\n");
            await _process.StandardInput.FlushAsync(CancellationToken.None);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject message && message["method"] is null && message["id"] is JsonValue v
                        && v.TryGetValue<long>(out var id) && _open.TryGetValue(id, out var waiting)) waiting.TrySetResult(message);
                }
                catch (JsonException)
                {
                    // Not a message.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // It is gone, which is what follows.
        }

        _ended = true;
        foreach (var waiting in _open.Values) waiting.TrySetException(new AippException("The program behind the tools has stopped. Start pks aipp again."));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // The end of its input is how a stdio server is told to stop.
            _process.StandardInput.Close();
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _process.WaitForExitAsync(patience.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        _process.Dispose();
    }
}
