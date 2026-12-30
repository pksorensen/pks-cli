using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>A queued wake, as far as it can be judged before it is claimed.</summary>
public sealed record QueuedWake(
    AgenticsRunnerRegistration Registration,
    string JobId,
    string ThreadId,
    int Generation,
    string AgentKind,
    string? WorkspaceKey,
    DateTimeOffset CreatedAt)
{
    /// <summary>Only for an ordinary runner: what the thread's workspace is made from. Null when the
    /// platform did not say, which it may do the next time it is asked.</summary>
    public ThreadRepository? Repository { get; init; }
}

/// <summary>The project's code. A class and not a record, so that no log line can print the token.</summary>
public sealed class ThreadRepository
{
    /// <summary>To clone from. For a repository on our own git server the token is part of it.</summary>
    public string Url { get; set; } = "";
    public string? Branch { get; set; }
    public string? PushUrl { get; set; }
    public string? Token { get; set; }
    public Models.DevcontainerTemplateRef? Template { get; set; }
}

/// <summary>What the platform tells a machine that has reported.</summary>
public sealed record HostReply(IReadOnlyList<string> Archived, string? Source);

/// <summary>The platform's answer to a wake-grant.</summary>
public sealed record WakeGrant(
    string Token,
    string? CreatedBy,
    string? WorkspaceKey,
    string? AgentKind,
    string? AgentSessionId,
    string? Model,
    string? Effort,
    string? PermissionPolicy);

/// <param name="Models">vibecast's own list, passed on as it is. See <see cref="ThreadModels"/>.</param>
public sealed record HostAgent(string Kind, string? Version, bool Ready, string? Reason, JsonElement? Models = null);

public sealed record HostWorkspace(string Key, string Label);

public sealed record HostReport(
    string HostId,
    string HostSecret,
    string Name,
    IReadOnlyList<HostWorkspace> Workspaces,
    IReadOnlyList<HostAgent> Agents,
    int Slots,
    int Awake,
    string? Kind = null);

/// <summary>The platform answered, and the answer was no.</summary>
public sealed class ThreadLanePlatformException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>Asking again later may help.</summary>
    public bool IsTransient => (int)Status >= 500 || Status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
}

