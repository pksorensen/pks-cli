using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Sessions;

/// The server refused the credential (401 after one re-resolve, or 403). Exit 3.
public sealed class SessionsCredentialException(string message) : Exception(message);

/// Anything else the server said no to: quota, validation, 5xx. Exit 4.
public sealed class SessionsServerException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record SessionsPutResult(string Rev, bool Unchanged, IReadOnlyList<(string Id, string Thh)> MissingThumbs);

public sealed record SessionsMachineInfo(string Id, string Label, long? SliceAt, long? LiveAt, int Count, string? Rev);

/// `/api/brain/v1/sessions/machines/<machine>` (contract §5). Every call is a
/// full-state PUT for its scope, so a retry is always safe: once after a
/// network error, once after a 401 with a freshly resolved credential.
public sealed class SessionsClient(HttpClient http)
{
    /// `force`: true after a 401 — resolve again instead of returning the cached value.
    public delegate Task<string?> TokenSource(bool force, CancellationToken ct);

    public static string MachineUrl(string apiBase, string machine) =>
        $"{apiBase.TrimEnd('/')}/sessions/machines/{Uri.EscapeDataString(machine)}";

    public async Task<SessionsPutResult> PutSliceAsync(string apiBase, string machine, string json, TokenSource token, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, MachineUrl(apiBase, machine))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }, token, ct);
        var body = await EnsureAsync(resp, "PUT slice", ct);
        var missing = new List<(string, string)>();
        string rev = "";
        var unchanged = false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            if (r.TryGetProperty("rev", out var rv) && rv.ValueKind == JsonValueKind.String) rev = rv.GetString() ?? "";
            if (r.TryGetProperty("unchanged", out var u) && u.ValueKind == JsonValueKind.True) unchanged = true;
            if (r.TryGetProperty("missingThumbs", out var mt) && mt.ValueKind == JsonValueKind.Array)
                foreach (var m in mt.EnumerateArray())
                    if (m.ValueKind == JsonValueKind.Object
                        && m.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                        && m.TryGetProperty("thh", out var thh) && thh.ValueKind == JsonValueKind.String)
                        missing.Add((id.GetString()!, thh.GetString()!));
        }
        catch (JsonException) { }

        return new SessionsPutResult(rev, unchanged, missing);
    }

    /// False when the server has no slice for this machine yet (404 `no_slice`).
    public async Task<bool> PutLiveAsync(string apiBase, string machine, string json, TokenSource token, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, MachineUrl(apiBase, machine) + "/live")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }, token, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return false;
        await EnsureAsync(resp, "PUT live", ct);
        return true;
    }

    public async Task PutThumbAsync(string apiBase, string machine, string id, byte[] webp, TokenSource token, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Put, MachineUrl(apiBase, machine) + "/thumbs/" + Uri.EscapeDataString(id))
            {
                Content = new ByteArrayContent(webp),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
            return req;
        }, token, ct);
        await EnsureAsync(resp, $"PUT thumb {id}", ct);
    }

    public async Task DeleteMachineAsync(string apiBase, string machine, TokenSource token, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, MachineUrl(apiBase, machine)), token, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        await EnsureAsync(resp, "DELETE machine", ct);
    }

    /// Keycloak bearer only; a sessions token is write-only and gets refused.
    public async Task<IReadOnlyList<SessionsMachineInfo>> ListMachinesAsync(string apiBase, TokenSource token, CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{apiBase.TrimEnd('/')}/sessions/machines"), token, ct);
        var body = await EnsureAsync(resp, "GET machines", ct);
        var list = new List<SessionsMachineInfo>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var m in doc.RootElement.EnumerateArray())
        {
            long? L(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
            string? S(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            list.Add(new SessionsMachineInfo(S("id") ?? "", S("label") ?? "", L("sliceAt"), L("liveAt"), (int)(L("count") ?? 0), S("rev")));
        }

        return list;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, TokenSource token, CancellationToken ct)
    {
        var bearer = await token(false, ct) ?? throw new SessionsCredentialException("No credential.");
        HttpResponseMessage resp;
        try
        {
            resp = await SendOnceAsync(make, bearer, ct);
        }
        catch (HttpRequestException)
        {
            resp = await SendOnceAsync(make, bearer, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            resp = await SendOnceAsync(make, bearer, ct);
        }

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            var fresh = await token(true, ct);
            if (string.IsNullOrEmpty(fresh))
            {
                resp.Dispose();
                throw new SessionsCredentialException("The server refused the credential (401).");
            }

            resp.Dispose();
            resp = await SendOnceAsync(make, fresh, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                resp.Dispose();
                throw new SessionsCredentialException("The server refused the credential (401). Revoked? Run `pks brain sessions connect` again.");
            }
        }

        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();
            throw new SessionsCredentialException($"The server refused the credential (403): {Short(text)}");
        }

        return resp;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(Func<HttpRequestMessage> make, string bearer, CancellationToken ct)
    {
        var req = make();
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await http.SendAsync(req, ct);
    }

    private static async Task<string> EnsureAsync(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new SessionsServerException($"{what}: {(int)resp.StatusCode} {Short(body)}", (int)resp.StatusCode);
        return body;
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] : s;
}
