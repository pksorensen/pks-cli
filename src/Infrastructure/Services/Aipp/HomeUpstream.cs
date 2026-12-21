using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Aipp;

/// <summary>
/// Home, which publishes no agent-setup document yet, described here by hand.
///
/// <para>
/// Moved from pks-agent-notch (<c>Adapters.cs</c>, <c>HomeAdapter.cs</c>), where it was proven against the
/// real one. It follows Home's own Codex installer: the client and tenant ids are read from the script
/// Home serves to anyone, the sign-in is a code with PKCE at Entra, and each customer has a key in
/// <c>Ocp-Apim-Subscription-Key</c>.
/// </para>
/// </summary>
public sealed partial class HomeUpstreamFactory(HttpClient http, ILoopbackAuthCodeLogin login, PlatformLoginStore logins)
{
    public const string Origin = "https://home.contextand.com";
    private const string SetupScript = "/downloads/Install-FoundryCodex.ps1";

    /// <summary>
    /// Only Home itself, and this machine for a local copy of it. The script decides which Entra
    /// application the person signs in to, so another host that served a copy of it would be handed a
    /// token for Home.
    /// </summary>
    public static bool Handles(string origin)
        => string.Equals(origin, Origin, StringComparison.OrdinalIgnoreCase)
           || (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback);

    public async Task<IAippUpstream> ConnectAsync(
        string origin, bool forceLogin, AgentSetupCallbacks callbacks, CancellationToken ct = default)
    {
        if (!Handles(origin)) throw new AippException($"{origin} is not Home.");

        var upstream = new HomeUpstream(http, login, logins, origin, await ReadIdsAsync(origin, ct), callbacks);
        await upstream.LoadAsync(forceLogin, ct);

        return upstream;
    }

    private async Task<HomeIds> ReadIdsAsync(string origin, CancellationToken ct)
    {
        string script;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await http.GetAsync(origin + SetupScript, limit.Token);
            if (!response.IsSuccessStatusCode)
                throw new AippException($"{origin} publishes no agent setup, and its own setup script answered {(int)response.StatusCode}, so I do not know where to sign in.");
            script = await response.Content.ReadAsStringAsync(limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new AippException($"I cannot reach {origin}: {ex.Message}");
        }

        if (Assigned(script, "clientId") is not { } client || Assigned(script, "tenantId") is not { } tenant)
            throw new AippException($"{origin}{SetupScript} no longer says which application to sign in to.");

        // A demo of Home stands in for Entra at its own address, and its script says so.
        var authority = script.Contains("login.microsoftonline.com/$tenantId", StringComparison.Ordinal)
            ? $"https://login.microsoftonline.com/{tenant}"
            : $"{origin}/_tenant/{tenant}";

        return new HomeIds(client, authority);
    }

    /// <summary>One <c>$name = 'guid'</c> on a line of its own, so a comment or a here-string is no match.</summary>
    internal static string? Assigned(string script, string name)
        => Assignment().Matches(script).FirstOrDefault(m => m.Groups[1].Value == name)?.Groups[2].Value;

