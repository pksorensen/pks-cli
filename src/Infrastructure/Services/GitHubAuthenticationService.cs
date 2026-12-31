using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services;

/// <summary>
/// Interface for GitHub authentication services using device code flow
/// </summary>
public interface IGitHubAuthenticationService
{
    /// <summary>
    /// Initiates device code flow authentication
    /// </summary>
    /// <param name="scopes">Required OAuth scopes</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Device code response with user instructions</returns>
    Task<GitHubDeviceCodeResponse> InitiateDeviceCodeFlowAsync(string[]? scopes = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Polls for authentication completion using device code
    /// </summary>
    /// <param name="deviceCode">Device code from initiation</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Authentication status with token if successful</returns>
    Task<GitHubDeviceAuthStatus> PollForAuthenticationAsync(string deviceCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs complete device code flow authentication with progress reporting
    /// </summary>
    /// <param name="scopes">Required OAuth scopes</param>
    /// <param name="progressCallback">Progress callback for UI updates</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Final authentication status</returns>
    Task<GitHubDeviceAuthStatus> AuthenticateAsync(string[]? scopes = null, IProgress<GitHubAuthProgress>? progressCallback = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates an existing access token
    /// </summary>
    /// <param name="accessToken">Token to validate</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Token validation result</returns>
    Task<GitHubTokenValidation> ValidateTokenAsync(string accessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores authentication token securely
    /// </summary>
    /// <param name="token">Token to store</param>
    /// <param name="associatedUser">Optional user identifier</param>
    /// <returns>True if stored successfully</returns>
    Task<bool> StoreTokenAsync(GitHubStoredToken token, string? associatedUser = null);

    /// <summary>
    /// Retrieves stored authentication token
    /// </summary>
    /// <param name="associatedUser">Optional user identifier</param>
    /// <returns>Stored token or null if not found</returns>
    Task<GitHubStoredToken?> GetStoredTokenAsync(string? associatedUser = null);

    /// <summary>
    /// Clears stored authentication token
    /// </summary>
    /// <param name="associatedUser">Optional user identifier</param>
    /// <returns>True if cleared successfully</returns>
    Task<bool> ClearStoredTokenAsync(string? associatedUser = null);

    /// <summary>
    /// Gets current authentication status
    /// </summary>
    /// <param name="associatedUser">Optional user identifier</param>
    /// <returns>Current authentication status</returns>
    Task<bool> IsAuthenticatedAsync(string? associatedUser = null);

    /// <summary>
    /// Refreshes the access token using the stored refresh token.
    /// Returns the new stored token, or null if refresh failed.
    /// </summary>
    Task<GitHubStoredToken?> RefreshTokenAsync(string? associatedUser = null);

    /// <summary>
    /// Describes what *kind* of token is stored — a personal access token or one issued by the OAuth
    /// device flow — without yielding any of it. <c>github status --verbose</c> used to classify by
    /// doing <c>AccessToken.StartsWith("ghp_")</c> itself; <see cref="SecretValue"/> deliberately has
    /// no prefix test, because a command that can ask "does it start with X" can recover a credential
    /// one character at a time. The classification therefore happens here and only the label leaves.
    /// Null when nothing is stored.
    /// </summary>
    Task<string?> DescribeStoredTokenKindAsync(string? associatedUser = null);

    /// <summary>
    /// Validates the token already in the store, so a command can check "is my login still good?"
    /// without reading the credential to pass it back in. Reports invalid when nothing is stored.
    /// </summary>
    Task<GitHubTokenValidation> ValidateStoredTokenAsync(
        string? associatedUser = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The HTTP status GitHub answers for <c>GET /repos/{owner}/{repo}</c> with the stored token, so a
    /// command can check repository access without holding the credential. Null when nothing is
    /// stored or GitHub could not be reached.
    /// </summary>
    Task<int?> GetRepositoryAccessStatusAsync(
        string owner, string repo, string? associatedUser = null, CancellationToken cancellationToken = default)
        => Task.FromResult<int?>(null);
}

/// <summary>
/// Implementation of GitHub device code flow authentication
/// </summary>
public class GitHubAuthenticationService : IGitHubAuthenticationService
{
    private readonly HttpClient _httpClient;
    private readonly IConfigurationService _configurationService;
    private readonly ILogger<GitHubAuthenticationService> _logger;
    private readonly ISecretResolver _secrets;
    private readonly GitHubAuthConfig _config;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly JsonSerializerOptions _persistenceOptions;

    public GitHubAuthenticationService(
        HttpClient httpClient,
        IConfigurationService configurationService,
        ILogger<GitHubAuthenticationService> logger,
        ISecretResolver secrets,
        GitHubAuthConfig? config = null)
    {
        _httpClient = httpClient;
        _configurationService = configurationService;
        _logger = logger;
        _config = config ?? new GitHubAuthConfig();
        _secrets = secrets;

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // The stored token is the only thing here that goes to disk, and its two token fields mask
        // themselves under ordinary options — serializing with _jsonOptions would write "***" and log
        // every user out on the next save. Derived from _jsonOptions rather than built fresh so the
        // snake_case names keep matching what is already on disk.
        _persistenceOptions = SecretJson.ForPersistence(_jsonOptions);

        ConfigureHttpClient();
    }

    public async Task<GitHubDeviceCodeResponse> InitiateDeviceCodeFlowAsync(string[]? scopes = null, CancellationToken cancellationToken = default)
    {
        var requestScopes = scopes ?? _config.DefaultScopes;
        var request = new GitHubDeviceCodeRequest
        {
            ClientId = _config.ClientId,
            Scopes = requestScopes
        };

        // GitHub Apps (client_id starting with "Ov") don't use OAuth scopes —
        // permissions come from the App's configuration. Only include scope for classic OAuth apps.
        var requestBody = new Dictionary<string, object>
        {
            ["client_id"] = request.ClientId
        };

        var scopeString = string.Join(" ", requestScopes);
        if (!string.IsNullOrEmpty(scopeString) && !_config.ClientId.StartsWith("Ov"))
        {
            requestBody["scope"] = scopeString;
        }

        var content = new FormUrlEncodedContent(requestBody.Select(kvp =>
            new KeyValuePair<string, string>(kvp.Key, kvp.Value.ToString()!)));

        try
        {
            // GitHub OAuth endpoints require Accept: application/json (not the API accept header)
            var request2 = new HttpRequestMessage(HttpMethod.Post, _config.DeviceCodeUrl)
            {
                Content = content
            };
            request2.Headers.Accept.Clear();
            request2.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(request2, cancellationToken);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var deviceCodeResponse = JsonSerializer.Deserialize<GitHubDeviceCodeResponse>(responseJson, _jsonOptions);

            if (deviceCodeResponse == null)
            {
                throw new InvalidOperationException("Failed to parse device code response");
            }

            return deviceCodeResponse;
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Failed to initiate device code flow: {ex.Message}", ex);
        }
    }

    public async Task<GitHubDeviceAuthStatus> PollForAuthenticationAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        var pollRequest = new GitHubTokenPollRequest
        {
            ClientId = _config.ClientId,
            DeviceCode = deviceCode
        };

        var requestBody = new Dictionary<string, string>
        {
            ["client_id"] = pollRequest.ClientId,
            ["device_code"] = pollRequest.DeviceCode,
            ["grant_type"] = pollRequest.GrantType
        };

        var content = new FormUrlEncodedContent(requestBody);

        try
        {
            // GitHub OAuth endpoints require Accept: application/json
            var tokenRequest = new HttpRequestMessage(HttpMethod.Post, _config.TokenUrl)
            {
                Content = content
            };
            tokenRequest.Headers.Accept.Clear();
            tokenRequest.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(tokenRequest, cancellationToken);
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var tokenResponse = JsonSerializer.Deserialize<GitHubTokenResponse>(responseJson, _jsonOptions);
                if (tokenResponse != null && !string.IsNullOrEmpty(tokenResponse.AccessToken))
                {
                    return new GitHubDeviceAuthStatus
                    {
                        IsAuthenticated = true,
                        AccessToken = tokenResponse.AccessToken,
                        RefreshToken = tokenResponse.RefreshToken,
                        Scopes = tokenResponse.Scopes,
                        ExpiresAt = tokenResponse.ExpiresIn.HasValue
                            ? DateTime.UtcNow.AddSeconds(tokenResponse.ExpiresIn.Value)
                            : null,
                        CheckedAt = DateTime.UtcNow
                    };
                }
            }

            // Parse error response
            var errorResponse = ParseErrorResponse(responseJson);
            return new GitHubDeviceAuthStatus
            {
                IsAuthenticated = false,
                Error = errorResponse.error,
                ErrorDescription = errorResponse.errorDescription,
                CheckedAt = DateTime.UtcNow
            };
        }
        catch (HttpRequestException ex)
        {
            return new GitHubDeviceAuthStatus
            {
                IsAuthenticated = false,
                Error = "http_error",
                ErrorDescription = ex.Message,
                CheckedAt = DateTime.UtcNow
            };
        }
    }

    public async Task<GitHubDeviceAuthStatus> AuthenticateAsync(
        string[]? scopes = null,
        IProgress<GitHubAuthProgress>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        var progress = new GitHubAuthProgress
        {
            CurrentStep = GitHubAuthStep.Initializing,
            StatusMessage = "Initializing authentication..."
        };
        progressCallback?.Report(progress);

        try
        {
            // Step 1: Request device code
            progress.CurrentStep = GitHubAuthStep.RequestingDeviceCode;
            progress.StatusMessage = "Requesting device code from GitHub...";
            progressCallback?.Report(progress);

            var deviceCodeResponse = await InitiateDeviceCodeFlowAsync(scopes, cancellationToken);

            // Step 2: Display user instructions
            progress.CurrentStep = GitHubAuthStep.WaitingForUserAuthorization;
            progress.UserCode = deviceCodeResponse.UserCode;
            progress.VerificationUrl = deviceCodeResponse.VerificationUriComplete;
            progress.TimeRemaining = TimeSpan.FromSeconds(deviceCodeResponse.ExpiresIn);
            progress.StatusMessage = $"Visit {deviceCodeResponse.VerificationUri} and enter code: {deviceCodeResponse.UserCode}";
            progressCallback?.Report(progress);

            // Step 3: Poll for authentication
            progress.CurrentStep = GitHubAuthStep.PollingForToken;
            progressCallback?.Report(progress);

            var pollingDelay = TimeSpan.FromSeconds(Math.Max(deviceCodeResponse.Interval, _config.PollingIntervalSeconds));
            var maxAttempts = Math.Min(_config.MaxPollingAttempts, deviceCodeResponse.ExpiresIn / deviceCodeResponse.Interval);
            var startTime = DateTime.UtcNow;
            var expiresAt = startTime.AddSeconds(deviceCodeResponse.ExpiresIn);

            for (int attempt = 0; attempt < maxAttempts && DateTime.UtcNow < expiresAt; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var authStatus = await PollForAuthenticationAsync(deviceCodeResponse.DeviceCode, cancellationToken);

                if (authStatus.IsAuthenticated)
                {
                    // Step 4: Validate token
                    progress.CurrentStep = GitHubAuthStep.ValidatingToken;
                    progress.StatusMessage = "Validating authentication token...";
                    progressCallback?.Report(progress);

                    var validation = await ValidateTokenAsync(authStatus.AccessToken!, cancellationToken);
                    if (validation.IsValid)
                    {
                        // Store token
                        var storedToken = new GitHubStoredToken
                        {
                            AccessToken = SecretValue.From(authStatus.AccessToken),
                            RefreshToken = SecretValue.From(authStatus.RefreshToken),
                            Scopes = authStatus.Scopes,
                            CreatedAt = DateTime.UtcNow,
                            ExpiresAt = authStatus.ExpiresAt,
                            IsValid = true,
                            LastValidated = DateTime.UtcNow
                        };

                        await StoreTokenAsync(storedToken);

                        progress.CurrentStep = GitHubAuthStep.Complete;
                        progress.IsComplete = true;
                        progress.StatusMessage = "Authentication completed successfully!";
                        progressCallback?.Report(progress);

                        return authStatus;
                    }
                }

                if (authStatus.Error == "authorization_pending")
                {
                    // Continue polling
                    progress.TimeRemaining = expiresAt - DateTime.UtcNow;
                    progress.StatusMessage = $"Waiting for authorization... Time remaining: {progress.TimeRemaining?.ToString(@"mm\:ss")}";
                    progressCallback?.Report(progress);

                    await Task.Delay(pollingDelay, cancellationToken);
                    continue;
                }

                if (authStatus.Error == "slow_down")
                {
                    // Increase polling interval
                    pollingDelay = pollingDelay.Add(TimeSpan.FromSeconds(5));
                    await Task.Delay(pollingDelay, cancellationToken);
                    continue;
                }

                if (authStatus.Error == "expired_token" || authStatus.Error == "access_denied")
                {
                    progress.CurrentStep = GitHubAuthStep.Error;
                    progress.HasError = true;
                    progress.ErrorMessage = authStatus.ErrorDescription ?? authStatus.Error;
                    progressCallback?.Report(progress);

                    return authStatus;
                }
            }

            // Timeout
            var timeoutStatus = new GitHubDeviceAuthStatus
            {
                IsAuthenticated = false,
                Error = "timeout",
                ErrorDescription = "Authentication timed out",
                CheckedAt = DateTime.UtcNow
            };

            progress.CurrentStep = GitHubAuthStep.Error;
            progress.HasError = true;
            progress.ErrorMessage = "Authentication timed out";
            progressCallback?.Report(progress);

            return timeoutStatus;
        }
        catch (Exception ex)
        {
            progress.CurrentStep = GitHubAuthStep.Error;
            progress.HasError = true;
            progress.ErrorMessage = ex.Message;
            progressCallback?.Report(progress);

            return new GitHubDeviceAuthStatus
            {
                IsAuthenticated = false,
                Error = "exception",
                ErrorDescription = ex.Message,
                CheckedAt = DateTime.UtcNow
            };
        }
    }

    public async Task<GitHubTokenValidation> ValidateTokenAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        var originalAuth = _httpClient.DefaultRequestHeaders.Authorization;

        try
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", accessToken);

            var response = await _httpClient.GetAsync($"{_config.ApiBaseUrl}/user", cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var scopes = response.Headers.Contains("X-OAuth-Scopes")
                    ? response.Headers.GetValues("X-OAuth-Scopes").FirstOrDefault()?.Split(',').Select(s => s.Trim()).ToArray() ?? Array.Empty<string>()
                    : Array.Empty<string>();

                return new GitHubTokenValidation
                {
                    IsValid = true,
                    Scopes = scopes,
                    ValidatedAt = DateTime.UtcNow
                };
            }

            return new GitHubTokenValidation
            {
                IsValid = false,
                IsRejected = response.StatusCode == System.Net.HttpStatusCode.Unauthorized,
                ErrorMessage = $"Token validation failed: {response.StatusCode}",
                ValidatedAt = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            return new GitHubTokenValidation
            {
                IsValid = false,
                ErrorMessage = ex.Message,
                ValidatedAt = DateTime.UtcNow
            };
        }
        finally
        {
            _httpClient.DefaultRequestHeaders.Authorization = originalAuth;
        }
    }

    public async Task<bool> StoreTokenAsync(GitHubStoredToken token, string? associatedUser = null)
    {
        try
        {
            var key = GetTokenStorageKey(associatedUser);
            var tokenJson = JsonSerializer.Serialize(token, _persistenceOptions);
            await _configurationService.SetAsync(key, tokenJson, global: true, encrypt: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<GitHubStoredToken?> GetStoredTokenAsync(string? associatedUser = null)
    {
        try
        {
            var key = GetTokenStorageKey(associatedUser);
            var tokenJson = await _secrets.RevealAsync(key);

            if (string.IsNullOrEmpty(tokenJson))
            {
                return null;
            }

            return JsonSerializer.Deserialize<GitHubStoredToken>(tokenJson, _persistenceOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> DescribeStoredTokenKindAsync(string? associatedUser = null)
    {
        var token = (await GetStoredTokenAsync(associatedUser))?.AccessToken;
        if (token is not { HasValue: true } value) return null;
        return value.Reveal()!.StartsWith("ghp_", StringComparison.Ordinal) ? "PAT (ghp_)" : "OAuth (gho_)";
    }

    public async Task<GitHubTokenValidation> ValidateStoredTokenAsync(
        string? associatedUser = null, CancellationToken cancellationToken = default)
    {
        var stored = await GetStoredTokenAsync(associatedUser);
        if (stored is null || !stored.AccessToken.HasValue)
        {
            return new GitHubTokenValidation
            {
                IsValid = false,
                ErrorMessage = "No stored token found.",
                ValidatedAt = DateTime.UtcNow
            };
        }

        return await ValidateTokenAsync(stored.AccessToken.Reveal()!, cancellationToken);
    }

    public async Task<int?> GetRepositoryAccessStatusAsync(
        string owner, string repo, string? associatedUser = null, CancellationToken cancellationToken = default)
    {
        var stored = await GetStoredTokenAsync(associatedUser);
        if (stored is null || !stored.AccessToken.HasValue) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{_config.ApiBaseUrl}/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stored.AccessToken.Reveal());
            request.Headers.UserAgent.ParseAdd(_config.UserAgent);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> ClearStoredTokenAsync(string? associatedUser = null)
    {
        try
        {
            var key = GetTokenStorageKey(associatedUser);
            await _configurationService.DeleteAsync(key);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsAuthenticatedAsync(string? associatedUser = null)
    {
        var storedToken = await GetStoredTokenAsync(associatedUser);
        if (storedToken == null || !storedToken.IsValid)
        {
            return false;
        }

        // Check if token is expired
        if (storedToken.ExpiresAt.HasValue && storedToken.ExpiresAt.Value <= DateTime.UtcNow)
        {
            return false;
        }

        // Validate token if it hasn't been validated recently
        if (storedToken.LastValidated < DateTime.UtcNow.AddHours(-1))
        {
            var validation = await ValidateTokenAsync(storedToken.AccessToken.Reveal()!);
            if (validation.IsRejected)
            {
                // GitHub ends a token the moment another process on this machine renews it. What is
                // stored by then is the new login, and that one must not be deleted.
                if (await LoginRenewedElsewhereAsync(storedToken, associatedUser, wait: false) != null) return true;
                await ClearStoredTokenAsync(associatedUser);
                return false;
            }
            if (!validation.IsValid)
            {
                // The check failed, not the credential: a spent rate limit answers 403, and an outage
                // or no network says nothing at all. Deleting the token here logged both runner hosts
                // out on 2026-12-20. Keep it, leave LastValidated alone so the next call checks again.
                _logger.LogWarning("Could not re-validate the stored GitHub token ({Error}); keeping it", validation.ErrorMessage);
                return true;
            }

            // Update validation timestamp
            storedToken.LastValidated = DateTime.UtcNow;
            await StoreTokenAsync(storedToken, associatedUser);
        }

        return true;
    }

    /// <inheritdoc/>
    public async Task<GitHubStoredToken?> RefreshTokenAsync(string? associatedUser = null)
    {
        var storedToken = await GetStoredTokenAsync(associatedUser);
        var refreshed = await RefreshAsync(storedToken, associatedUser);
        if (refreshed != null || storedToken is not { RefreshToken.HasValue: true }) return refreshed;

        // A refresh token works once. When several runners share this login and start together, one
        // of them renews it and GitHub refuses the others, who then only have to use the new one.
        var renewed = await LoginRenewedElsewhereAsync(storedToken, associatedUser, wait: true);
        if (renewed != null)
            _logger.LogInformation("Another process renewed the GitHub login, it expires at {ExpiresAt}", renewed.ExpiresAt);
        return renewed;
    }

    /// <summary>How often, and how many times, a refused refresh looks for the login another process is about to store.</summary>
    internal TimeSpan RenewedElsewhereInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    private const int RenewedElsewhereLooks = 6;

    /// <summary>The stored login, when it is another one than <paramref name="tried"/> and has not expired.</summary>
    private async Task<GitHubStoredToken?> LoginRenewedElsewhereAsync(GitHubStoredToken tried, string? associatedUser, bool wait)
    {
        for (var look = 1; ; look++)
        {
            var stored = await GetStoredTokenAsync(associatedUser);
            if (stored is { IsValid: true, AccessToken.HasValue: true }
                && stored.AccessToken.Reveal() != tried.AccessToken.Reveal()
                && (stored.ExpiresAt is not { } expiresAt || expiresAt > DateTime.UtcNow))
            {
                return stored;
            }
            if (!wait || look >= RenewedElsewhereLooks) return null;
            await Task.Delay(RenewedElsewhereInterval);
        }
    }

    private async Task<GitHubStoredToken?> RefreshAsync(GitHubStoredToken? storedToken, string? associatedUser)
    {
        if (storedToken == null || !storedToken.RefreshToken.HasValue)
        {
            _logger.LogWarning("Cannot refresh token: {Reason}",
                storedToken == null ? "no stored token found" : "no refresh token available");
            return null;
        }

        try
        {
            ConfigureHttpClient();
            var requestBody = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("client_id", _config.ClientId),
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("refresh_token", storedToken.RefreshToken.Reveal()!)
            });

            var response = await _httpClient.PostAsync(_config.TokenUrl, requestBody);
            var content = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Token refresh HTTP failed: {StatusCode} {Response}", response.StatusCode, content);
                return null;
            }

            // Check for error in response body (GitHub returns 200 with error in body for some cases)
            if (content.Contains("error=") || content.Contains("\"error\""))
            {
                _logger.LogError("Token refresh returned error in body: {Response}", content);
                return null;
            }

            // Parse form-urlencoded or JSON response
            var tokenResponse = ParseTokenResponse(content);
            if (tokenResponse == null || string.IsNullOrEmpty(tokenResponse.AccessToken))
            {
                _logger.LogError("Token refresh returned no access token. Response: {Response}", content);
                return null;
            }

            _logger.LogInformation("Refresh response: expires_in={ExpiresIn}, has_refresh_token={HasRefresh}, scopes={Scopes}",
                tokenResponse.ExpiresIn, tokenResponse.RefreshToken != null, string.Join(",", tokenResponse.Scopes));

            // Default to 8 hours when GitHub omits expires_in, so proactive
            // refresh in the daemon poll loop is never accidentally disabled.
            const int defaultExpiresInSeconds = 8 * 60 * 60;

            var newToken = new GitHubStoredToken
            {
                AccessToken = SecretValue.From(tokenResponse.AccessToken),
                RefreshToken = tokenResponse.RefreshToken is null
                    ? storedToken.RefreshToken
                    : SecretValue.From(tokenResponse.RefreshToken),
                Scopes = tokenResponse.Scopes.Length > 0 ? tokenResponse.Scopes : storedToken.Scopes,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddSeconds(
                    tokenResponse.ExpiresIn ?? defaultExpiresInSeconds),
                IsValid = true,
                LastValidated = DateTime.UtcNow
            };

            _logger.LogInformation("Token refreshed successfully, new token expires at {ExpiresAt}", newToken.ExpiresAt);
            await StoreTokenAsync(newToken, associatedUser);
            return newToken;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Token refresh failed with exception");
            return null;
        }
    }

    private GitHubTokenResponse? ParseTokenResponse(string content)
    {
        // GitHub returns form-urlencoded by default, JSON if Accept header is set
        try
        {
            if (content.StartsWith("{"))
            {
                return System.Text.Json.JsonSerializer.Deserialize<GitHubTokenResponse>(content,
                    new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower
                    });
            }

            // Parse form-urlencoded
            var pairs = content.Split('&')
                .Select(p => p.Split('=', 2))
                .Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

            return new GitHubTokenResponse
            {
                AccessToken = pairs.GetValueOrDefault("access_token", ""),
                TokenType = pairs.GetValueOrDefault("token_type", ""),
                RefreshToken = pairs.GetValueOrDefault("refresh_token"),
                Scopes = pairs.GetValueOrDefault("scope", "").Split(',', StringSplitOptions.RemoveEmptyEntries),
                ExpiresIn = pairs.TryGetValue("expires_in", out var exp) && int.TryParse(exp, out var expInt) ? expInt : null
            };
        }
        catch
        {
            return null;
        }
    }

    private void ConfigureHttpClient()
    {
        _httpClient.DefaultRequestHeaders.Clear();
        _httpClient.DefaultRequestHeaders.Add("User-Agent", _config.UserAgent);
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/vnd.github.v3+json");
    }

    private static string GetTokenStorageKey(string? associatedUser = null)
    {
        return string.IsNullOrEmpty(associatedUser)
            ? "github.auth.token"
            : $"github.auth.token.{associatedUser}";
    }

    private static (string error, string? errorDescription) ParseErrorResponse(string responseJson)
    {
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            var root = document.RootElement;

            var error = root.TryGetProperty("error", out var errorElement)
                ? errorElement.GetString() ?? "unknown_error"
                : "unknown_error";

            var errorDescription = root.TryGetProperty("error_description", out var descElement)
                ? descElement.GetString()
                : null;

            return (error, errorDescription);
        }
        catch
        {
            return ("parse_error", "Failed to parse error response");
        }
    }
}