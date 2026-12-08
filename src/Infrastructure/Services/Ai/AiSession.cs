using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Oidc;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>A control-plane answer: status plus the parsed body (null when empty or not JSON).</summary>
public sealed record AiResponse(HttpStatusCode Status, JsonNode? Body)
{
    /// <summary>The response's <c>ETag</c>, when it sent one.</summary>
    public string? ETag { get; init; }

    public int Code => (int)Status;
    public bool Ok => Code is >= 200 and < 300;
}

/// <summary>
/// One signed-in conversation with one platform: discovery, the cached login, silent refresh,
/// the L2 calls (spec §8) and the developer-key cache (spec §8.8.1).
/// </summary>
public sealed class AiSession
{
    private readonly HttpClient _http;
    private readonly IOidcDiscovery _oidc;
    private readonly IDeviceCodeLogin _device;
    private static readonly TimeSpan RefreshSkew = TimeSpan.FromSeconds(60);

    public AiSession(string platformId, AiDiscoveryDocument discovery, AiTokenCache cache,
        HttpClient http, IOidcDiscovery oidc, IDeviceCodeLogin device)
    {
        PlatformId = platformId;
        Discovery = discovery;
        Cache = cache;
        _http = http;
        _oidc = oidc;
        _device = device;
    }

    public string PlatformId { get; }
    public AiDiscoveryDocument Discovery { get; }
    public AiTokenCache Cache { get; }

    /// <summary>Clock, replaceable in tests.</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// The platform to talk to: <c>--url</c>, else <c>PKS_AI_URL</c>, else <c>config.json.current</c>.
    /// None of them → exit 3.
    /// </summary>
    public static string ResolvePlatformId(string? url, AiTokenCache cache)
    {
        if (string.IsNullOrWhiteSpace(url)) url = EnvironmentUrl;
        if (!string.IsNullOrWhiteSpace(url))
        {
            return AiPlatformUrl.RequirePlatformId(url);
        }

        var current = cache.ReadCurrent();
        if (current is null || AiPlatformUrl.Canonicalize(current) is not { } id || !AiPlatformUrl.IsAllowedScheme(id))
            throw new AiCliException(AiExit.NotSignedIn, "Not signed in to any AI platform.",
                "Sign in: pks ai login <platform url>");
        return id;
    }

    /// <summary><c>PKS_AI_URL</c>, when set: the platform to use when <c>--url</c> is not given.</summary>
    public static string? EnvironmentUrl
        => Environment.GetEnvironmentVariable("PKS_AI_URL") is { Length: > 0 } u && !string.IsNullOrWhiteSpace(u) ? u.Trim() : null;

    /// <summary>Fetches discovery and enforces the issuer/audience pins.</summary>
    public static async Task<AiSession> OpenAsync(string platformId, AiTokenCache cache, HttpClient http,
        IOidcDiscovery oidc, IDeviceCodeLogin device, CancellationToken ct = default)
    {
        var discovery = await new AiDiscovery(http).FetchAsync(platformId, ct);
        CheckPins(cache.Read(platformId), discovery);
        return new AiSession(platformId, discovery, cache, http, oidc, device);
    }

    public static void CheckPins(JsonObject? cached, AiDiscoveryDocument d)
    {
        if (cached?["pinned"] is not JsonObject pinned) return;
        var issuer = pinned["issuer"]?.GetValue<string>();
        var audience = pinned["audience"]?.GetValue<string>();
        if (issuer is not null && issuer.TrimEnd('/') != d.Issuer)
            throw new AiCliException(AiExit.Error,
                $"{d.PlatformId} changed its identity source from {issuer} to {d.Issuer}. pks will not follow that silently.",
                $"If the change is expected: pks ai logout --url {d.PlatformId}, then pks ai login {d.PlatformId}");
        if (audience is not null && audience != d.Audience)
            throw new AiCliException(AiExit.Error,
                $"{d.PlatformId} changed its token audience from {audience} to {d.Audience}. pks will not follow that silently.",
                $"If the change is expected: pks ai logout --url {d.PlatformId}, then pks ai login {d.PlatformId}");
    }

    // ── L1: endpoints and tokens ──────────────────────────────────────────────────────────────

