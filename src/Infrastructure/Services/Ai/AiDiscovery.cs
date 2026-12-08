using System.Text.Json;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>The members of an ai-platform/1 discovery document (spec §6.2) that pks reads.</summary>
public sealed record AiDiscoveryDocument(
    string PlatformId,
    string Name,
    string? Portal,
    string Issuer,
    bool Brokered,
    string ClientId,
    string Audience,
    string Resource,
    string DevelopScope,
    IReadOnlyDictionary<string, string> Scopes,
    string LoginHint,
    string ControlPlaneUrl,
    string? OpenAiBaseUrl,
    string? AnthropicBaseUrl,
    string? BrokeredDeviceEndpoint,
    string? BrokeredTokenEndpoint,
    JsonObject Raw)
{
    /// <summary>The protocol name of a granted scope value ("ai.develop" → "develop").</summary>
    public string ScopeName(string scopeValue)
        => Scopes.FirstOrDefault(kv => kv.Value == scopeValue).Key ?? scopeValue;

    /// <summary>The vendor member <c>extensions.agentics</c>, or null when the platform has none.</summary>
    public JsonObject? Agentics => (Raw["extensions"] as JsonObject)?["agentics"] as JsonObject;

    /// <summary>
    /// True when <c>extensions.agentics.endpoints</c> lists <paramref name="endpoint"/> exactly
    /// (templates as written there, e.g. <c>projects/{p}/pipeline</c>). Every extension feature is
    /// gated on this; an unlisted one is never called.
    /// </summary>
    public bool HasExtension(string endpoint)
        => ExtensionPrefix is not null
           && Agentics?["endpoints"] is JsonArray a
           && a.Any(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s == endpoint);

    /// <summary>
    /// <c>extensions.agentics.prefix</c> as a path on the platform's own origin ("/x/agentics"), or
    /// null when missing or pointing anywhere else (a token is sent there).
    /// </summary>
    public string? ExtensionPrefix
    {
        get
        {
            if (Agentics?["prefix"] is not JsonValue v || !v.TryGetValue<string>(out var p) || string.IsNullOrWhiteSpace(p)) return null;
            if (p.StartsWith('/') && !p.StartsWith("//", StringComparison.Ordinal)) return p.TrimEnd('/');
            return null;
        }
    }

    /// <summary><c>{platform}{prefix}/{path}</c>, or null without extensions.</summary>
    public string? ExtensionUrl(string path)
        => ExtensionPrefix is { } prefix ? PlatformId + prefix + "/" + path.TrimStart('/') : null;

    /// <summary>
    /// The MCP server the platform offers through its extension (P§3 <c>extensions.agentics.mcp</c>):
    /// only when <c>mcp</c> is listed and the URL is on the platform's own origin.
    /// </summary>
    public (string Name, string Url)? Mcp
    {
        get
        {
            if (!HasExtension("mcp")) return null;
            var m = Agentics?["mcp"] as JsonObject ?? new JsonObject();
            var url = m["url"] is JsonValue u && u.TryGetValue<string>(out var us) ? us : ExtensionUrl("mcp");
            if (url is null || !AiPlatformUrl.IsSameOrigin(url, PlatformId)) return null;
            var name = m["serverName"] is JsonValue n && n.TryGetValue<string>(out var ns) && AiSlug.IsValidId(ns) ? ns : "home";
            return (name, url);
        }
    }
}

