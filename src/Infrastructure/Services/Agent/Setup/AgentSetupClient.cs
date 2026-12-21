using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Setup;

/// <summary>
/// Talks ASP to a platform: discovery, sign-in, profiles, credentials.
///
/// <para>
/// This type knows nothing about Codex or about files. It turns "a URL the reader typed" into
/// documents; <see cref="Codex.CodexProfileApplier"/> turns documents into file edits. The seam is
/// the whole point of the protocol, and keeping it here is what makes a second tool binding a new
/// file rather than a rewrite.
/// </para>
/// </summary>
public interface IAgentSetupClient
{
    /// <summary>Finds the service document from a bare origin, or says why there is none.</summary>
    Task<AgentSetupDiscovery> DiscoverAsync(string url, CancellationToken ct = default);

    /// <summary>
    /// Signs in if needed and returns the profile list. Show <see cref="AgentSetupDiscovery.ProfilesOrigin"/>
    /// to the person first: that is where their token goes.
    /// </summary>
    Task<AgentSetupProfilesResult> ProfilesAsync(
        AgentSetupDiscovery discovery, string tool, bool forceLogin, AgentSetupCallbacks callbacks, CancellationToken ct = default);

    /// <summary>
    /// Asks the platform for one profile's credential. It may create a new one each time, so look in
    /// <see cref="PlatformLoginStore"/> first. A value that expires is kept there.
    /// </summary>
    Task<AspCredentialResult> CredentialAsync(
        AgentSetupProfilesResult signedIn, AspProfile profile, AgentSetupCallbacks callbacks, CancellationToken ct = default);
}

/// <param name="Host">The host of the sign-in page that is about to open.</param>
/// <param name="Scopes">What is asked for there. Empty when the platform lists none, and the service decides.</param>
/// <param name="AuthorizeUrl">For the person to open when no browser does.</param>
public sealed record AgentSetupSignIn(string Host, IReadOnlyList<string> Scopes, string AuthorizeUrl);

/// <param name="OnSignIn">Called before a browser opens.</param>
/// <param name="OnNotice">Called when something takes a while.</param>
public sealed record AgentSetupCallbacks(Action<AgentSetupSignIn> OnSignIn, Action<string>? OnNotice = null);

/// <param name="Origin">What the person typed, as an origin.</param>
/// <param name="ProfilesOrigin">
/// The origin of <c>profiles</c>. The person's token goes there and nowhere else, and everything
/// stored about the platform is keyed on it.
/// </param>
/// <param name="Document">Null when the platform does not speak ASP.</param>
public sealed record AgentSetupDiscovery(
    string Origin,
    string? ProfilesOrigin,
    AspServiceDocument? Document,
    string? MetadataUrl,
    IReadOnlyList<string> Warnings,
    string? Error,
    bool Unreachable = false)
{
    public bool Ok => Error is null && Document is not null;

    public static AgentSetupDiscovery Failed(string origin, string error, bool unreachable = false)
        => new(origin, null, null, null, [], error, unreachable);
}

/// <param name="Unreachable">
/// Nothing answered. That says nothing about what the person may use, unlike an answer that is an
/// error, after which nothing may be started.
/// </param>
public sealed record AgentSetupProfilesResult(
    AspProfileList? List,
    AgentSetupSession? Session,
    IReadOnlyList<string> Warnings,
    string? Error,
    bool Unreachable = false)
{
    public bool Ok => Error is null && List is not null;
    public string? ProfilesOrigin => Session?.ProfilesOrigin;
    public string? Issuer => Session?.Issuer;
    public string? ClientId => Session?.ClientId;

    public static AgentSetupProfilesResult Failed(string error, bool unreachable = false) => new(null, null, [], error, unreachable);
}

/// <summary>One platform for the length of one command: who signs us in there, and the current token.</summary>
public sealed class AgentSetupSession
{
    public required string ProfilesOrigin { get; init; }
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public required string Resource { get; init; }
    public required IReadOnlyList<string> RedirectUris { get; init; }

    /// <summary>What the person connects to, which is what a message can tell them to type again.</summary>
    public required string ConnectOrigin { get; init; }

    internal SecretValue Token { get; set; }
    internal AgentSetupTokenSource TokenSource { get; set; }
}

/// <summary>
/// Where the token of this command came from, which decides what a 401 to it may still lead to.
/// </summary>
internal enum AgentSetupTokenSource
{
    /// <summary>From an earlier run: renew it, or sign in.</summary>
    Stored,

    /// <summary>
    /// Refreshed because the stored one was about to expire, before the platform had refused anything.
    /// The refresh token may be what is wrong, so one sign-in is left.
    /// </summary>
    RefreshedOnExpiry,

    /// <summary>Renewed after a 401, or signed in for just now. Another round would give the same answer.</summary>
    New,
}

public enum AspCredentialStatus
{
    Ready,

