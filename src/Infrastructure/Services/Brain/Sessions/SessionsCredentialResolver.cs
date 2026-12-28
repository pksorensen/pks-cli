namespace PKS.Infrastructure.Services.Brain.Sessions;

public sealed record SessionsCredential(string Token, string Origin);

/// Contract §6, client side: `--token` → `PKS_SESSIONS_TOKEN` →
/// `credentials.json` → interactive Keycloak login (only without `--no-login`).
/// `PKS_BRAIN_TOKEN` is never read: a full-brain token must not be what a
/// five-minute timer writes with.
public sealed class SessionsCredentialResolver(
    SessionsStore store,
    Func<string, string?>? env = null,
    Func<bool, CancellationToken, Task<string?>>? interactiveLogin = null)
{
    public const string EnvVar = "PKS_SESSIONS_TOKEN";

    private readonly Func<string, string?> _env = env ?? Environment.GetEnvironmentVariable;

    public async Task<SessionsCredential?> ResolveAsync(string? explicitToken, bool allowLogin, bool force = false,
        CancellationToken ct = default)
    {
        if (explicitToken is { Length: > 0 } t)
            return new SessionsCredential(t == "-" ? (Console.In.ReadLine() ?? "").Trim() : t.Trim(), "--token");
        if (_env(EnvVar) is { Length: > 0 } e) return new SessionsCredential(e.Trim(), EnvVar);
        if (store.LoadToken() is { Length: > 0 } stored) return new SessionsCredential(stored, store.CredentialsPath);
        if (!allowLogin || interactiveLogin is null) return null;
        return await interactiveLogin(force, ct) is { Length: > 0 } bearer ? new SessionsCredential(bearer, "login") : null;
    }
}