/// <summary>
/// Fetches <c>/.well-known/ai-platform</c> and applies the client rules of
/// spec §6.4 rules 1–3. Rule 4 (issuer metadata) is the caller's, through <c>IOidcDiscovery</c>.
/// </summary>
public sealed class AiDiscovery(HttpClient http)
{
    public async Task<AiDiscoveryDocument> FetchAsync(string canonicalPlatformId, CancellationToken ct = default)
    {
        var url = canonicalPlatformId + "/.well-known/ai-platform";
        string body;
        try
        {
            using var resp = await http.GetAsync(url, ct);
            // §6.1: a redirect of discovery is never followed (the client does not auto-redirect),
            // and any 3xx is a refusal that names where it pointed.
            if ((int)resp.StatusCode is >= 300 and < 400)
                throw new AiCliException(AiExit.Error,
                    $"Refusing {canonicalPlatformId}: GET /.well-known/ai-platform redirected to '{resp.Headers.Location}'. Discovery is not followed through a redirect.");
            body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new AiCliException(AiExit.Error,
                    $"{canonicalPlatformId} is not an AI platform: GET /.well-known/ai-platform answered {(int)resp.StatusCode}.");
        }
        catch (HttpRequestException ex)
        {
            throw new AiCliException(AiExit.Error, $"Cannot reach {canonicalPlatformId}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiCliException(AiExit.Error, $"Cannot reach {canonicalPlatformId}: timed out.");
        }

        JsonObject doc;
        try
        {
            doc = JsonNode.Parse(body) as JsonObject
                  ?? throw new AiCliException(AiExit.Error, "The discovery document is not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new AiCliException(AiExit.Error, $"The discovery document is not JSON: {ex.Message}");
        }

        return Parse(canonicalPlatformId, doc);
    }

    /// <summary>Validation separated from IO so the origin rules are testable on their own.</summary>
    public static AiDiscoveryDocument Parse(string canonicalPlatformId, JsonObject doc)
    {
        var contract = Str(doc["contract"]) ?? "";
        if (!contract.StartsWith("ai-platform/", StringComparison.Ordinal))
            throw Refuse($"it does not declare an ai-platform contract (got '{contract}')");
        var major = contract["ai-platform/".Length..].Split('.')[0];
        if (major != "1")
            throw Refuse($"it speaks {contract}, and this pks speaks ai-platform/1");

        var platform = doc["platform"] as JsonObject ?? throw Refuse("it has no platform member");
        var platformId = Str(platform["id"]);
        // Rule 1: platform.id must be the canonical form of the origin that was fetched.
        if (platformId != canonicalPlatformId)
            throw Refuse($"platform.id is '{platformId}', but the document was fetched from {canonicalPlatformId}");

        var conformance = Str(doc["conformance"]);
        var auth = doc["auth"] as JsonObject ?? throw Refuse(
            $"this platform is {conformance ?? "not 'platform'"} conformance (no sign-in); pks ai supports 'platform' only in this release");
        var cp = doc["controlPlane"] as JsonObject ?? throw Refuse("it has no controlPlane member");
        var inference = doc["inference"] as JsonObject;

        var issuer = Str(auth["issuer"]) ?? throw Refuse("auth.issuer is missing");
        var brokered = auth["brokered"] is JsonValue b && b.TryGetValue<bool>(out var bv) && bv;
        var clientId = Str(auth["clientId"]) ?? throw Refuse("auth.clientId is missing");
        var audience = Str(auth["audience"]) ?? throw Refuse("auth.audience is missing");
        // §6.3: auth.resource MUST equal platform.id; §6.4 rule 5 then always sends the fetched origin.
        if (Str(auth["resource"]) is { } statedResource && AiPlatformUrl.Canonicalize(statedResource) != platformId)
            throw Refuse($"auth.resource is '{statedResource}', not platform.id {platformId}");
        var resource = platformId;

        var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (auth["scopes"] is JsonObject so)
            foreach (var (k, v) in so)
                if (Str(v) is { } sv) scopes[k] = sv;
        var develop = scopes.GetValueOrDefault("develop") ?? throw Refuse("auth.scopes.develop is missing");

        var login = Str((auth["cli"] as JsonObject)?["login"]) ?? $"pks ai login {platformId}";

        var controlPlane = Str(cp["url"]) ?? throw Refuse("controlPlane.url is missing");
        var openai = Str((inference?["openai"] as JsonObject)?["baseUrl"]);
        var anthropic = Str((inference?["anthropic"] as JsonObject)?["baseUrl"]);

        // Rule 3: everything a token or key is sent to must be on the platform's own origin.
        foreach (var (what, value) in new[]
                 {
                     ("controlPlane.url", (string?)controlPlane),
                     ("inference.openai.baseUrl", openai),
                     ("inference.anthropic.baseUrl", anthropic),
                 })
        {
            if (value is not null && !AiPlatformUrl.IsSameOrigin(value, platformId))
                throw Refuse($"{what} ({value}) is not on {platformId}");
        }

        if (Str((auth["tokenExchange"] as JsonObject)?["endpoint"]) is { } tx && !AiPlatformUrl.IsSameOrigin(tx, platformId))
            throw Refuse($"auth.tokenExchange.endpoint ({tx}) is not on {platformId}");

        string? brokeredDevice = null, brokeredToken = null;
        if (brokered)
        {
            brokeredDevice = Str(auth["deviceAuthorizationEndpoint"]) ?? throw Refuse("auth.brokered is true but auth.deviceAuthorizationEndpoint is missing");
            brokeredToken = Str(auth["tokenEndpoint"]) ?? throw Refuse("auth.brokered is true but auth.tokenEndpoint is missing");
            foreach (var (key, ep) in new[] { ("deviceAuthorizationEndpoint", brokeredDevice), ("tokenEndpoint", brokeredToken) })
                if (!AiPlatformUrl.IsSameOrigin(ep, platformId))
                    throw Refuse($"auth.{key} ({ep}) is not on {platformId}");
        }

        return new AiDiscoveryDocument(
            platformId,
            Str(platform["name"]) ?? platformId,
            Str(platform["portal"]),
            issuer.TrimEnd('/'),
            brokered,
            clientId,
            audience,
            resource,
            develop,
            scopes,
            login,
            controlPlane.TrimEnd('/'),
            openai?.TrimEnd('/'),
            anthropic?.TrimEnd('/'),
            brokeredDevice,
            brokeredToken,
            doc);
    }

    private static AiCliException Refuse(string why)
        => new(AiExit.Error, $"Refusing this platform's discovery document: {why}.");

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}