    /// <summary>
    /// spec §6.4 rule 4: with <c>brokered: false</c> the endpoints come from the issuer's own
    /// metadata, and anything the discovery document says about them is ignored.
    /// </summary>
    public async Task<OidcEndpoints> EndpointsAsync(CancellationToken ct = default)
    {
        if (Discovery.Brokered)
            return new OidcEndpoints(Discovery.Issuer, Discovery.BrokeredTokenEndpoint!, Discovery.BrokeredDeviceEndpoint, null);

        var ep = await _oidc.EndpointsAsync(Discovery.Issuer, ct)
                 ?? throw new AiCliException(AiExit.Error,
                     $"The identity source {Discovery.Issuer} publishes no OpenID configuration.");
        if (ep.Issuer.TrimEnd('/') != Discovery.Issuer)
            throw new AiCliException(AiExit.Error,
                $"The identity source's metadata names issuer {ep.Issuer}, but the platform says {Discovery.Issuer}.");
        return ep;
    }

    public JsonObject? Login => Cache.Read(PlatformId)?["login"] as JsonObject;

    /// <summary>A valid access token, refreshed silently when it is about to expire.</summary>
    public async Task<string> AccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var login = Login ?? throw NotSignedIn();
        var token = login["accessToken"]?.GetValue<string>();
        var expires = ParseTime(login["accessTokenExpiresAt"]);
        if (!forceRefresh && !string.IsNullOrEmpty(token) && expires is { } e && e - Now() > RefreshSkew)
            return token;

        var refresh = login["refreshToken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(refresh)) throw Expired();

        var endpoints = await EndpointsAsync(ct);
        var result = await _device.RefreshAsync(endpoints, Discovery.ClientId, refresh, Discovery.Resource, ct);
        if (!result.Ok) throw Expired();

        var claims = AiJwt.Payload(result.AccessToken);
        Cache.Update(PlatformId, doc =>
        {
            var l = doc["login"] as JsonObject ?? new JsonObject();
            doc["login"] = l;
            l["accessToken"] = result.AccessToken;
            l["accessTokenExpiresAt"] = Iso(DateTimeOffset.FromUnixTimeSeconds(result.ExpiresAtUnix));
            if (!string.IsNullOrEmpty(result.RefreshToken)) l["refreshToken"] = result.RefreshToken;
            if (claims?["scope"]?.GetValue<string>() is { } scope) l["scope"] = scope;
        });
        return result.AccessToken!;
    }

    public AiCliException NotSignedIn()
        => new(AiExit.NotSignedIn, $"Not signed in to {PlatformId}.", $"Sign in: {Discovery.LoginHint}");

    private AiCliException Expired()
        => new(AiExit.NotSignedIn, $"Your sign-in to {PlatformId} has expired.", $"Sign in again: {Discovery.LoginHint}");

    // ── L2 ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Calls <c>{controlPlane.url}{path}</c> with the bearer token. A 401 refreshes once and retries.
    /// Statuses in <paramref name="accept"/> (plus 2xx) are returned; anything else is thrown as the
    /// problem's <c>detail</c> (exit 1), or exit 3 for a 401 that refresh could not cure.
    /// </summary>
    public Task<AiResponse> CallAsync(HttpMethod method, string path, JsonNode? body = null,
        int[]? accept = null, CancellationToken ct = default, IReadOnlyDictionary<string, string>? headers = null)
        => CallUrlAsync(method, Discovery.ControlPlaneUrl + path, path, body, accept, headers, ct);

    public Task<AiResponse> GetAsync(string path, int[]? accept = null, CancellationToken ct = default)
        => CallAsync(HttpMethod.Get, path, null, accept, ct);

    /// <summary>
    /// Calls the vendor extension <c>{platform}{extensions.agentics.prefix}/{path}</c> with the same
    /// bearer token and refresh rule as <see cref="CallAsync"/>. Callers check
    /// <see cref="AiDiscoveryDocument.HasExtension"/> first; an unlisted extension is never called.
    /// </summary>
    public Task<AiResponse> ExtensionAsync(HttpMethod method, string path, JsonNode? body = null,
        int[]? accept = null, CancellationToken ct = default)
    {
        var url = Discovery.ExtensionUrl(path)
                  ?? throw new AiCliException(AiExit.Error, $"{PlatformId} offers no Agentics extensions.");
        return CallUrlAsync(method, url, "/" + path.TrimStart('/'), body, accept, null, ct);
    }

    private async Task<AiResponse> CallUrlAsync(HttpMethod method, string url, string label, JsonNode? body,
        int[]? accept, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var token = await AccessTokenAsync(ct: ct);
        var resp = await SendAsync(method, url, body, token, headers, ct);
        if (resp.Code == 401)
        {
            token = await AccessTokenAsync(forceRefresh: true, ct: ct);
            resp = await SendAsync(method, url, body, token, headers, ct);
            if (resp.Code == 401) throw Expired();
        }

        if (resp.Ok || (accept?.Contains(resp.Code) ?? false)) return resp;
        throw Problem(resp, method, label);
    }

