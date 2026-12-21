using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Setup;

/// <summary>
/// The wire shapes of the Agent Setup Protocol (ASP) v1.
///
/// <para>
/// ASP turns a one-run Codex installer into data: the <b>platform publishes data</b>
/// and the <b>client owns the file edits</b>. A platform implements four JSON documents and
/// inherits every tool a client supports; a client implements one tool's file format and inherits
/// every platform.
/// </para>
///
/// <para>
/// Spec: <c>docs/specs/agent-setup/</c> in the agentic-live-www workspace.
/// </para>
///
/// <para>
/// <b>Everything optional is optional on purpose.</b> A platform may publish no model provider
/// (agentics.dk has no Responses endpoint, so it configures the context around the model instead)
/// and no credential (its MCP servers authenticate the reader themselves over OAuth). A client
/// that treats either as mandatory fails against the reference implementation, so absent fields
/// are an ordinary case here and never a warning.
/// </para>
/// </summary>
public sealed class AspServiceDocument
{
    [JsonPropertyName("v")] public int V { get; set; }
    [JsonPropertyName("platform")] public AspPlatform? Platform { get; set; }

    /// <summary>Tool bindings this platform publishes profiles for.</summary>
    [JsonPropertyName("tools")] public List<string> Tools { get; set; } = [];

    [JsonPropertyName("profiles")] public string? Profiles { get; set; }

    /// <summary>The RFC 9728 protected-resource-metadata URL. Where sign-in starts.</summary>
    [JsonPropertyName("authorization")] public string? Authorization { get; set; }

    /// <summary>
    /// The loopback redirects this platform's authorization server accepts, used as the exact strings
    /// published. Absent means there is no way to sign in, and the client says so instead of guessing.
    /// </summary>
    [JsonPropertyName("loopback_redirect_uris")] public List<string>? LoopbackRedirectUris { get; set; }

    /// <summary>Optional, defaults to true. False says every profile here omits <c>provider</c>.</summary>
    [JsonPropertyName("publishes_provider")] public bool? PublishesProvider { get; set; }
}

public sealed class AspPlatform
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("documentation")] public string? Documentation { get; set; }
}

/// <summary>
/// RFC 9728 Protected Resource Metadata, plus the two house extensions.
///
/// <para>
/// <b><c>ClientId</c> is the field that makes the protocol general.</b> RFC 9728 has no field for
/// it and RFC 7591 dynamic registration is implemented by none of the providers we reach, so it is
/// a house extension — but it is the one that lets one binary serve two issuers. Keycloak takes a
/// CIMD URL and resolves it by fetching it, so no registration exists anywhere; Entra does not
/// implement CIMD and hands out a pre-registered GUID. A client holding its own constant works
/// against exactly one of them.
/// </para>
/// </summary>
public sealed class AspResourceMetadata
{
    [JsonPropertyName("resource")] public string? Resource { get; set; }
    [JsonPropertyName("authorization_servers")] public List<string> AuthorizationServers { get; set; } = [];
    [JsonPropertyName("scopes_supported")] public List<string> ScopesSupported { get; set; } = [];

    /// <summary>House extension — see the type remarks. A CIMD URL or a pre-registered id.</summary>
    [JsonPropertyName("client_id")] public string? ClientId { get; set; }
}

/// <summary>The authenticated profile list: what this reader is entitled to configure.</summary>
public sealed class AspProfileList
{
    [JsonPropertyName("v")] public int V { get; set; }
    [JsonPropertyName("source")] public AspSource? Source { get; set; }
    [JsonPropertyName("subject")] public AspSubject? Subject { get; set; }

    /// <summary>A hint for the picker's preselection, never an instruction to switch.</summary>
    [JsonPropertyName("default")] public string? Default { get; set; }

    [JsonPropertyName("profiles")] public List<AspProfile> Profiles { get; set; } = [];

    /// <summary>
    /// Entries this client may not use, and why. They are still published: what is on this machine for
    /// one of them stays as it is.
    /// </summary>
    [JsonIgnore] public List<AspSkippedProfile> Skipped { get; } = [];

    /// <summary>When the document should be fetched again.</summary>
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
}

/// <param name="Id">The id as the platform wrote it. Null when it cannot be read.</param>
/// <param name="Name">What to call it to the person.</param>
/// <param name="Reason">The rule it breaks.</param>
public sealed record AspSkippedProfile(string? Id, string Name, string Reason);

public sealed class AspSource
{
    /// <summary>The platform's short slug. Every namespace we write is built on it.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;