/// <summary>The calls the thread lane makes. Each has a deadline, so one slow project cannot hold up the rest.</summary>
public sealed class ThreadLanePlatform(HttpClient http)
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Not the ordinary runner's labels: the platform uses those to tell whether a station
    /// has a runner, and the lane never takes station jobs.</summary>
    private static readonly string[] Labels = ["agent-threads"];

    /// <summary>See <see cref="ThreadGitHubAccess.AppCapability"/>.</summary>
    public bool UsesGitHubApp { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<AgenticsRunnerRegistration> RegisterAsync(
        string server, string owner, string project, string name, string? bearer, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, $"{server}/api/owners/{owner}/projects/{project}/runners",
            bearer, new { name, labels = Labels }, ct);
        var id = Text(body, "id");
        var token = Text(body, "token");
        if (id is null || token is null)
            throw new InvalidDataException("the registration answer has no id or token");

        return new AgenticsRunnerRegistration
        {
            Id = id,
            Name = Text(body, "name") ?? name,
            Token = token,
            Owner = owner,
            Project = project,
            Server = server,
            RegisteredAt = DateTime.UtcNow,
        };
    }

    public async Task<HostReply> ReportHostAsync(AgenticsRunnerRegistration registration, HostReport report, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, $"{Base(registration)}/threads/hosts", registration.Token, report, ct);
        return new HostReply(Strings(Get(body, "archived")).Where(ThreadLaneNames.IsThreadId).ToList(), Text(body, "source"));
    }

    /// <summary>All queued wakes meant for this host. Anything else in the queue is left alone.</summary>
    public async Task<List<QueuedWake>> PollAsync(
        AgenticsRunnerRegistration registration, string hostId, IReadOnlyCollection<string> agents, CancellationToken ct)
    {
        var host = ThreadLaneNames.HostCapabilityPrefix + hostId;
        string[] capabilities =
            [ThreadLaneNames.ThreadCapability, host, PlatformJobToken.Capability, .. agents.Select(a => ThreadLaneNames.AgentCapabilityPrefix + a),
                .. UsesGitHubApp ? [ThreadGitHubAccess.AppCapability] : Array.Empty<string>()];

        var body = await SendAsync(HttpMethod.Post, $"{Base(registration)}/runners/jobs", registration.Token, new { capabilities }, ct);
        if (Get(body, "jobs") is not { ValueKind: JsonValueKind.Array } jobs) return [];

        return jobs.EnumerateArray().Select(job => ReadWake(registration, job, host)).OfType<QueuedWake>().ToList();
    }

    /// <summary>
    /// Null for anything that is not a complete thread wake for this host. The platform filters
    /// too, but only on needs a job declares, so a station job without any is in the same list.
    /// </summary>
    internal static QueuedWake? ReadWake(AgenticsRunnerRegistration registration, JsonElement job, string hostCapability)
    {
        var definition = Get(job, "agentDefinition");
        if (Text(definition, "jobType") != ThreadLaneNames.JobType) return null;

        var needs = Strings(Get(job, "needs")).Concat(Strings(Get(definition, "needs"))).ToHashSet();
        var agents = needs.Where(n => n.StartsWith(ThreadLaneNames.AgentCapabilityPrefix, StringComparison.Ordinal))
            .Select(n => n[ThreadLaneNames.AgentCapabilityPrefix.Length..]).ToList();
        if (!needs.Contains(ThreadLaneNames.ThreadCapability) || !needs.Contains(hostCapability)
            || agents is not [var agent] || !ThreadLaneNames.IsSlug(agent)) return null;

        var payload = Get(definition, "payload") ?? Get(definition, "threadWakePayload") ?? Get(job, "payload");
        var jobId = Text(job, "id");
        var threadId = Text(payload, "threadId");
        if (string.IsNullOrEmpty(jobId) || !ThreadLaneNames.IsThreadId(threadId)
            || Number(payload, "generation") is not { } generation) return null;

        return new QueuedWake(registration, jobId, threadId!, generation, agent, Text(payload, "workspaceKey"),
            DateTimeOffset.TryParse(Text(job, "createdAt"), out var at) ? at : DateTimeOffset.MaxValue)
        {
            Repository = ReadRepository(definition),
        };
    }

    private static ThreadRepository? ReadRepository(JsonElement? definition)
    {
        if (Text(definition, "repository") is not { Length: > 0 } url) return null;
        var push = Get(definition, "commitBackRepository");
        var template = Get(definition, "devcontainerTemplate");
        return new ThreadRepository
        {
            Url = url,
            Branch = Text(definition, "branch"),
            PushUrl = Text(push, "url"),
            Token = Text(push, "token"),
            Template = Text(template, "id") is { Length: > 0 } id
                ? new DevcontainerTemplateRef { Id = id, Source = Text(template, "source"), Version = Text(template, "version") }
                : null,
        };
    }

    /// <summary>The run id when the job is now ours, null when somebody else has it.</summary>
    public async Task<string?> ClaimAsync(QueuedWake wake, string runnerName, CancellationToken ct)
    {
        try
        {
            var body = await SendAsync(HttpMethod.Post, $"{Base(wake.Registration)}/runners/generate-jitconfig",
                wake.Registration.Token, new { jobId = wake.JobId, name = runnerName, jobToken = true }, ct);
            // The answer's jobToken is left where it is: a worker talks to the platform with the
            // token of its wake-grant, which is narrower still, and nothing else runs for a wake.
            return Text(body, "runId") ?? throw new InvalidDataException("the claim answer has no runId");
        }
        catch (ThreadLanePlatformException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            return null;
        }
    }

    public async Task<WakeGrant> GrantAsync(AgenticsRunnerRegistration registration, ThreadWakeRecord wake, string hostSecret, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Post, $"{Base(registration)}/threads/{wake.ThreadId}/wake-grant",
            registration.Token, new { jobId = wake.JobId, generation = wake.Generation, hostSecret }, ct);
        var spec = Get(body, "spec") ?? body;
        if ((Text(spec, "threadId") ?? wake.ThreadId) != wake.ThreadId || (Number(spec, "generation") ?? wake.Generation) != wake.Generation)
            throw new InvalidDataException("the wake-grant is for another thread or generation");

        return new WakeGrant(
            Text(body, "token") ?? throw new InvalidDataException("the wake-grant has no token"),
            Text(spec, "createdBy"),
            Text(spec, "workspaceKey"),
            Text(spec, "agentKind"),
            Text(spec, "agentSessionId"),
            Text(spec, "model"),
            Text(spec, "effort"),
            Text(spec, "permissionPolicy"));
    }

    public Task PatchJobAsync(AgenticsRunnerRegistration registration, ThreadWakeRecord wake, object change, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch,
            $"{Base(registration)}/runs/{Uri.EscapeDataString(wake.RunId)}/jobs/{Uri.EscapeDataString(wake.JobId)}",
            registration.Token, change, ct);

    private static string Base(AgenticsRunnerRegistration r) => $"{r.ApiBase}/api/owners/{r.Owner}/projects/{r.Project}";

    private async Task<JsonElement?> SendAsync(HttpMethod method, string url, string? bearer, object body, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallTimeout);
        try
        {
            using var request = new HttpRequestMessage(method, url)
            {
                Content = JsonContent.Create(body, body.GetType(), options: JsonOptions),
            };
            if (!string.IsNullOrEmpty(bearer))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

            using var response = await http.SendAsync(request, deadline.Token);
            var text = await response.Content.ReadAsStringAsync(deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new ThreadLanePlatformException(response.StatusCode,
                    $"the platform answered {(int)response.StatusCode}: {(text.Length > 200 ? text[..200] : text)}");
            if (string.IsNullOrWhiteSpace(text)) return null;

            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"no answer within {CallTimeout.TotalSeconds:0} s");
        }
    }

    internal static JsonElement? Get(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value)
        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value : null;

    internal static string? Text(JsonElement? element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static int? Number(JsonElement? element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static IEnumerable<string> Strings(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
            : [];
}