    private async Task<AiResponse> SendAsync(HttpMethod method, string url, JsonNode? body, string token,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        if (headers is not null)
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            JsonNode? node = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { node = JsonNode.Parse(text); }
                catch (JsonException) { node = JsonValue.Create(text); }
            }
            return new AiResponse(resp.StatusCode, node) { ETag = resp.Headers.ETag?.ToString() };
        }
        catch (HttpRequestException ex)
        {
            throw new AiCliException(AiExit.Error, $"Cannot reach {PlatformId}: {ex.Message}");
        }
    }

    public static AiCliException Problem(AiResponse resp, HttpMethod method, string path)
    {
        var detail = resp.Body is JsonObject p
            ? p["detail"]?.ToString() ?? p["title"]?.ToString()
            : resp.Body?.ToString();
        var code = (resp.Body as JsonObject)?["code"]?.ToString();
        var msg = $"{method.Method} {path}: {resp.Code}" + (code is null ? "" : $" {code}") +
                  (string.IsNullOrEmpty(detail) ? "" : $". {detail}");
        return new AiCliException(AiExit.Error, msg);
    }

    // ── keys (spec §8.8.1) ─────────────────────────────────────────────────────────────

    public static string KeyId(string project, string app, string stage) => $"{project}/{app}/{stage}";

    public static string StagePath(string project, string app, string stage)
        => $"/projects/{Uri.EscapeDataString(project)}/apps/{Uri.EscapeDataString(app)}/stages/{Uri.EscapeDataString(stage)}";

    /// <summary>
    /// The cached developer key for <c>(project, app, stage)</c> while more than a third of its
    /// lifetime is left and the platform still lists it as live; otherwise a fresh one.
    /// </summary>
    public async Task<(JsonObject Credential, bool Reused)> EnsureKeyAsync(string project, string app, string stage,
        string label, CancellationToken ct = default)
    {
        var id = KeyId(project, app, stage);
        var cached = Cache.Read(PlatformId)?["keys"]?[id] as JsonObject;
        if (cached is not null && IsReusable(cached, Now()))
        {
            var credId = cached["credentialId"]?.GetValue<string>();
            var check = await GetAsync($"{StagePath(project, app, stage)}/credentials/{Uri.EscapeDataString(credId ?? "")}",
                accept: [403, 404], ct: ct);
            if (check.Ok && check.Body?["state"]?.GetValue<string>() == "live")
                return (cached, true);
        }

        var resp = await CallAsync(HttpMethod.Post, $"{StagePath(project, app, stage)}/credentials",
            new JsonObject { ["label"] = label }, ct: ct);
        var cred = resp.Body as JsonObject
                   ?? throw new AiCliException(AiExit.Error, "The platform minted a key but sent no credential.");
        var key = cred["key"]?.GetValue<string>();
        if (string.IsNullOrEmpty(key))
            throw new AiCliException(AiExit.Error, "The platform minted a credential without a key.");

        var entry = new JsonObject
        {
            ["credentialId"] = cred["id"]?.GetValue<string>(),
            ["key"] = key,
            ["holder"] = cred["holder"]?.GetValue<string>() ?? "developer",
            ["createdAt"] = cred["createdAt"]?.GetValue<string>(),
            ["expiresAt"] = cred["expiresAt"]?.GetValue<string>(),
        };
        Cache.Update(PlatformId, doc =>
        {
            var keys = doc["keys"] as JsonObject ?? new JsonObject();
            doc["keys"] = keys;
            keys[id] = entry.DeepClone();
        });
        return (entry, false);
    }

    /// <summary>spec §8.8.1 "client reuse": until less than one third of the lifetime is left.</summary>
    public static bool IsReusable(JsonObject cached, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(cached["key"]?.GetValue<string>())) return false;
        var created = ParseTime(cached["createdAt"]);
        var expires = ParseTime(cached["expiresAt"]);
        if (created is null || expires is null) return false;
        var lifetime = expires.Value - created.Value;
        return expires.Value - now > lifetime / 3;
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────────

    public static DateTimeOffset? ParseTime(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) &&
           DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
               System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToUniversalTime()
            : null;

    public static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary><c>aip_k7Lw…w2fQ</c>: the first 8 characters and the last 4.</summary>
    public static string Mask(string? key)
        => string.IsNullOrEmpty(key) ? "" : key.Length <= 12 ? key[..Math.Min(4, key.Length)] + "…" : key[..8] + "…" + key[^4..];
}