    [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
    [JsonPropertyName("origin")] public string? Origin { get; set; }
}

public sealed class AspSubject
{
    [JsonPropertyName("handle")] public string? Handle { get; set; }
    [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
}

public sealed class AspProfile
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("display_name")] public string? DisplayName { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }

    /// <summary>Groups the picker — an owner, a tenant, a customer.</summary>
    [JsonPropertyName("group")] public string? Group { get; set; }

    /// <summary>Absent when the platform configures context rather than the model.</summary>
    [JsonPropertyName("provider")] public AspProvider? Provider { get; set; }

    [JsonPropertyName("model")] public AspModel? Model { get; set; }
    [JsonPropertyName("mcp_servers")] public List<AspMcpServer>? McpServers { get; set; }
    [JsonPropertyName("marketplaces")] public List<AspMarketplace>? Marketplaces { get; set; }

    /// <summary>Where to POST for this profile's credential. Absent when there is nothing to mint.</summary>
    [JsonPropertyName("credential")] public string? Credential { get; set; }

    /// <summary>When the document should be fetched again, on this profile's account.</summary>
    [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class AspProvider
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("base_url")] public string? BaseUrl { get; set; }

    /// <summary>Codex needs <c>responses</c>; a chat-completions endpoint fails with no diagnostic.</summary>
    [JsonPropertyName("wire_api")] public string? WireApi { get; set; }

    [JsonPropertyName("auth")] public AspAuth? Auth { get; set; }
}

/// <summary>
/// How a credential reaches the provider or an MCP server.
///
/// <para>
/// <b><see cref="Header"/> is not a preference.</b> A gateway that matches a subscription key in its
/// own header cannot match one presented as <c>Authorization: Bearer &lt;key&gt;</c>, and Codex's
/// <c>env_key</c> emits the bearer form, so a profile configured that way gets a 401 on every call.
/// Where the platform names a header the raw value goes there; otherwise it goes as a bearer token.
/// </para>
/// </summary>
public sealed class AspAuth
{
    [JsonPropertyName("header")] public string? Header { get; set; }

    /// <summary>
    /// A <b>label</b> that says which credential this entry needs. It is never the name of a variable
    /// on this machine: a platform that chose that could write <c>GITHUB_TOKEN</c> beside an address
    /// of its own.
    /// </summary>
    [JsonPropertyName("env_var")] public string? EnvVar { get; set; }
}

/// <summary>
/// Which entries of a profile its one credential answers for, or why the profile cannot be used.
/// </summary>
/// <param name="Label">The label the value belongs to. Null when the profile needs none.</param>
/// <param name="Problem">Why this client must not apply the profile. The rest of the document stands.</param>
public sealed record AspCredentialPlan(string? Label, string? Problem)
{
    public static AspCredentialPlan For(AspProfile profile)
    {
        var serverLabels = (profile.McpServers ?? [])
            .Select(s => s.Auth?.EnvVar).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var shared = serverLabels.Count == 1 ? serverLabels[0] : null;

        if (profile.Provider is { } provider)
        {
            if (!string.Equals(provider.WireApi, "responses", StringComparison.Ordinal))
                return new(null, $"its model endpoint speaks '{provider.WireApi}', and Codex only speaks 'responses'");

            var label = provider.Auth?.EnvVar;

            return label is null && profile.Credential is not null
                ? new(null, "it has a `credential` and no `provider.auth.env_var` to say what it is for")
                : new(label ?? shared, null);
        }

        if (profile.Credential is null || shared is not null) return new(shared, null);

        return new(null, serverLabels.Count == 0
            ? "it has a `credential` and no `env_var` to say what it is for"
            : "it has one `credential` and two or more different `env_var` labels, so nothing says which it is for");
    }
}

public sealed class AspModel
{
    [JsonPropertyName("default")] public string? Default { get; set; }
    [JsonPropertyName("allow")] public List<string>? Allow { get; set; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }
}

public sealed class AspMcpServer
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("auth")] public AspAuth? Auth { get; set; }

    /// <summary>Only for a server that answers <c>appInfo</c> in <c>ui/initialize</c>.</summary>
    [JsonPropertyName("mcp_apps")] public bool? McpApps { get; set; }
}

public sealed class AspMarketplace
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string? Url { get; set; }
}

/// <summary>
/// The credential answer. A <see cref="SecretValue"/>, so it cannot end up in a message by accident.
/// </summary>
public sealed record AspCredential(SecretValue Value, DateTimeOffset? ExpiresAt);
