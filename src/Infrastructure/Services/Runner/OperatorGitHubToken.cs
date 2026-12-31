using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// The operator's stored GitHub token, refreshed first when it has expired or is about to.
/// Everything in this process that needs it goes through here.
/// </summary>
internal static class OperatorGitHubToken
{
    /// <summary>
    /// How close to its expiry the operator's token is refreshed before it is handed out.
    ///
    /// A GitHub App user token (ghu_) lives eight hours. The runner refreshes it at start-up and
    /// nothing did so again for as long as the process ran, so a long-lived runner went on handing
    /// out a dead token: in December 2026 the arvo-works runner's clones failed for days with
    /// "Invalid username or token" while the refresh token beside it was still good. A clone, a
    /// fetch and a push can sit minutes apart in one job, hence the margin.
    /// </summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    // GitHub rotates the refresh token on every use, so two concurrent refreshes would have the
    // second one present a refresh token the first had just spent. Static, because one runner has
    // several credential servers and they all refresh the same stored token.
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);

    /// <summary>
    /// A token with no recorded expiry (a PAT, a classic OAuth token) is served as it is. An
    /// expired one whose refresh fails is not served at all: git would only answer "Invalid
    /// username or token", which reads as a wrong token rather than as a login that ran out.
    /// </summary>
    public static async Task<GitHubStoredToken?> GetFreshAsync(
        IGitHubAuthenticationService auth, string host = "github.com", Action<string>? log = null)
    {
        var stored = await auth.GetStoredTokenAsync();
        if (!NeedsRefresh(stored)) return stored;

        await RefreshLock.WaitAsync();
        try
        {
            // Another request may have refreshed it while this one waited.
            stored = await auth.GetStoredTokenAsync();
            if (!NeedsRefresh(stored)) return stored;

            log?.Invoke($"GitHub token for {host} expires at {stored!.ExpiresAt:u}; refreshing");
            var refreshed = await auth.RefreshTokenAsync();
            if (refreshed is { AccessToken.HasValue: true })
            {
                log?.Invoke($"GitHub token refreshed, now expires at {refreshed.ExpiresAt:u}");
                return refreshed;
            }

            if (stored.ExpiresAt is { } expiresAt && expiresAt > DateTime.UtcNow)
            {
                log?.Invoke("GitHub token refresh failed; serving the current token until it expires");
                return stored;
            }

            log?.Invoke("GitHub token has expired and could not be refreshed: the runner's operator must sign in to GitHub again");
            return null;
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    private static bool NeedsRefresh(GitHubStoredToken? stored) =>
        stored is { IsValid: true, AccessToken.HasValue: true, ExpiresAt: { } expiresAt }
        && expiresAt <= DateTime.UtcNow + RefreshMargin;
}