    [GeneratedRegex(@"^[ \t]*\$(\w+)[ \t]*=[ \t]*'([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})'[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex Assignment();
}

internal sealed record HomeIds(string ClientId, string Authority)
{
    public string Scope => $"api://{ClientId}/access offline_access";
}

internal sealed class HomeUpstream(
    HttpClient http, ILoopbackAuthCodeLogin login, PlatformLoginStore logins, string origin, HomeIds ids, AgentSetupCallbacks callbacks)
    : IAippUpstream
{
    private const string KeyHeader = "Ocp-Apim-Subscription-Key";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _subscriptions = new(StringComparer.Ordinal);
    private SecretValue _token;
    private SecretValue _refresh;

    public string Origin => origin;
    public IReadOnlyList<AippProject> Projects { get; private set; } = [];

    // ---- what the person may use ----

    public async Task LoadAsync(bool forceLogin, CancellationToken ct)
    {
        var fresh = await EnsureTokenAsync(forceLogin, ct);
        var (status, body) = await GetAsync("/api/v1/foundry/gateway/me/access", ct);
        if (status == HttpStatusCode.Unauthorized && !fresh)
        {
            if (!await RenewAsync(ct)) await SignInAsync(ct);
            (status, body) = await GetAsync("/api/v1/foundry/gateway/me/access", ct);
        }

        var access = Read<List<Access>>(status, body, "your customers");
        var (policyStatus, policyBody) = await GetAsync("/api/v1/foundry/tool-policies", ct);
        var policies = policyStatus == HttpStatusCode.OK ? Read<List<Policy>>(policyStatus, policyBody, "the model policies") : [];

        var projects = new List<AippProject>();
        foreach (var a in access)
        {
            if (a is not { CustomerId.Length: > 0, BusinessLine.Length: > 0, SubscriptionId.Length: > 0, GatewayBaseUrl.Length: > 0 }
                || string.Equals(a.State, "Suspended", StringComparison.OrdinalIgnoreCase)
                || !AiPlatformUrl.IsAllowedScheme(a.GatewayBaseUrl)) continue;

            var policy = policies.FirstOrDefault(p => string.Equals(p.BusinessLine, a.BusinessLine, StringComparison.OrdinalIgnoreCase));
            // Other formats are at another address of the gateway. What Codex can or should use is not asked
            // here: an app may well want a model that only speaks chat completions.
            var offered = (a.Models ?? [])
                .Where(m => string.Equals(m.Format, "OpenAI", StringComparison.OrdinalIgnoreCase) && m.GatewayName is { Length: > 0 })
                .DistinctBy(m => m.GatewayName, StringComparer.OrdinalIgnoreCase).OrderBy(m => m.GatewayName, StringComparer.Ordinal).ToList();
            if (offered.Count == 0) continue;

            // For the default it does help: a model Codex can use answers a chat too, and an embedding model does not.
            var standard = offered.FirstOrDefault(m => string.Equals(m.GatewayName, policy?.CodexDefaultModel, StringComparison.OrdinalIgnoreCase))
                ?? offered.FirstOrDefault(m => m.ResponsesApi && policy?.CodexHiddenModels?.Contains(m.GatewayName, StringComparer.OrdinalIgnoreCase) != true)
                ?? offered[0];

            // A customer has one key for each initiative. The plain id is the default one, as in Home's installer.
            var isDefault = string.IsNullOrWhiteSpace(a.InitiativeCode) || string.Equals(a.InitiativeCode, "default", StringComparison.OrdinalIgnoreCase);
            var id = isDefault ? a.CustomerId : $"{a.CustomerId}--{a.InitiativeCode}";
            if (!_subscriptions.TryAdd(id, a.SubscriptionId)) continue;

            var name = a.CustomerDisplayName ?? a.CustomerId;
            projects.Add(new AippProject(
                id,
                string.IsNullOrWhiteSpace(a.InitiativeName) ? name : $"{name} ({a.InitiativeName})",
                a.BusinessLine,
                // The business line is part of the address: a key works on its own line only.
                $"{a.GatewayBaseUrl.TrimEnd('/')}/{a.BusinessLine}/openai/v1",
                KeyHeader,
                offered.Select(m => m.GatewayName!).ToList(),
                standard.GatewayName));
        }

        Projects = projects;
    }

    public async Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = $"/api/v1/foundry/gateway/me/access/{Uri.EscapeDataString(_subscriptions[project.Id])}/key";
            var (status, body) = await GetAsync(path, ct);
            if (status == HttpStatusCode.Unauthorized)
            {
                if (!await RenewAsync(ct))
                    throw new AippException($"Your sign-in to {origin} has run out. Stop pks and start it again to sign in.");
                (status, body) = await GetAsync(path, ct);
            }

            var key = Read<Key>(status, body, $"the key for {project.DisplayName}");
            var value = SecretValue.From(string.IsNullOrWhiteSpace(key.PrimaryKey) ? key.Value : key.PrimaryKey);

            return value.HasValue ? value : throw new AippException($"{origin} gave an empty key for {project.DisplayName}.");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---- the sign-in ----

    /// <returns>True when it was signed in or renewed just now, so that a refusal is not about its age.</returns>
    private async Task<bool> EnsureTokenAsync(bool forceLogin, CancellationToken ct)
    {
        var kept = forceLogin ? null : logins.LoadLogin(origin);

        // One for another application or tenant is not ours to send.
        if (kept is not null && kept.Issuer == ids.Authority && kept.ClientId == ids.ClientId)
        {
            (_token, _refresh) = (kept.AccessToken, kept.RefreshToken);
            if (kept.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return false;
            if (await RenewAsync(ct)) return true;
        }

        await SignInAsync(ct);

        return true;
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        var endpoints = new OidcEndpoints(ids.Authority, $"{ids.Authority}/oauth2/v2.0/token", null, $"{ids.Authority}/oauth2/v2.0/authorize");
        var answer = await login.LoginAsync(new LoopbackLoginRequest(
            endpoints, ids.ClientId, ids.Scope, Resource: null, RedirectPorts: [], RedirectPath: "",
            url => callbacks.OnSignIn(new AgentSetupSignIn(new Uri(ids.Authority).Host, ids.Scope.Split(' '), url)))
        {
            // Entra takes any port on a registered http://localhost, and wants no path after it.
            RedirectUris = [$"http://localhost:{FreePort()}"],
            SendScopeWithCode = true,
        }, ct);
        if (!answer.Ok) throw new AippException($"The sign-in did not succeed: {answer.Error}");

        Keep(answer.AccessToken!, answer.RefreshToken, DateTimeOffset.FromUnixTimeSeconds(answer.ExpiresAtUnix));
    }

    /// <summary>A new token without a browser. False when the platform wants the person again.</summary>
    private async Task<bool> RenewAsync(CancellationToken ct)
    {
        if (!_refresh.HasValue) return false;
        try
        {
            using var response = await http.PostAsync($"{ids.Authority}/oauth2/v2.0/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = ids.ClientId,
                ["refresh_token"] = _refresh.Reveal()!,
                ["scope"] = ids.Scope,
            }), ct);
            if (!response.IsSuccessStatusCode) return false;

            var token = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(ct));
            if (!token.TryGetProperty("access_token", out var access) || access.GetString() is not { Length: > 0 } value) return false;

            var lifetime = token.TryGetProperty("expires_in", out var seconds) && seconds.TryGetInt32(out var s) ? s : 0;
            // Entra gives a new refresh token each time. Without one, the old still stands.
            var next = token.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            Keep(value, next ?? _refresh.Reveal(), DateTimeOffset.UtcNow.AddSeconds(lifetime));

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private void Keep(string token, string? refresh, DateTimeOffset expires)
    {
        (_token, _refresh) = (SecretValue.From(token), SecretValue.From(refresh));
        logins.SaveLogin(origin, new PlatformLogin(ids.Authority, ids.ClientId, _token, _refresh, expires));
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();

        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    // ---- requests to Home ----

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token.Reveal());
        try
        {
            using var response = await http.SendAsync(request, ct);

            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new AippException($"I cannot reach {origin}: {ex.Message}");
        }
    }

    /// <summary>The body is never shown: it can name the person or hold a key.</summary>
    private T Read<T>(HttpStatusCode status, string body, string what) where T : class
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AippException($"{origin} did not let you read {what} ({(int)status}).");
        if (status != HttpStatusCode.OK) throw new AippException($"{origin} answered {(int)status} when I asked for {what}.");

        try
        {
            return JsonSerializer.Deserialize<T>(body, Json) ?? throw new AippException($"{origin} gave no answer about {what}.");
        }
        catch (JsonException)
        {
            throw new AippException($"I cannot read what {origin} answered about {what}.");
        }
    }

    private sealed record Access(
        string? CustomerId, string? CustomerDisplayName, string? BusinessLine, string? SubscriptionId, string? GatewayBaseUrl,
        string? InitiativeCode, string? InitiativeName, string? State, List<Model>? Models);

    private sealed record Model(string? GatewayName, string? Format, bool ResponsesApi);

    private sealed record Policy(string? BusinessLine, string? CodexDefaultModel, List<string>? CodexHiddenModels);

    private sealed record Key(string? PrimaryKey, [property: System.Text.Json.Serialization.JsonPropertyName("key")] string? Value);
}
