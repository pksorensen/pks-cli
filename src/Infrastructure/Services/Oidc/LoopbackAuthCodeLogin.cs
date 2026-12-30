using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PKS.Infrastructure.Services.Oidc;

public sealed class LoopbackAuthCodeLogin(HttpClient http) : ILoopbackAuthCodeLogin
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// Long enough for a login that needs a password manager and an MFA prompt,
    /// short enough that a forgotten terminal frees the port the same morning.
    private static readonly TimeSpan WaitForCallback = TimeSpan.FromMinutes(5);

    /// <summary>How the address reaches a browser. Tests replace it, so they never open a real one.</summary>
    internal Action<string> OpenBrowser { get; init; } = TryOpenBrowser;

    public async Task<OidcLoginResult> LoginAsync(LoopbackLoginRequest request, CancellationToken ct = default)
    {
        var endpoints = request.Endpoints;
        if (string.IsNullOrEmpty(endpoints.AuthorizationEndpoint))
            return OidcLoginResult.Failed("This identity provider published no authorization endpoint.");
        if (!TryStartQuery(endpoints.AuthorizationEndpoint, out var start))
            return OidcLoginResult.Failed("This identity provider published an authorization endpoint that already fills in this request.");

        // The redirect_uri has to be spelled exactly as the metadata document
        // spells it, so it is built without a trailing slash even though the
        // HttpListener prefix needs one.
        var candidates = request.RedirectUris is { } exact
            ? exact.Where(u => LoopbackLoginRequest.TryParseLoopback(u, out _, out _)).ToList()
            : request.RedirectPorts.Select(p => $"http://{request.RedirectHost}:{p}{request.RedirectPath}").ToList();

        using var listener = Listen(request, candidates, out var redirect);
        if (listener is null)
            return OidcLoginResult.Failed(request.RedirectUris is null
                ? $"None of the loopback ports {string.Join(", ", request.RedirectPorts)} could be bound."
                : $"None of the loopback addresses {string.Join(", ", candidates)} could be bound.");
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var authorizeUrl = new StringBuilder(start)
            .Append("response_type=code")
            .Append("&client_id=").Append(Uri.EscapeDataString(request.ClientId))
            .Append("&redirect_uri=").Append(Uri.EscapeDataString(redirect))
            .Append("&state=").Append(state)
            .Append("&code_challenge=").Append(challenge)
            .Append("&code_challenge_method=S256");
        // Left out, the server applies its default (RFC 6749 §3.3). An empty one is not the same.
        if (!string.IsNullOrEmpty(request.Scope))
            authorizeUrl.Append("&scope=").Append(Uri.EscapeDataString(request.Scope));
        if (!string.IsNullOrEmpty(request.Resource))
            authorizeUrl.Append("&resource=").Append(Uri.EscapeDataString(request.Resource));

        var url = authorizeUrl.ToString();
        request.OnAuthorizeUrl(url);
        OpenBrowser(url);

        HttpListenerContext ctx;
        try
        {
            ctx = await listener.GetContextAsync().WaitAsync(WaitForCallback, ct);
        }
        catch (TimeoutException)
        {
            return OidcLoginResult.Failed("Timed out waiting for the browser to come back.");
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            return OidcLoginResult.Failed("The loopback listener stopped before the browser answered.");
        }

        var code = ctx.Request.QueryString["code"];
        var returnedState = ctx.Request.QueryString["state"];
        var error = ctx.Request.QueryString["error"];
        var description = ctx.Request.QueryString["error_description"];
        var iss = ctx.Request.QueryString["iss"];
        var otherIssuer = request.ExpectedIssuer is { } expected && iss is not null && iss != expected;
        var namesNoIssuer = request.ExpectedIssuer is not null && iss is null && endpoints.SendsIssuer;
        var ok = error is null && !string.IsNullOrEmpty(code) && returnedState == state && !otherIssuer && !namesNoIssuer;

        // Answer the browser before anything else can throw: a tab that hangs
        // on a dead socket is how a successful login looks like a failed one.
        await RespondAsync(ctx, ok, error);

        // Before the error as well: another server's error says nothing about this sign-in.
        if (otherIssuer)
            return OidcLoginResult.Failed($"you signed in at {(iss == "" ? "a service that gave no name" : iss)}, but this sign-in was for {request.ExpectedIssuer}. I sent the result to nobody.");

        if (error is not null)
            return OidcLoginResult.Failed(string.IsNullOrEmpty(description) ? error : $"{error}: {description}");
        if (string.IsNullOrEmpty(code)) return OidcLoginResult.Failed("The provider returned no authorization code.");

        // A mismatched state is the one case worth naming precisely: it means
        // the callback did not come from the request we started.
        if (returnedState != state) return OidcLoginResult.Failed("state mismatch — the callback was not ours.");
        if (namesNoIssuer)
            return OidcLoginResult.Failed($"the answer does not say which service it came from, and {request.ExpectedIssuer} says that its answers do. I sent the result to nobody.");

        var fields = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code!),
            new("redirect_uri", redirect),
            new("client_id", request.ClientId),
            new("code_verifier", verifier),
        };
        if (!string.IsNullOrEmpty(request.Resource)) fields.Add(new("resource", request.Resource));
        if (request.SendScopeWithCode && !string.IsNullOrEmpty(request.Scope)) fields.Add(new("scope", request.Scope));

        try
        {
            using var resp = await http.PostAsync(endpoints.TokenEndpoint, new FormUrlEncodedContent(fields), ct);
            var body = await JsonBody.ReadAsync(resp.Content, ct);
            if (!resp.IsSuccessStatusCode) return OidcLoginResult.Failed(ErrorOf(body));

            var token = JsonSerializer.Deserialize<TokenDto>(body, Json);
            if (token is null || string.IsNullOrEmpty(token.AccessToken))
                return OidcLoginResult.Failed("The token endpoint answered without an access token.");

            return new OidcLoginResult(
                token.AccessToken,
                token.RefreshToken,
                token.IdToken,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + token.ExpiresIn,
                null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            return OidcLoginResult.Failed(ex.Message);
        }
    }

    private static readonly string[] OurParameters =
    [
        "response_type", "client_id", "redirect_uri", "scope", "state", "code_challenge", "code_challenge_method", "resource",
    ];

    /// <summary>
    /// The endpoint with <c>?</c> or <c>&amp;</c> after it. RFC 6749 §3.1 lets it have a query, which has
    /// to be kept, and forbids a parameter twice. One of ours in there would be somebody else's answer
    /// beside ours, and the server picks.
    /// </summary>
    private static bool TryStartQuery(string endpoint, out string start)
    {
        start = "";
        if (endpoint.Contains('#')) return false;

        var at = endpoint.IndexOf('?');
        if (at < 0)
        {
            start = endpoint + "?";

            return true;
        }

        var query = endpoint[(at + 1)..];
        if (System.Web.HttpUtility.ParseQueryString(query).AllKeys.Any(k => OurParameters.Contains(k, StringComparer.OrdinalIgnoreCase)))
            return false;

        start = query.Length == 0 || query.EndsWith('&') ? endpoint : endpoint + "&";

        return true;
    }

    /// Binds the first address that is free. Returns null when none are — which is
    /// a real outcome on a machine already running another copy of this login.
    private static HttpListener? Listen(LoopbackLoginRequest request, IReadOnlyList<string> candidates, out string bound)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var (host, port) = (request.RedirectHost, request.RedirectUris is null ? request.RedirectPorts[i] : 0);
            if (request.RedirectUris is not null) LoopbackLoginRequest.TryParseLoopback(candidates[i], out host, out port);

            var listener = new HttpListener();
            // The whole loopback root, not just the callback path: HttpListener
            // matches prefixes by path segment, so a prefix of `/callback/`
            // would not match a request for `/callback`.
            foreach (var prefix in ListenPrefixes(host, port))
                listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                bound = candidates[i];

                return listener;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        bound = "";

        return null;
    }

    /// <summary>
    /// What to bind for a given redirect host.
    ///
    /// <para>
    /// For <c>localhost</c> this listens on **both** loopback literals as well, and that is not
    /// belt-and-braces. On a dual-stack host <c>localhost</c> resolves to <c>::1</c> first, so a
    /// browser sent to <c>http://localhost:51789/callback</c> connects over IPv6 while a listener
    /// bound only to <c>127.0.0.1</c> hears nothing. The login then hangs until it times out, with
    /// the authorization server, the browser and the CLI all behaving correctly — which is a
    /// miserable thing to debug.
    /// </para>
    ///
    /// <para>
    /// The literal <c>[::1]</c> is for Windows only. .NET's own listener on Linux and macOS refuses it
    /// ("Invalid port in prefix"), with or without IPv6, and one refused prefix stops them all. There
    /// the name <c>localhost</c> binds the first address it resolves to, which is the one the browser
    /// tries first, and <c>127.0.0.1</c> is the one it falls back to.
    /// </para>
    /// </summary>
    private static IEnumerable<string> ListenPrefixes(string host, int port)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return OperatingSystem.IsWindows() && HasIpv6Loopback()
                ? [$"http://localhost:{port}/", $"http://127.0.0.1:{port}/", $"http://[::1]:{port}/"]
                : [$"http://localhost:{port}/", $"http://127.0.0.1:{port}/"];

        return [$"http://{host}:{port}/"];
    }

    /// <summary>
    /// Where IPv6 is switched off, as in many containers, <c>[::1]</c> cannot be bound at all, and one
    /// prefix that cannot be bound stops the whole listener. The browser cannot get there either.
    /// </summary>
    private static bool HasIpv6Loopback()
    {
        try
        {
            using var probe = new TcpListener(IPAddress.IPv6Loopback, 0);
            probe.Start();

            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task RespondAsync(HttpListenerContext ctx, bool ok, string? error)
    {
        var message = ok
            ? "You're signed in. Close this tab and go back to the terminal."
            : $"Sign-in failed{(error is null ? "" : $": {WebUtility.HtmlEncode(error)}")}. Go back to the terminal.";
        var html =
            "<!doctype html><meta charset=utf-8><title>pks-cli</title>" +
            "<body style=\"font-family:system-ui;background:#0b0b0c;color:#ededef;text-align:center;padding-top:15vh\">" +
            $"<h2 style=\"color:#f87f2e\">pks-cli</h2><p>{message}</p>";
        var buf = Encoding.UTF8.GetBytes(html);

        try
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            await ctx.Response.OutputStream.WriteAsync(buf);
            ctx.Response.Close();
        }
        catch (HttpListenerException) { /* the browser gave up first; the code is still good */ }
    }

    private static string ErrorOf(string body)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<ErrorDto>(body, Json);
            if (dto?.Error is { Length: > 0 } e)
                return dto.ErrorDescription is { Length: > 0 } d ? $"{e}: {d}" : e;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* not JSON — show what came back */ }

        return body.Length > 300 ? body[..300] : body;
    }

    internal static void TryOpenBrowser(string url)
    {
        try
        {
            var browser = Environment.GetEnvironmentVariable("BROWSER");
            var (exe, args) = OperatingSystem.IsWindows() ? ("cmd", $"/c start \"\" \"{url}\"")
                : !string.IsNullOrEmpty(browser) ? (browser!, url)
                : OperatingSystem.IsMacOS() ? ("open", url)
                : ("xdg-open", url);

            Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
        }
        catch { /* headless — the printed URL is the fallback */ }
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class TokenDto
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("id_token")] public string? IdToken { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }

    private sealed class ErrorDto
    {
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }
}
