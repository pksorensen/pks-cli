using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Setup;

/// <param name="ExpiresAt">When the access token stops working.</param>
/// <param name="ResourceRefused">The issuer does not take the <c>resource</c> parameter, so a refresh leaves it out.</param>
public sealed record PlatformLogin(
    string Issuer, string ClientId, SecretValue AccessToken, SecretValue RefreshToken, DateTimeOffset ExpiresAt,
    bool ResourceRefused = false);

/// <summary>
/// Sign-ins and fetched credentials, one file per platform:
/// <c>~/.pks-cli/auth/platforms/&lt;hash of the origin&gt;.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The key is the origin the profiles were fetched from, and never something a document says.</b>
/// This used to share <c>IIssuerCredentialStore</c>, which is keyed by issuer. Any host can name any
/// issuer, so a hostile document that named the right one was handed the token of another platform,
/// without a browser ever opening. Nothing is imported from that store: its entries do not say which
/// host they were for.
/// </para>
/// <para>
/// Owner-only from the moment a file exists. Windows has no such mode, so there each token and key is
/// encrypted for the current user (DPAPI) before it is written. One that cannot be read back, because
/// the file came from another account or machine, counts as not being there.
/// </para>
/// </remarks>
public sealed class PlatformLoginStore(string? root = null, ISecretProtector? protector = null)
{
    private readonly ISecretProtector? _protector = protector ?? (OperatingSystem.IsWindows() ? new WindowsUserProtector() : null);
    private readonly string _root = root ?? SecurityFiles.PathFor(Path.Combine("auth", "platforms"));

    // ---- the sign-in ----

    public PlatformLogin? LoadLogin(string origin)
    {
        if (Read(origin)?["login"] is not JsonObject login) return null;
        if (Text(login, "issuer") is not { } issuer || Text(login, "clientId") is not { } clientId
            || Secret(login, "accessToken") is not { } token) return null;

        return new PlatformLogin(issuer, clientId, SecretValue.From(token),
            SecretValue.From(Secret(login, "refreshToken")), Instant(login, "expiresAt") ?? DateTimeOffset.MinValue,
            login["resourceRefused"] is JsonValue refused && refused.TryGetValue<bool>(out var no) && no);
    }

    public void SaveLogin(string origin, PlatformLogin login) => Update(origin, doc => doc["login"] = new JsonObject
    {
        ["issuer"] = login.Issuer,
        ["clientId"] = login.ClientId,
        ["accessToken"] = Stored(login.AccessToken),
        ["refreshToken"] = Stored(login.RefreshToken),
        ["expiresAt"] = Text(login.ExpiresAt),
        ["resourceRefused"] = login.ResourceRefused,
    });

    /// <summary>Forgets the platform: its sign-in and every credential fetched from it.</summary>
    public void Forget(string origin)
    {
        var path = PathFor(origin);
        if (File.Exists(path)) AiTokenCache.WithLock(path, () => File.Delete(path));
    }

    // ---- credentials ----

    /// <summary>
    /// Keeps a fetched value for the next run. One without an expiry is not kept: it is fetched for
    /// each run, so a copy on disk would only be a copy.
    /// </summary>
    public void SaveCredential(string origin, string profileId, AspCredential credential, DateTimeOffset now)
    {
        if (credential.ExpiresAt is not { } expires)
        {
            DeleteCredential(origin, profileId);

            return;
        }

        Update(origin, doc => Credentials(doc)[profileId] = new JsonObject
        {
            ["value"] = Stored(credential.Value),
            ["receivedAt"] = Text(now),
            ["expiresAt"] = Text(expires),
        });
    }

    /// <summary>A fetched value with more than a third of its lifetime left, or null.</summary>
    public AspCredential? FindCredential(string origin, string profileId, DateTimeOffset now)
    {
        if (Entry(origin, profileId) is not { } entry || Secret(entry, "value") is not { } value) return null;
        if (Instant(entry, "receivedAt") is not { } received || Instant(entry, "expiresAt") is not { } expires) return null;
        if ((expires - now) * 3 <= expires - received) return null;

        return new AspCredential(SecretValue.From(value), expires);
    }

    /// <summary>Keeps a value the person gave, for a label the platform has no credential for.</summary>
    public void SaveSupplied(string origin, string profileId, SecretValue value, DateTimeOffset now)
        => Update(origin, doc => Credentials(doc)[profileId] = new JsonObject
        {
            ["value"] = Stored(value),
            ["receivedAt"] = Text(now),
            ["supplied"] = true,
        });

    public SecretValue FindSupplied(string origin, string profileId)
        => Entry(origin, profileId) is { } entry && entry["supplied"] is not null
            ? SecretValue.From(Secret(entry, "value"))
            : SecretValue.None;

    public void DeleteCredential(string origin, string profileId)
    {
        if (Entry(origin, profileId) is not null) Update(origin, doc => Credentials(doc).Remove(profileId));
    }

    // ---- one secret in the file ----

    private const string ProtectedPrefix = "dpapi:";

    private string? Stored(SecretValue secret)
        => secret.Reveal() is { } text && _protector is not null
            ? ProtectedPrefix + Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(text)))
            : secret.Reveal();

    private string? Secret(JsonObject obj, string name)
    {
        // One without the prefix was written before there was any, and is encrypted the next time.
        if (Text(obj, name) is not { } text || !text.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return Text(obj, name);
        if (_protector is null) return null;

        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(Convert.FromBase64String(text[ProtectedPrefix.Length..])));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    // ---- the file ----

    private string PathFor(string origin) => Path.Combine(_root, AiPlatformUrl.CacheKey(origin) + ".json");

    /// <summary>The file for an origin, only if it says so itself.</summary>
    private JsonObject? Read(string origin)
    {
        var doc = AiTokenCache.ReadObject(PathFor(origin));

        return doc is not null && string.Equals(Text(doc, "origin"), origin, StringComparison.Ordinal) ? doc : null;
    }

    private JsonObject? Entry(string origin, string profileId)
        => Read(origin)?["credentials"] is JsonObject all ? all[profileId] as JsonObject : null;

    private static JsonObject Credentials(JsonObject doc)
    {
        if (doc["credentials"] is JsonObject existing) return existing;

        var created = new JsonObject();
        doc["credentials"] = created;

        return created;
    }

    private void Update(string origin, Action<JsonObject> change)
    {
        AiTokenCache.EnsureDir(_root);
        var path = PathFor(origin);
        AiTokenCache.WithLock(path, () =>
        {
            var doc = Read(origin) ?? new JsonObject { ["origin"] = origin };
            change(doc);
            AiTokenCache.WriteAtomic(path, doc);
        });
    }

    private static string? Text(JsonObject obj, string name)
        => obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static string Text(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Instant(JsonObject obj, string name)
        => DateTimeOffset.TryParse(Text(obj, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
