namespace PKS.Infrastructure.Services.Oidc;

/// RFC 8252 native-app login: authorization code + PKCE (S256) with a loopback
/// redirect, against any issuer.
///
/// Why this exists next to <see cref="IDeviceCodeLogin"/>, which is otherwise
/// the nicer flow for a CLI: **Keycloak's CIMD support only covers the
/// authorization endpoint.** Presenting a client-id-URL at
/// `/protocol/openid-connect/auth/device` answers `invalid_client` /
/// `client_not_found` — the client policy that resolves the metadata document
/// never runs there (verified against Keycloak 26.6 with `KC_FEATURES=cimd`,
/// 2026-08-04). So a receiver whose issuer knows us only through our CIMD
/// document can be logged into through the browser and no other way.
///
/// The consequence for headless machines is real and not worked around here: a
/// loopback redirect only lands if the browser runs on the same host as the CLI
/// (or the editor forwards the port). Servers and CI keep using
/// `PKS_BRAIN_TOKEN` or a pre-registered client_id with the device grant.
public interface ILoopbackAuthCodeLogin
{
    Task<OidcLoginResult> LoginAsync(LoopbackLoginRequest request, CancellationToken ct = default);
}

/// <param name="Endpoints">Discovered, never guessed.</param>
/// <param name="ClientId">Usually a CIMD URL — that is the case this flow is for.</param>
/// <param name="Scope">Space-separated. `offline_access` is what makes the daily daemon possible.</param>
/// <param name="Resource">RFC 8707 resource indicator: the API the token is for.</param>
/// <param name="RedirectPorts">
/// The loopback ports to try, in order. **Not** an ephemeral port: Keycloak's
/// CIMD executor compares `redirect_uri` byte-for-byte against the
/// `redirect_uris` in the metadata document, so the client and the document have
/// to agree on the exact URL — a random port fails with "does not exactly match".
/// A short list rather than one port, because something else may hold it.
/// </param>
/// <param name="RedirectPath">Path component of the redirect. Must match the document too.</param>
/// <param name="RedirectHost">
/// Host component of the redirect, and **not** a client constant — this is the one
/// field that lets a single binary serve two issuers.
///
/// Keycloak compares the whole `redirect_uri` byte-for-byte against the CIMD
/// document, and ours says `127.0.0.1`. Entra matches the port loosely but the
/// **host exactly**, and a platform there may have registered `localhost`. `127.0.0.1` and
/// `localhost` are not the same string to Entra, so a hardcoded host works
/// against one of the two and fails against the other with an error that blames
/// the browser.
///
/// The platform declares what its authorization server will accept, in its ASP
/// service document's `loopback_redirect_uris`, and we send that.
/// </param>
/// <param name="OnAuthorizeUrl">
/// Shows the URL to the human. The service tries to open a browser as well, but
/// printing is what makes it work when it cannot.
/// </param>
public sealed record LoopbackLoginRequest(
    OidcEndpoints Endpoints,
    string ClientId,
    string Scope,
    string? Resource,
    IReadOnlyList<int> RedirectPorts,
    string RedirectPath,
    Action<string> OnAuthorizeUrl,
    // The literal, not DefaultHost: a record's primary-constructor default cannot
    // reference a constant declared in its own body.
    string RedirectHost = "127.0.0.1")
{
    /// <summary>
    /// The redirects as whole strings, tried in order and sent exactly as they are. When set, the
    /// host, ports and path above are not used. For a caller that got them from somebody else's
    /// document: taking a URI apart and putting it together again can add or drop a trailing slash,
    /// and to a server that compares strings that is another URI.
    /// </summary>
    public IReadOnlyList<string>? RedirectUris { get; init; }

    /// <summary>
    /// The issuer this sign-in was started at, exactly as its own metadata spells it. When set, an
    /// answer whose <c>iss</c> (RFC 9207) is any other string is refused before its code is sent
    /// anywhere, and so is one without <c>iss</c> from a server that says it sends it. For a caller that got the issuer from
    /// somebody else's document: the sign-in address there can send the browser on to the genuine page of
    /// another service, and the code that comes back is that service's.
    /// </summary>
    public string? ExpectedIssuer { get; init; }

    /// <summary>
    /// Also send <see cref="Scope"/> when the code is exchanged. Entra reads the audience from the scope
    /// and its v2 token endpoint takes it there; OAuth itself has no such parameter in that request, so it
    /// is only sent for a caller that knows it is talking to Entra.
    /// </summary>
    public bool SendScopeWithCode { get; init; }

    /// <summary>
    /// True for <c>http</c> on a loopback host with an explicit port, which is all this flow can
    /// listen on.
    /// </summary>
    public static bool TryParseLoopback(string uri, out string host, out int port)
    {
        (host, port) = ("", 0);
        var match = System.Text.RegularExpressions.Regex.Match(uri,
            @"\Ahttp://(127\.0\.0\.1|localhost|\[::1\]):([0-9]{1,5})(/[A-Za-z0-9._~/-]*)?\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return false;

        (host, port) = (match.Groups[1].Value, int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));

        return port is > 0 and <= 65535;
    }

    /// What agentics.dk publishes in its CIMD document. A receiver that publishes
    /// different ones is not discoverable from here — the document is fetched by
    /// the *authorization server*, not by us — so these are the convention every
    /// deployment of ours follows.
    public static readonly IReadOnlyList<int> DefaultPorts = [51789, 51790, 51791];

    public const string DefaultPath = "/callback";

    /// What our own CIMD document registers. Entra-backed platforms say `localhost`
    /// instead, and say so in their service document.
    public const string DefaultHost = "127.0.0.1";
}