    /// <summary>403: this person may not have one, or not yet.</summary>
    Forbidden,

    /// <summary>404: the profile may have been withdrawn. Fetch the list again to find out.</summary>
    NotFound,

    Failed,
}

public sealed record AspCredentialResult(AspCredentialStatus Status, SecretValue Value, DateTimeOffset? ExpiresAt, string? Error)
{
    internal static AspCredentialResult Failed(string error, AspCredentialStatus status = AspCredentialStatus.Failed)
        => new(status, SecretValue.None, null, error);
}

public sealed partial class AgentSetupClient(
    HttpClient http,
    IOidcDiscovery discovery,
    PlatformLoginStore logins,
    ILoopbackAuthCodeLogin loopbackLogin) : IAgentSetupClient
{
    /// <summary>
    /// For the <see cref="HttpClient"/> this type gets. Redirects are off, because a handler that
    /// follows one does it with the request's headers and below anything checked here.
    /// </summary>
    public static HttpClientHandler CreateHandler() => new() { AllowAutoRedirect = false };

    /// <summary>A platform may create the credential when asked, and the protocol allows it a minute.</summary>
    private static readonly TimeSpan CredentialTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
    private const int MostRetries = 5;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// The rel URI keying our entry in <c>/.well-known/agentic-platform</c>.
    ///
    /// <para>
    /// <b>An identifier, not a location.</b> It stays byte-identical on every host that implements
    /// the service — a self-hosted platform at example.com still keys its entry with this exact
    /// string, exactly as a link relation or an RDF vocabulary would. The identifier lives in the
    /// specification's namespace rather than any platform's, so interpolating the host into the
    /// key matches nothing anywhere.
    /// </para>
    /// </summary>
    public const string RelUri = "https://agentsetupprotocol.com/rel/agent-setup/v1";

    /// <summary>
    /// The key agentics.dk published before the specification had a home of its own.
    ///
    /// <para>
    /// Tried after <see cref="RelUri"/>, because the rel URI is compared byte for byte and a
    /// platform that has not redeployed still advertises the old string. Reading both costs one
    /// dictionary lookup; dropping it strands every platform on the previous release.
    /// </para>
    /// </summary>
    public const string RelUriLegacy = "https://agentics.dk/rel/agent-setup/v1";

    /// <summary>
    /// Where the service document lives when the platform publishes no index.
    ///
    /// <para>
    /// Discovery is an optimisation, never a requirement — the same rule <c>pks brain push</c>
    /// follows. A platform that serves the setup API but no index still works, which is what makes
    /// it safe to stand the API up first and add the index entry later.
    /// </para>
    /// </summary>
    public const string DefaultPath = "/api/v1/setup";

    /// <summary>
    /// The path an RFC 8615 well-known address puts the service document at, and the first one
    /// tried when a platform publishes no index.
    ///
    /// <para>
    /// It matters that this is guessable: the fallback chain has to end somewhere a client can
    /// try on a host it knows nothing about, and the pre-move <see cref="DefaultPath"/> is not
    /// that — it is one platform's API layout, which a second implementer has no reason to copy.
    /// A platform may serve either or both; this platform serves both, and a new one needs only
    /// the well-known path.
    /// </para>
    /// </summary>
    public const string WellKnownPath = "/.well-known/agent-setup";

    // ---- discovery ----

    public async Task<AgentSetupDiscovery> DiscoverAsync(string url, CancellationToken ct = default)
    {
        var origin = NormalizeOrigin(url);
        if (origin is null) return AgentSetupDiscovery.Failed(url, $"'{url}' is not a URL I can use.");
        if (!AiPlatformUrl.IsAllowedScheme(origin))
            return AgentSetupDiscovery.Failed(origin, $"{origin} is http. Only https is allowed, except on this machine.");

        // The index is authoritative when there is one. Without it, the two documented paths in
        // order: the well-known address any client can guess, then the pre-move path, which a
        // platform standing still on an older layout may be the only thing serving.
        var fromIndex = await FromIndexAsync(origin, ct);
        var candidates = fromIndex is not null
            ? new[] { fromIndex }
            : new[] { origin + WellKnownPath, origin + DefaultPath };

        string? body = null;
        string? problem = null;
        var unreachable = false;
        foreach (var candidate in candidates)
        {
            (body, var why, var noAnswer) = await GetAnonymousAsync(candidate, onlyOrigin: null, ct);
            if (body is not null) break;

            // The first address says the most about what is wrong; the second is only a guess.
            problem ??= why;
            unreachable |= noAnswer;
        }

        if (body is null)
            return AgentSetupDiscovery.Failed(origin,
                $"{origin} does not publish an agent-setup service document "
                + $"(looked at {string.Join(" and ", candidates)})."
                + (problem is null ? "" : $" {problem}"), unreachable);

        try
        {
            var warnings = new List<string>();
            var doc = AspDocumentReader.ReadService(body, warnings);

            // Everything from here on is about this origin and not about the one that was typed.
            var profilesOrigin = OriginOf(doc.Profiles!);
            var metadataUrl = doc.Authorization ?? DerivedMetadataUrl(doc.Profiles!);
            if (!AiPlatformUrl.IsSameOrigin(metadataUrl, profilesOrigin))
                return AgentSetupDiscovery.Failed(origin,
                    $"{origin} sends your sign-in to {profilesOrigin}, but its `authorization` is on {OriginOf(metadataUrl)}. "
                    + "The two have to be on one origin, so I will not sign in.");

            return new AgentSetupDiscovery(origin, profilesOrigin, doc, metadataUrl, warnings, null);
        }
        catch (AspDocumentException ex)
        {
            return AgentSetupDiscovery.Failed(origin, $"I cannot use the service document of {origin}: {ex.Message}");
        }
    }

    /// <summary>Reads the platform index and pulls out our rel entry's href.</summary>
    private async Task<string?> FromIndexAsync(string origin, CancellationToken ct)
    {
        var (body, _, _) = await GetAnonymousAsync($"{origin}/.well-known/agentic-platform", onlyOrigin: null, ct);
        if (body is null) return null;

        // GetAnonymousAsync has parsed it, so what is left to go wrong is one string.
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || !json.RootElement.TryGetProperty("services", out var services)
            || services.ValueKind != JsonValueKind.Object) return null;

        // Current key first, then the pre-agentsetupprotocol.com one. A platform
        // mid-rollout serves both and either answer is the same document.
        if (!services.TryGetProperty(RelUri, out var entry)
            && !services.TryGetProperty(RelUriLegacy, out entry)) return null;

        return entry.ValueKind == JsonValueKind.Object
            && entry.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String
            && AspDocumentReader.StringOrNull(href) is { } text && AiPlatformUrl.IsAllowedScheme(text)
                ? text
                : null;
    }

    // ---- profiles ----

    public async Task<AgentSetupProfilesResult> ProfilesAsync(
        AgentSetupDiscovery disco, string tool, bool forceLogin, AgentSetupCallbacks callbacks, CancellationToken ct = default)
    {
        if (!disco.Ok) return AgentSetupProfilesResult.Failed(disco.Error ?? "Discovery failed.", disco.Unreachable);
        var doc = disco.Document!;
        var origin = disco.ProfilesOrigin!;

        if (doc.Tools.Count > 0 && !doc.Tools.Contains(tool, StringComparer.OrdinalIgnoreCase))
            return AgentSetupProfilesResult.Failed(
                $"{disco.Origin} publishes setup for {string.Join(", ", doc.Tools.Select(AspDocumentReader.Clean))} — not {tool}.");

        var warnings = new List<string>();
        try
        {
            var (metadataBody, metadataProblem, unreachable) = await GetAnonymousAsync(disco.MetadataUrl!, origin, ct);
            if (metadataBody is null)
                return AgentSetupProfilesResult.Failed(
                    $"I cannot tell where to sign in: {metadataProblem}", unreachable);

            var session = ReadSession(disco, AspDocumentReader.ReadMetadata(metadataBody, warnings));

            // Before any token is used, a stored one included.
            var probe = await ProbeAiPlatformAsync(origin, ct);
            if (probe.Outcome is AiProbeOutcome.Unknown or AiProbeOutcome.Refused)
                return AgentSetupProfilesResult.Failed(probe.Outcome == AiProbeOutcome.Refused
                    ? $"{origin} says that it is an AI platform, and I cannot check its sign-in against that. "
                      + $"{AspDocumentReader.Clean(probe.Problem)} I did not sign in."
                    : $"I cannot tell whether {origin} is an AI platform, and if it is, its sign-in has to be checked first. "
                      + $"{AspDocumentReader.Clean(probe.Problem)} I did not sign in. Try again in a moment.", probe.Unreachable);
            if (probe.Document is { } aiPlatform) session = Checked(session, aiPlatform);

            var signIn = await SignInAsync(session, forceLogin ? SignInMode.Browser : SignInMode.Stored, callbacks, ct);
            if (signIn is not null) return AgentSetupProfilesResult.Failed(signIn);

            var answer = await SendWithTokenAsync(session, HttpMethod.Get, doc.Profiles!, ReadTimeout, callbacks, ct);
            if (answer.Error is not null)
                return AgentSetupProfilesResult.Failed(answer.Error, answer.Status == 0);

            if (LooksLikeAPage(answer.Body!, answer.MediaType))
                return AgentSetupProfilesResult.Failed(WebPageProblem(doc.Profiles!));

            var list = AspDocumentReader.ReadProfiles(answer.Body!, origin, warnings);
            if (probe.Document is { } published) SkipWhatIsNotFrom(published, list);

            return new AgentSetupProfilesResult(list, session, warnings, null);
        }
        catch (AspDocumentException ex)
        {
            return AgentSetupProfilesResult.Failed($"I will not use what {origin} published: {ex.Message}");
        }
    }

    /// <summary>
    /// What the metadata says about signing in, once every part of it is something this client may use.
    /// </summary>
    private static AgentSetupSession ReadSession(AgentSetupDiscovery disco, AspResourceMetadata metadata)
    {
        var (origin, doc, metadataUrl) = (disco.ProfilesOrigin!, disco.Document!, disco.MetadataUrl!);

        // `audience` is not read at all. It was a name of ours for something RFC 8707 already has,
        // and it let a document say which stored token it wanted.
        if (metadata.Resource is null || !AiPlatformUrl.IsSameOrigin(metadata.Resource, origin))
            throw new AspDocumentException(
                $"`resource` in {metadataUrl} is {(metadata.Resource is null ? "missing" : AspDocumentReader.Clean(metadata.Resource))}, "
                + $"and it has to be on {origin}, where your sign-in goes.");

        var issuer = metadata.AuthorizationServers.FirstOrDefault();
        if (string.IsNullOrEmpty(issuer))
            throw new AspDocumentException($"{metadataUrl} names no authorization server.");
        if (!IsUsableUrl(issuer))
            throw new AspDocumentException($"the authorization server {AspDocumentReader.Clean(issuer)} is not an https address.");

        // The client id comes from the platform. This single line is what lets one binary serve
        // both a Keycloak that resolves a CIMD URL and an Entra tenant that cannot.
        if (string.IsNullOrEmpty(metadata.ClientId) || metadata.ClientId.Any(char.IsControl))
            throw new AspDocumentException(
                $"{metadataUrl} has no `client_id`, so I do not know who to sign in as. The platform has to publish it.");

        // None published means none asked for, so the server applies its default. A list of ours could
        // hold one that it refuses.
        var scopes = metadata.ScopesSupported;

        // A space would make one entry two scopes, and the second one would not have been looked at.
        if (!scopes.All(IsScope))
            throw new AspDocumentException($"{metadataUrl} lists a scope that is not one.");

        if (scopes.FirstOrDefault(IsAdministrative) is { } administrative)
            throw new AspDocumentException(
                $"it asks for the scope {administrative}, which is an administrative one. Setting up a tool never needs that.");

        // Exactly as published, because an authorization server may compare the strings. There is no
        // port of ours to fall back to: a guess is refused after the person has signed in, with a
        // message that says nothing about why.
        var redirects = (doc.LoopbackRedirectUris ?? []).Where(u => LoopbackLoginRequest.TryParseLoopback(u, out _, out _)).ToList();
        if (redirects.Count == 0)
            throw new AspDocumentException(
                "it publishes no `loopback_redirect_uris` I can listen on, so the sign-in could not come back here. "
                + "The platform has to publish at least one, such as http://127.0.0.1:<port>/callback, and register it.");

        return new AgentSetupSession
        {
            ProfilesOrigin = origin,
            Issuer = issuer,
            ClientId = metadata.ClientId,
            Scopes = scopes,
            Resource = metadata.Resource,
            RedirectUris = redirects,
            ConnectOrigin = disco.Origin,
        };
    }

    // ---- the same platform, seen through ai-platform/1 ----

    private async Task<AiProbe> ProbeAiPlatformAsync(string origin, CancellationToken ct)
    {
        using var timeout = Timeout(ReadTimeout, ct);
        try
        {
            return await new AiDiscovery(http).ProbeAsync(origin, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new AiProbe(AiProbeOutcome.Unknown, null, $"{origin} did not answer in time.", Unreachable: true);
        }
    }

    /// <summary>
    /// A platform that publishes both documents has said twice who signs people in, and the two have
    /// to agree (ai-platform/1 §8.22). Then only the developer scope is asked for, whatever the
    /// metadata lists.
    /// </summary>
    private static AgentSetupSession Checked(AgentSetupSession session, AiDiscoveryDocument platform)
    {
        Same("authorization server", session.Issuer.TrimEnd('/'), platform.Issuer);
        Same("client_id", session.ClientId, platform.ClientId);
        Same("resource", AiPlatformUrl.Canonicalize(session.Resource) ?? session.Resource, platform.Resource);

        foreach (var level in new[] { "deploy", "admin" })
            if (platform.Scopes.TryGetValue(level, out var scope) && session.Scopes.Contains(scope, StringComparer.Ordinal))
                throw new AspDocumentException(
                    $"its sign-in asks for the scope {AspDocumentReader.Clean(scope)}, which its discovery document calls its {level} scope. Setting up a tool never needs that.");

        if (!IsScope(platform.DevelopScope) || IsAdministrative(platform.DevelopScope))
            throw new AspDocumentException(
                $"its discovery document gives {AspDocumentReader.Clean(platform.DevelopScope)} as the developer scope, and I do not ask for that.");

        if (McpUrl(platform) is { } mcp && !AiPlatformUrl.IsSameOrigin(mcp, platform.PlatformId))
            throw new AspDocumentException($"inference.mcp.url in its discovery document is not on {platform.PlatformId}.");

        return new AgentSetupSession
        {
            ProfilesOrigin = session.ProfilesOrigin,
            Issuer = session.Issuer,
            ClientId = session.ClientId,
            Scopes = [platform.DevelopScope, "offline_access"],
            Resource = session.Resource,
            RedirectUris = session.RedirectUris,
            ConnectOrigin = session.ConnectOrigin,
        };

        void Same(string what, string inMetadata, string inDiscovery)
        {
            if (!string.Equals(inMetadata, inDiscovery, StringComparison.Ordinal))
                throw new AspDocumentException(
                    $"its sign-in metadata gives the {what} {AspDocumentReader.Clean(inMetadata)}, and its AI platform discovery document says {AspDocumentReader.Clean(inDiscovery)}. I did not sign in.");
        }
    }

    /// <summary>
    /// The person's work and key go to the addresses the platform's own discovery document names. A
    /// profile that points anywhere else is skipped, and the rest of the list stands.
    /// </summary>
    private static void SkipWhatIsNotFrom(AiDiscoveryDocument platform, AspProfileList list)
    {
        var mcp = McpUrl(platform);
        foreach (var profile in list.Profiles.ToList())
        {
            var problem = profile.Model?.Default is null
                    ? "it names no `model.default`, which an AI platform has to"
                : profile.Provider is { } provider && !SameUrl(provider.BaseUrl, platform.OpenAiBaseUrl)
                    ? $"its model endpoint {provider.BaseUrl} is not the platform's own, {platform.OpenAiBaseUrl ?? "which publishes none"}"
                : profile.McpServers?.FirstOrDefault(s => !SameUrl(s.Url, mcp)) is { } server
                    ? $"its server {server.Name} at {server.Url} is not the platform's own, {mcp ?? "which publishes none"}"
                : null;
            if (problem is null) continue;

            list.Profiles.Remove(profile);
            list.Skipped.Add(new AspSkippedProfile(profile.Id, $"'{profile.Id}'", problem + "."));
        }

        static bool SameUrl(string? url, string? published)
            => published is not null && string.Equals(url?.TrimEnd('/'), published.TrimEnd('/'), StringComparison.Ordinal);
    }

    private static string? McpUrl(AiDiscoveryDocument platform)
        => platform.Raw["inference"] is JsonObject inference && inference["mcp"] is JsonObject mcp
           && mcp["url"] is JsonValue value && value.TryGetValue<string>(out var url) ? url : null;

    private static bool IsScope(string s) => s.Length > 0 && !s.Any(c => c <= ' ' || c >= '\u007F' || c is '"' or '\\');

    /// <summary>
    /// Scopes that would let whoever holds the token run the platform. A list from the platform asks
    /// every person for all of it, and a sign-in page rarely makes the difference visible.
    /// </summary>
    private static bool IsAdministrative(string scope) => scope.Contains("realm-management", StringComparison.OrdinalIgnoreCase)
        || scope.Split('/', '.', ':', '_', '-').Any(part => part.ToLowerInvariant()
            is "admin" or "administrator" or "administration" or "superadmin" or "sudo" or "deploy");

    // ---- signing in ----

    private enum SignInMode
    {
        /// <summary>The stored token if it is still good, then the refresh token, then the browser.</summary>
        Stored,

        /// <summary>The platform refused the token: the refresh token, then the browser.</summary>
        Renew,

        /// <summary>The person asked for a new sign-in.</summary>
        Browser,
    }

    /// <summary>Puts a token in the session. Returns what went wrong, or null.</summary>
    private async Task<string?> SignInAsync(
        AgentSetupSession session, SignInMode mode, AgentSetupCallbacks callbacks, CancellationToken ct)
    {
        // Looked up by the origin the token is for. The issuer and the client id have to match as
        // well, so a platform that changed either gets a new sign-in rather than an old token.
        var stored = logins.LoadLogin(session.ProfilesOrigin);
        if (stored is not null && (stored.Issuer != session.Issuer || stored.ClientId != session.ClientId)) stored = null;

        if (mode == SignInMode.Stored && stored is not null && stored.ExpiresAt > Now().AddSeconds(60))
        {
            session.Token = stored.AccessToken;

            return null;
        }

        var endpoints = await discovery.EndpointsAsync(session.Issuer, ct);
        if (endpoints is null) return $"{session.Issuer} published no OpenID configuration.";
        if (endpoints.Issuer.TrimEnd('/') != session.Issuer.TrimEnd('/'))
            return $"{session.Issuer} published the OpenID configuration of another issuer, {AspDocumentReader.Clean(endpoints.Issuer)}. I will not sign in with it.";
        if (!IsUsableUrl(endpoints.TokenEndpoint)) return $"{session.Issuer} published a token address that is not https.";

        if (mode != SignInMode.Browser && stored is { RefreshToken.HasValue: true }
            && await RefreshAsync(endpoints.TokenEndpoint, session, stored, ct) is { } refreshed)
        {
            logins.SaveLogin(session.ProfilesOrigin, refreshed);
            session.Token = refreshed.AccessToken;
            session.TokenSource = mode == SignInMode.Stored ? AgentSetupTokenSource.RefreshedOnExpiry : AgentSetupTokenSource.New;

            return null;
        }

        if (!IsUsableUrl(endpoints.AuthorizationEndpoint)) return $"{session.Issuer} published no https address to sign in at.";

        // The escaped form: this string is handed to the operating system to open.
        var authorize = new Uri(endpoints.AuthorizationEndpoint!);
        var request = new LoopbackLoginRequest(
            endpoints with { AuthorizationEndpoint = authorize.AbsoluteUri },
            session.ClientId,
            string.Join(' ', session.Scopes),
            session.Resource,
            RedirectPorts: [],
            RedirectPath: "",
            url => callbacks.OnSignIn(new AgentSetupSignIn(authorize.Authority, session.Scopes, url)))
        {
            RedirectUris = session.RedirectUris,
            ExpectedIssuer = endpoints.Issuer,
        };

        var result = await loopbackLogin.LoginAsync(request, ct);

        // Some servers do not have the parameter and say so. `invalid_target` is the opposite: the
        // server has it and does not know this resource, which is what a hostile document looks like.
        var resourceRefused = !result.Ok && ResourceParameterRefused().IsMatch(result.Error ?? "");
        if (resourceRefused)
            result = await loopbackLogin.LoginAsync(request with { Resource = null }, ct);

        if (!result.Ok) return "Sign-in failed: " + (AspDocumentReader.Clean(result.Error) ?? "no reason given.");

        logins.SaveLogin(session.ProfilesOrigin, new PlatformLogin(
            session.Issuer, session.ClientId, SecretValue.From(result.AccessToken), SecretValue.From(result.RefreshToken),
            DateTimeOffset.FromUnixTimeSeconds(result.ExpiresAtUnix), resourceRefused));
        session.Token = SecretValue.From(result.AccessToken);
        session.TokenSource = AgentSetupTokenSource.New;

        return null;
    }

    // "The resource owner denied the request" is the standard text for access_denied, so the code
    // has to be the one for a bad request and the word has to stand for the parameter.
    [GeneratedRegex(@"\Ainvalid_request\b.*\bresource\b(?!\s+owner)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ResourceParameterRefused();

    /// <summary>
    /// A new access token for the same resource, or null when only a sign-in can give one. An issuer
    /// that chooses the audience per request would otherwise answer with its default one, and the
    /// platform refuses that.
    /// </summary>
    private async Task<PlatformLogin?> RefreshAsync(
        string tokenEndpoint, AgentSetupSession session, PlatformLogin stored, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = stored.ClientId };
        SecretSink.SetFormField(form, "refresh_token", stored.RefreshToken);
        if (!stored.ResourceRefused) form["resource"] = session.Resource;

        try
        {
            using var timeout = Timeout(ReadTimeout, ct);
            var (ok, body) = await PostAsync(timeout.Token);
            if (!ok && form.ContainsKey("resource") && RefusesResource(body))
            {
                form.Remove("resource");
                stored = stored with { ResourceRefused = true };
                (ok, body) = await PostAsync(timeout.Token);
            }

            if (!ok) return null;

            using var doc = JsonDocument.Parse(body);
            var token = String(doc.RootElement, "access_token");
            if (token is null) return null;

            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var parsed) ? parsed : 0;

            return stored with
            {
                AccessToken = SecretValue.From(token),
                // A server that does not rotate sends none, and the old one still works.
                RefreshToken = String(doc.RootElement, "refresh_token") is { } next ? SecretValue.From(next) : stored.RefreshToken,
                ExpiresAt = Now().AddSeconds(seconds),
            };
        }
        catch (Exception ex) when (IsNetwork(ex, ct) || ex is JsonException or InvalidOperationException)
        {
            return null;
        }

        async Task<(bool Ok, string Body)> PostAsync(CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = new FormUrlEncodedContent(form) };
            using var response = await http.SendAsync(request, token);

            return (response.IsSuccessStatusCode, await JsonBody.ReadAsync(response.Content, token));
        }

        static bool RefusesResource(string body)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);

                return ResourceParameterRefused().IsMatch($"{String(doc.RootElement, "error")}: {String(doc.RootElement, "error_description")}");
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return false;
            }
        }

        static string? String(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    }

    // ---- the credential ----

    public async Task<AspCredentialResult> CredentialAsync(
        AgentSetupProfilesResult signedIn, AspProfile profile, AgentSetupCallbacks callbacks, CancellationToken ct = default)
    {
        if (signedIn.Session is not { } session || profile.Credential is not { } url)
            return AspCredentialResult.Failed("There is no credential to ask for.");

        var answer = await SendWithTokenAsync(session, HttpMethod.Post, url, CredentialTimeout, callbacks, ct);
        if (answer.Error is not null)
            return AspCredentialResult.Failed(answer.Error, answer.Status switch
            {
                403 => AspCredentialStatus.Forbidden,
                404 => AspCredentialStatus.NotFound,
                _ => AspCredentialStatus.Failed,
            });

        try
        {
            var credential = AspDocumentReader.ReadCredential(answer.Body!);
            logins.SaveCredential(session.ProfilesOrigin, profile.Id, credential, Now());

            return new AspCredentialResult(AspCredentialStatus.Ready, credential.Value, credential.ExpiresAt, null);
        }
        catch (AspDocumentException ex)
        {
            return AspCredentialResult.Failed($"{session.ProfilesOrigin} answered, but not with a credential. {ex.Message}");
        }
    }

    // ---- requests ----

    private sealed record Answer(int Status, string? Body, string? MediaType, string? Error);

    /// <summary>
    /// One request with the person's token, and what the protocol says to do about the answer:
    /// 401 renews or signs in, 429 and 503 wait when told how long, and anything else is reported with
    /// the platform's own words.
    /// </summary>
    private async Task<Answer> SendWithTokenAsync(
        AgentSetupSession session, HttpMethod method, string url, TimeSpan patience, AgentSetupCallbacks callbacks, CancellationToken ct)
    {
        // Checked where the token is attached, whatever was checked before.
        if (!AiPlatformUrl.IsSameOrigin(url, session.ProfilesOrigin) || !AiPlatformUrl.IsAllowedScheme(url))
            return new Answer(0, null, null, $"{url} is not on {session.ProfilesOrigin}. Your sign-in for that origin goes nowhere else.");

        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            int status;
            string body;
            string? mediaType;
            TimeSpan? retryAfter;
            try
            {
                using var timeout = Timeout(patience, ct);
                using var request = new HttpRequestMessage(method, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                SecretSink.SetBearerToken(request, session.Token);
                if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

                using var response = await http.SendAsync(request, timeout.Token);
                status = (int)response.StatusCode;
                body = await JsonBody.ReadAsync(response.Content, timeout.Token);
                mediaType = response.Content.Headers.ContentType?.MediaType;
                retryAfter = response.Headers.RetryAfter is not { } after ? null
                    : after.Delta ?? (after.Date is { } date ? date - Now() : null);
            }
            catch (Exception ex) when (IsNetwork(ex, ct))
            {
                return new Answer(0, null, null, Unreached(url, ex));
            }

            if (status is >= 200 and < 300) return new Answer(status, body, mediaType, null);

            if (status == 401 && session.TokenSource != AgentSetupTokenSource.New)
            {
                var mode = session.TokenSource == AgentSetupTokenSource.Stored ? SignInMode.Renew : SignInMode.Browser;
                if (await SignInAsync(session, mode, callbacks, ct) is { } problem)
                    return new Answer(status, null, null, problem);

                continue;
            }

            if (status is 429 or 503 && retryAfter is { } wait && attempt < MostRetries)
            {
                if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
                if (waited + wait <= LongestWait)
                {
                    callbacks.OnNotice?.Invoke($"{session.ProfilesOrigin} asks me to wait {wait.TotalSeconds:0} seconds.");
                    await Delay(wait, ct);
                    waited += wait;

                    continue;
                }
            }

            var refused = Refused(method, url, status, body, retryAfter);

            // The token is saved, so without this every later run ends in the same place.
            return new Answer(status, null, null, status == 401
                ? $"{refused}{(refused[^1] is '.' or '!' or '?' ? "" : ".")} Sign in again with: pks codex connect {session.ConnectOrigin} --login"
                : refused);
        }
    }

    private static string Refused(HttpMethod method, string url, int status, string body, TimeSpan? retryAfter)
    {
        var what = method == HttpMethod.Post ? "the request for a credential" : "the request for your profiles";
        var text = $"{OriginOf(url)} answered {status} to {what}.";
        if (AspDocumentReader.ProblemDetail(body) is { } detail) text += $" It says: {detail}";
        else if (status is >= 300 and < 400) text += " That is a redirect, and your sign-in is not sent along one.";
        else if (status == 403) text += " Your account may not have access, or not yet.";

        if (retryAfter is { TotalSeconds: >= 1 } wait) text += $" Try again in {Math.Ceiling(wait.TotalMinutes):0} minute(s).";

        return text;
    }

    /// <summary>
    /// A GET without a token that says WHY it has no document, because the reasons need different
    /// actions from the reader.
    ///
    /// <para>
    /// The one worth separating is a 200 that is not JSON. Nearly every platform is a single-page
    /// app with a catch-all fallback, so an unconfigured route does not answer 404: it answers 200
    /// with <c>index.html</c>. Reported as "does not publish an agent-setup service document" that
    /// is actively misleading, because the platform may publish it perfectly well and the fallback
    /// is simply eating the request.
    /// </para>
    /// <para>
    /// Redirects are followed by hand, a few of them, and never to cleartext. With
    /// <paramref name="onlyOrigin"/> they stay there as well.
    /// </para>
    /// </summary>
    private async Task<(string? Body, string? Problem, bool Unreachable)> GetAnonymousAsync(
        string url, string? onlyOrigin, CancellationToken ct)
    {
        try
        {
            using var timeout = Timeout(ReadTimeout, ct);
            for (var hop = 0; ; hop++)
            {
                using var response = await http.GetAsync(url, timeout.Token);
                var status = (int)response.StatusCode;

                if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    var next = new Uri(new Uri(url), location).AbsoluteUri;
                    if (hop >= 5 || !AiPlatformUrl.IsAllowedScheme(next) || (onlyOrigin is not null && !AiPlatformUrl.IsSameOrigin(next, onlyOrigin)))
                        return (null, $"{url} redirects to {next}, and I do not follow that.", false);

                    url = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode) return (null, $"{url} answered {status}.", false);

                var body = await JsonBody.ReadAsync(response.Content, timeout.Token);
                try
                {
                    using (JsonDocument.Parse(body)) { }

                    return (body, null, false);
                }
                catch (JsonException)
                {
                    return (null, LooksLikeAPage(body, response.Content.Headers.ContentType?.MediaType)
                        ? WebPageProblem(url)
                        : $"{url} answered 200 but the body is not the document I expected.", false);
                }
            }
        }
        catch (Exception ex) when (IsNetwork(ex, ct))
        {
            return (null, Unreached(url, ex), true);
        }
    }

    private static bool LooksLikeAPage(string body, string? mediaType)
        => mediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true || body.TrimStart().StartsWith('<');

    private static string WebPageProblem(string url) =>
        $"{url} answered 200 with a web page, not JSON. A single-page-app fallback is "
        + "almost certainly answering instead of the route, so the document is unreachable "
        + "even if the platform serves it.";

    private static string Unreached(string url, Exception ex) =>
        ex is OperationCanceledException ? $"{url} did not answer in time." : $"Could not reach {url}: {ex.Message}";

    /// <summary>A failure of the network or of our patience, as opposed to the person pressing Ctrl+C.</summary>
    private static bool IsNetwork(Exception ex, CancellationToken ct)
        => ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static CancellationTokenSource Timeout(TimeSpan after, CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(after);

        return source;
    }

    // ---- addresses ----

    private static bool IsUsableUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
           && uri.Scheme is "https" or "http" && AiPlatformUrl.IsAllowedScheme(url!);

    /// <summary>The canonical origin of a URL that has already been checked to be one.</summary>
    private static string OriginOf(string url)
    {
        var uri = new Uri(url);

        return AiPlatformUrl.Canonicalize($"{uri.Scheme}://{uri.Authority}")!;
    }

    /// <summary>
    /// Where the metadata is when the document has no <c>authorization</c>, as deployed ones from
    /// before the field was required. Derived from the API the document DID publish, the profiles URL
    /// minus its last segment, and never from where the document was served: a platform that moved
    /// only the document made every connect ask for a path that never existed.
    /// </summary>
    private static string DerivedMetadataUrl(string profilesUrl)
        => ParentOf(profilesUrl) is { } resource && new Uri(resource) is var uri
            ? $"{OriginOf(resource)}/.well-known/oauth-protected-resource{uri.AbsolutePath.TrimEnd('/')}"
            : $"{OriginOf(profilesUrl)}/.well-known/oauth-protected-resource";

    /// <summary>
    /// Scheme and authority of whatever the reader typed. Accepts a bare host, because
    /// <c>pks codex connect agentics.dk</c> is what people will type.
    /// </summary>
    internal static string? NormalizeOrigin(string input)
    {
        var text = input.Trim().TrimEnd('/');
        if (text.Length == 0) return null;

        if (!text.Contains("://", StringComparison.Ordinal))
            text = (text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("127.0.0.1", StringComparison.Ordinal) ? "http://" : "https://") + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;

        return $"{uri.Scheme}://{uri.Authority}";
    }

    /// <summary>The profiles URL minus its last segment: the resource a token is minted for.</summary>
    private static string? ParentOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        var path = uri.AbsolutePath.TrimEnd('/');
        var cut = path.LastIndexOf('/');

        return cut <= 0 ? null : $"{uri.Scheme}://{uri.Authority}{path[..cut]}";
    }
}
