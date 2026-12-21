using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Oidc;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// Platforms and their sign-in service, in memory. Every request is kept, with its token, so a test
/// can say where a token went and not only what the client answered.
/// </summary>
internal sealed class AspTestPlatform : HttpMessageHandler
{
    public const string Good = "https://good.test";
    public const string Issuer = "https://login.test/realms/r";

    public sealed record Seen(string Method, string Url, string? Token, string Body);

    public List<Seen> Requests { get; } = [];

    /// <summary>Answers by <c>METHOD url</c>. A test replaces the ones it is about.</summary>
    public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);

    public string? RefreshAnswer { get; set; }

    public int Minted { get; private set; }

    public AspTestPlatform()
    {
        On("GET", $"{Issuer}/.well-known/openid-configuration", () => Json($$"""
            {"issuer":"{{Issuer}}","token_endpoint":"{{Issuer}}/token","authorization_endpoint":"{{Issuer}}/auth"}
            """));
        On("POST", $"{Issuer}/token", () => RefreshAnswer is null
            ? Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest)
            : Json(RefreshAnswer));
        Serve(Good);
    }

    public void On(string method, string url, Func<HttpResponseMessage> answer) => Routes[$"{method} {url}"] = answer;

    public void Json(string url, string body, HttpStatusCode status = HttpStatusCode.OK) => On("GET", url, () => Json(body, status));

    /// <summary>A platform on <paramref name="origin"/> that follows the protocol.</summary>
    public void Serve(string origin, string sourceId = "example", string? clientId = "agent-setup",
        string? redirects = """["http://127.0.0.1:51789/callback"]""", string scopes = """["profiles.read","offline_access"]""",
        params string[] profiles)
    {
        Json($"{origin}/.well-known/agent-setup", $$"""
            {"v":1,"platform":{"name":"Example"},"tools":["codex"],"profiles":"{{origin}}/asp/profiles",
             "authorization":"{{origin}}/.well-known/oauth-protected-resource"{{(redirects is null ? "" : ",\"loopback_redirect_uris\":" + redirects)}}}
            """);
        Json($"{origin}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{origin}}/asp","authorization_servers":["{{Issuer}}"],"scopes_supported":{{scopes}}
             {{(clientId is null ? "" : ",\"client_id\":\"" + clientId + "\"")}}}
            """);
        Profiles(origin, sourceId, profiles);
    }

    public void Profiles(string origin, string sourceId = "example", params string[] profiles)
        => Json($"{origin}/asp/profiles", ProfileList(origin, sourceId, profiles));

    public static string ProfileList(string origin, string sourceId, params string[] profiles) => $$"""
        {"v":1,"source":{"id":"{{sourceId}}","display_name":"Example Platform","origin":"{{origin}}"},
         "subject":{"handle":"a-person"},"profiles":[{{string.Join(",", profiles)}}]}
        """;

    /// <summary>A profile with one server the tool signs in to by itself. Nothing to fetch.</summary>
    public static string Context(string origin, string id) => $$"""
        {"id":"{{id}}","display_name":"{{id}} (example)","mcp_servers":[{"name":"project","url":"{{origin}}/{{id}}/mcp"}]}
        """;

    /// <summary>A profile with a model endpoint and a server, both behind one fetched credential.</summary>
    public static string WithProvider(string origin, string id, string? gateway = null, string? header = null,
        string? model = "model-a", bool credential = true, string label = "EXAMPLE_KEY")
    {
        var auth = new JsonObject { ["env_var"] = label };
        if (header is not null) auth["header"] = header;
        var profile = new JsonObject
        {
            ["id"] = id,
            ["display_name"] = $"{id} (example)",
            ["provider"] = new JsonObject
            {
                ["base_url"] = $"{gateway ?? origin}/openai/v1",
                ["wire_api"] = "responses",
                ["auth"] = auth,
            },
            ["mcp_servers"] = new JsonArray(new JsonObject
            {
                ["name"] = "tools",
                ["url"] = $"{origin}/{id}/mcp",
                ["auth"] = new JsonObject { ["env_var"] = label },
            }),
        };
        if (model is not null) profile["model"] = new JsonObject { ["default"] = model };
        if (credential) profile["credential"] = $"{origin}/asp/{id}/credential";

        return profile.ToJsonString();
    }

    /// <summary>Hands out <c>key-1</c>, <c>key-2</c> and so on.</summary>
    public void Mints(string origin, string id, TimeSpan? lifetime = null, Func<DateTimeOffset>? now = null)
        => On("POST", $"{origin}/asp/{id}/credential", () =>
        {
            Minted++;
            var expires = lifetime is { } l ? $",\"expires_at\":\"{(now?.Invoke() ?? DateTimeOffset.UtcNow) + l:O}\"" : "";

            return Json($$"""{"value":"key-{{Minted}}"{{expires}}}""");
        });

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage Problem(HttpStatusCode status, string detail, int? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(new JsonObject { ["detail"] = detail }.ToJsonString(), Encoding.UTF8, "application/problem+json"),
        };
        if (retryAfter is { } seconds) response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString());

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Requests.Add(new Seen(request.Method.Method, url, request.Headers.Authorization?.Parameter,
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));

        return Routes.TryGetValue($"{request.Method.Method} {url}", out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public IEnumerable<string> TokensSentTo(string origin)
        => Requests.Where(r => r.Url.StartsWith(origin, StringComparison.Ordinal)).Select(r => r.Token).OfType<string>();

    public int Count(string method, string url) => Requests.Count(r => r.Method == method && r.Url == url);

    public AgentSetupClient Client(PlatformLoginStore store, ILoopbackAuthCodeLogin login,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null)
        => new(new HttpClient(this, disposeHandler: false), new OidcDiscovery(new HttpClient(this, disposeHandler: false)), store, login)
        {
            Delay = delay ?? ((_, _) => Task.CompletedTask),
            Now = now ?? (() => DateTimeOffset.UtcNow),
        };
}

/// <summary>A browser sign-in that always works, unless a test queues another answer.</summary>
internal sealed class ScriptedLogin : ILoopbackAuthCodeLogin
{
    public List<LoopbackLoginRequest> Requests { get; } = [];

    public Queue<OidcLoginResult> Answers { get; } = new();

    public string? RefreshToken { get; set; }

    public Task<OidcLoginResult> LoginAsync(LoopbackLoginRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        request.OnAuthorizeUrl(request.Endpoints.AuthorizationEndpoint + "?scope=" + request.Scope);

        return Task.FromResult(Answers.TryDequeue(out var answer)
            ? answer
            : new OidcLoginResult($"token-{Requests.Count}", RefreshToken, null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), null));
    }
}
