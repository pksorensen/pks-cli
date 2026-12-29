using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

/// 401/403: the inbox token is missing, revoked or the wrong scope. Exit 3.
public sealed class InboxCredentialException(string message) : Exception(message);

/// A 409 with its `code` (`listener_replaced`, `no_listener`, `lease_mismatch`, `terminal`, `bad_transition`).
public sealed class InboxConflictException(string code) : Exception($"409 {code}")
{
    public string Code { get; } = code;
}

/// Any other refusal. The message carries the status and the server's `code`
/// only, never a response body (a pull body holds the owner's text).
public sealed class InboxServerException(int status, string code) : Exception($"{status} {code}")
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public interface IInboxApi
{
    Task<int> RegisterAsync(InboxRegistration reg, CancellationToken ct);
    Task UnregisterAsync(string listener, CancellationToken ct);

    /// Null on 204 (nothing within the wait).
    Task<InboxMessage?> PullAsync(string listener, int waitSeconds, CancellationToken ct);

    /// Returns the status the server now holds.
    Task<string> ReceiptAsync(string id, string listener, string lease, string status, string? reason, CancellationToken ct);
}

/// `/api/brain/v1/sessions/machines/<machine>/inbox…` (§5–§7) with the
/// `sessions-inbox` token as bearer. One attempt per call; the listener decides
/// about retries.
public sealed class InboxClient(HttpClient http, string apiBase, string machine, string token) : IInboxApi
{
    private string Base => $"{apiBase.TrimEnd('/')}/sessions/machines/{Uri.EscapeDataString(machine)}/inbox";

    public async Task<int> RegisterAsync(InboxRegistration reg, CancellationToken ct)
    {
        using var resp = await SendAsync(HttpMethod.Put, Base + "/listener", JsonSerializer.Serialize(reg, SessionsJson.Options), ct);
        await EnsureAsync(resp, ct);
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("pollWait", out var p) && p.TryGetInt32(out var w) ? Math.Clamp(w, 0, InboxJson.PollWaitSeconds) : InboxJson.PollWaitSeconds;
        }
        catch (JsonException) { return InboxJson.PollWaitSeconds; }
    }

    public async Task UnregisterAsync(string listener, CancellationToken ct)
    {
        using var resp = await SendAsync(HttpMethod.Delete, Base + "/listener", JsonSerializer.Serialize(new { listener }, SessionsJson.Options), ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return;
        await EnsureAsync(resp, ct);
    }

    public async Task<InboxMessage?> PullAsync(string listener, int waitSeconds, CancellationToken ct)
    {
        var url = $"{Base}?wait={Math.Clamp(waitSeconds, 0, InboxJson.PollWaitSeconds)}&listener={Uri.EscapeDataString(listener)}";
        using var resp = await SendAsync(HttpMethod.Get, url, null, ct);
        if (resp.StatusCode == HttpStatusCode.NoContent) return null;
        await EnsureAsync(resp, ct);
        return ParseLease(await resp.Content.ReadAsStringAsync(ct));
    }

    /// §6.2. Anything malformed is a protocol error whose message never quotes the body.
    public static InboxMessage ParseLease(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object)
                throw new InboxServerException(200, "no_message");
            string S(JsonElement el, string n) => SessionLiveState.Str(el, n);
            long L(JsonElement el, string n) => el.TryGetProperty(n, out var v) && v.TryGetInt64(out var x) ? x : 0;
            if (!m.TryGetProperty("lease", out var lease) || lease.ValueKind != JsonValueKind.Object)
                throw new InboxServerException(200, "no_lease");
            return new InboxMessage
            {
                Id = S(m, "id"),
                Session = S(m, "session"),
                AgentKind = S(m, "agentKind"),
                Delivery = S(m, "delivery"),
                Text = S(m, "text"),
                CreatedAt = L(m, "createdAt"),
                ExpiresAt = L(m, "expiresAt"),
                LeaseNonce = S(lease, "nonce"),
                LeaseUntil = L(lease, "until"),
            };
        }
        catch (JsonException) { throw new InboxServerException(200, "bad_json"); }
    }

    public async Task<string> ReceiptAsync(string id, string listener, string lease, string status, string? reason, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["listener"] = listener,
            ["lease"] = lease,
            ["status"] = status,
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        if (reason is not null) body["reason"] = reason;
        using var resp = await SendAsync(HttpMethod.Post, $"{Base}/{Uri.EscapeDataString(id)}/receipt", JsonSerializer.Serialize(body, SessionsJson.Options), ct);
        await EnsureAsync(resp, ct);
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return SessionLiveState.Str(doc.RootElement, "status") is { Length: > 0 } s ? s : status;
        }
        catch (JsonException) { return status; }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? json, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await http.SendAsync(req, ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var code = await CodeAsync(resp, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InboxCredentialException($"The server refused the inbox token ({(int)resp.StatusCode} {code}).");
        if (resp.StatusCode == HttpStatusCode.Conflict) throw new InboxConflictException(code);
        throw new InboxServerException((int)resp.StatusCode, code);
    }

    /// The `code` of a brainError body, sanitised to an identifier. Error bodies of the
    /// inbox routes never carry text, but this reads only the code anyway.
    private static async Task<string> CodeAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var c = SessionLiveState.Str(doc.RootElement, "code");
            return System.Text.RegularExpressions.Regex.IsMatch(c, "^[a-z_]{1,40}$") ? c : "error";
        }
        catch (JsonException) { return "error"; }
    }
}
