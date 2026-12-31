using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Runner.ChangeRequests;

/// <summary>
/// The credential this runner already uses for GitHub: its App's when it acts as one, otherwise the
/// operator's. An App's token covers contents and pull requests only, so it may not reach the checks.
/// </summary>
public sealed class GitHubReadCredential(IGitHubAuthenticationService operatorAuth, IRepositoryTokens? appTokens)
{
    public async Task<bool> ExistsAsync() =>
        appTokens != null
        || await operatorAuth.GetStoredTokenAsync() is { IsValid: true, AccessToken.HasValue: true } stored
        && (stored.ExpiresAt is not { } expiresAt || expiresAt > DateTime.UtcNow || stored.RefreshToken.HasValue);

    /// <summary><see cref="SecretValue.None"/> when there is no usable one.</summary>
    public async Task<SecretValue> GetAsync(RepositoryAddress repository, CancellationToken ct)
    {
        if (appTokens == null)
            return await OperatorGitHubToken.GetFreshAsync(operatorAuth) is { IsValid: true } stored ? stored.AccessToken : SecretValue.None;

        try
        {
            return SecretValue.From((await appTokens.GetInstallationTokenAsync(repository.Owner, repository.Name, ct)).Token);
        }
        catch (Exception ex) when (ex is GitHubAppNotInstalledException or GitHubAppRefusedException)
        {
            return SecretValue.None;
        }
    }
}
