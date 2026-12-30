using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>The platform's side of the thread contract, over real HTTP so that a real runner
/// process can talk to it too.</summary>
internal sealed class FakeThreadPlatform : IDisposable
{
    public sealed record Call(string Method, string Path, string Bearer, string Body);

    public sealed class Job
    {
        public required string Id;
        public required string Project;
        public required JsonObject Definition;
        public required string[] Needs;
        public DateTime CreatedAt;
        public string Status = "queued";
        public JsonObject? Result;
    }

    private readonly HttpListener _listener = new();
    private readonly object _gate = new();
    private readonly List<Call> _calls = [];
    private readonly List<Job> _jobs = [];
    private readonly Dictionary<string, string> _tokens = new();
    private int _tokenNumber;

    public string Url { get; }

    /// <summary>Lets a test answer a call itself: return a status, or null for the normal answer.</summary>
    public Func<Call, int?> Intercept { get; set; } = _ => null;

    public const string Creator = "user-1";

    /// <summary>Who the grant says the thread belongs to.</summary>
    public string? CreatedBy { get; set; } = Creator;

    /// <summary>The secret each host was first reported with.</summary>
    private readonly Dictionary<string, string> _hostSecrets = new();

    /// <summary>What a wake-grant says about where and how to run.</summary>
    public JsonObject GrantSpec { get; set; } = new() { ["workspaceKey"] = "main", ["permissionPolicy"] = "ask" };

    /// <summary>What a machine hears when it reports.</summary>
    public JsonObject HostReply { get; set; } = new();

    /// <summary>A runner that is registered already, as an ordinary one is before it has threads.</summary>
    public string Register(string project) { lock (_gate) return _tokens[project] = $"runner-token-{++_tokenNumber}"; }

    /// <summary>Given to a runner that asks for one when it claims. Null: this platform has none.</summary>
    public string? JobToken { get; set; }

    public const string ThreadToken = "thread-token-that-must-not-leak";

    public FakeThreadPlatform()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
        }
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public List<Call> Calls { get { lock (_gate) return [.. _calls]; } }

    public List<Call> CallsTo(string part) => Calls.Where(c => c.Path.Contains(part)).ToList();

    public Job Find(string id) { lock (_gate) return _jobs.Single(j => j.Id == id); }

    public List<string> Claimed { get { lock (_gate) return _jobs.Where(j => j.Status != "queued").Select(j => j.Id).ToList(); } }

    public Job Queue(string id, string project, string hostId, string threadId, int generation = 1, string agent = "fake", string? workspaceKey = null)
    {
        var payload = new JsonObject { ["threadId"] = threadId, ["generation"] = generation };
        if (workspaceKey is not null) payload["workspaceKey"] = workspaceKey;
        return QueueRaw(id, project, new JsonObject { ["jobType"] = "thread_wake", ["payload"] = payload },
            "thread:v1", $"thread-host:{hostId}", $"agent:{agent}");
    }

    public Job QueueRaw(string id, string project, JsonObject definition, params string[] needs)
    {
        lock (_gate)
        {
            var job = new Job { Id = id, Project = project, Definition = definition, Needs = needs, CreatedAt = new DateTime(2026, 1, 1).AddSeconds(_jobs.Count) };
            _jobs.Add(job);
            return job;
        }
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }

            using var reader = new StreamReader(context.Request.InputStream);
            var call = new Call(context.Request.HttpMethod, context.Request.Url!.AbsolutePath,
                (context.Request.Headers["Authorization"] ?? "").Replace("Bearer ", ""), await reader.ReadToEndAsync());
            var (status, body) = Answer(call);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await using (var writer = new StreamWriter(context.Response.OutputStream))
                await writer.WriteAsync(body.ToJsonString());
        }
    }

    private (int, JsonNode) Answer(Call call)
    {
        var forced = Intercept(call);
        lock (_gate)
        {
            _calls.Add(call);
            if (forced is { } status) return (status, new JsonObject { ["error"] = "forced" });

            var parts = call.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var project = $"{parts[2]}/{parts[4]}";
            var rest = string.Join('/', parts[5..]);
            var body = JsonNode.Parse(call.Body)!.AsObject();

            if (rest == "runners")
            {
                _tokens[project] = $"runner-token-{++_tokenNumber}";
                return (201, new JsonObject { ["id"] = $"id-of-{body["name"]}", ["name"] = body["name"]!.DeepClone(), ["token"] = _tokens[project] });
            }
            if (_tokens.GetValueOrDefault(project) != call.Bearer) return (401, new JsonObject { ["error"] = "invalid runner token" });

            switch (rest)
            {
                case "threads/hosts":
                    var secret = (string?)body["hostSecret"];
                    if (secret is not { Length: >= 32 }) return (400, new JsonObject { ["error"] = "hostSecret is missing or invalid" });
                    if (!_hostSecrets.TryAdd((string)body["hostId"]!, secret) && _hostSecrets[(string)body["hostId"]!] != secret)
                        return (409, new JsonObject { ["error"] = "this host id belongs to another machine" });
                    return (200, HostReply.DeepClone());
                case "runners/jobs":
                    // Like the real one: only needs a job declares are matched, and the type is not looked at.
                    var offered = body["capabilities"]!.AsArray().Select(c => (string)c!).ToHashSet();
                    return (200, new JsonObject
                    {
                        ["jobs"] = new JsonArray(_jobs.Where(j => j.Project == project && j.Status == "queued" && j.Needs.All(offered.Contains))
                            .Select(j => (JsonNode)new JsonObject
                            {
                                ["id"] = j.Id,
                                ["runId"] = $"run-{j.Id}",
                                ["createdAt"] = j.CreatedAt.ToString("O"),
                                ["needs"] = new JsonArray(j.Needs.Select(n => (JsonNode)n).ToArray()),
                                ["agentDefinition"] = j.Definition.DeepClone(),
                            }).ToArray()),
                    });
                case "runners/generate-jitconfig":
                    var wanted = _jobs.Single(j => j.Id == (string)body["jobId"]!);
                    if (wanted.Status != "queued") return (409, new JsonObject { ["error"] = "taken" });
                    wanted.Status = "claimed";
                    var claim = new JsonObject { ["runId"] = $"run-{wanted.Id}" };
                    if (JobToken is not null && (bool?)body["jobToken"] == true) claim["jobToken"] = JobToken;
                    return (200, claim);
            }
            if (rest.EndsWith("/wake-grant"))
            {
                if (!_hostSecrets.ContainsValue((string?)body["hostSecret"] ?? "")) return (404, new JsonObject { ["error"] = "not found" });
                var spec = GrantSpec.DeepClone().AsObject();
                spec["createdBy"] = CreatedBy;
                return (200, new JsonObject { ["token"] = ThreadToken, ["spec"] = spec });
            }
            if (call.Method == "PATCH" && parts[5] == "runs")
            {
                var job = _jobs.Single(j => j.Id == parts[8]);
                job.Status = (string)body["status"]!;
                if (job.Status == "completed") job.Result = body;
                return (200, new JsonObject());
            }
            return (404, new JsonObject { ["error"] = "no such route" });
        }
    }

    public void Dispose() => _listener.Close();
}
