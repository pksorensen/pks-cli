using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services;

/// <summary>
/// The access tokens this process already holds for the stored Foundry sign-in. Registered as a
/// singleton because <see cref="AzureFoundryAuthService"/> is created anew for every consumer, and a
/// runner has one model proxy per job: they all have to share, or the redemptions add up.
///
/// An entry answers only for the refresh token that is in the store now. A new sign-in, or another
/// process rotating the token, therefore makes the entry unusable without anyone clearing it.
/// In memory only; nothing here is written to disk.
/// </summary>
public sealed class FoundryAccessTokenCache
{
    /// <summary>Handed out only while this much is left, so a long model call does not start on a dying token.</summary>
    public static readonly TimeSpan MinimumLifetime = TimeSpan.FromMinutes(10);

    private sealed record Entry(SecretValue RefreshToken, SecretValue AccessToken, DateTimeOffset ExpiresOn);

    private readonly Dictionary<(string Tenant, string Scope), Entry> _entries = new();
    private readonly TimeProvider _time;

    public FoundryAccessTokenCache() : this(TimeProvider.System) { }
    public FoundryAccessTokenCache(TimeProvider time) => _time = time;

    /// <summary>Held while redeeming.</summary>
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal string? Find(string tenant, string scope, SecretValue refreshToken)
    {
        lock (_entries)
            return _entries.TryGetValue((tenant, scope), out var e)
                && e.RefreshToken == refreshToken
                && e.ExpiresOn - _time.GetUtcNow() > MinimumLifetime
                    ? e.AccessToken.Reveal()
                    : null;
    }

    internal void Keep(string tenant, string scope, SecretValue refreshToken, string accessToken, DateTimeOffset expiresOn)
    {
        lock (_entries)
        {
            // Rotation keeps the sign-in, so tokens for the other scopes stay good under the new refresh token.
            foreach (var key in _entries.Keys.Where(k => k.Tenant == tenant).ToList())
                _entries[key] = _entries[key] with { RefreshToken = refreshToken };
            _entries[(tenant, scope)] = new Entry(refreshToken, SecretValue.From(accessToken), expiresOn);
        }
    }
}
