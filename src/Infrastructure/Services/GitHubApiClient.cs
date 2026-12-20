using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services;

/// <summary>
/// Interface for GitHub API client with comprehensive functionality
/// </summary>
public interface IGitHubApiClient
{
    /// <summary>
    /// Sends a GET request to the GitHub API
    /// </summary>
    Task<T?> GetAsync<T>(string endpoint, CancellationToken cancellationToken = default) where T : class;

    /// <summary>
    /// Sends a POST request to the GitHub API
    /// </summary>
    Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class;

    /// <summary>
    /// Sends a PUT request to the GitHub API
    /// </summary>
    Task<T?> PutAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class;

    /// <summary>
    /// Sends a PATCH request to the GitHub API
    /// </summary>
    Task<T?> PatchAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class;

    /// <summary>
    /// Sends a DELETE request to the GitHub API
    /// </summary>
    Task<bool> DeleteAsync(string endpoint, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets current rate limit information
    /// </summary>
    Task<GitHubRateLimit> GetRateLimitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the authentication token for API requests
    /// </summary>
    void SetAuthenticationToken(string accessToken);

    /// <summary>
    /// Sets the authentication token from a stored credential. This overload exists so the command
    /// layer can authenticate the client without ever holding the plaintext token — the reveal happens
    /// here, inside the service. A credential-less value clears the header rather than sending an
    /// empty one, so "not authenticated" fails as 401 instead of a malformed request.
    /// </summary>
    void SetAuthenticationToken(SecretValue accessToken);

    /// <summary>
    /// Clears the authentication token
    /// </summary>
    void ClearAuthenticationToken();

    /// <summary>
    /// Gets current authentication status
    /// </summary>
    bool IsAuthenticated { get; }
}

/// <summary>
/// Comprehensive GitHub API client with retry logic, rate limiting, and error handling
/// </summary>
public class GitHubApiClient : IGitHubApiClient, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly GitHubAuthConfig _config;
    private readonly GitHubRetryPolicy _retryPolicy;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly SemaphoreSlim _rateLimitSemaphore;
    private string? _accessToken;

    // Conditional-GET cache: endpoint -> (ETag, body) of the last 200. A 304 Not Modified does
    // not count against GitHub's primary rate limit, and the runner daemon re-polls every
    // registered repository on a fixed interval, so revalidating is what keeps many repositories
    // inside one token's hourly quota. Bodies are tied to the credential that read them, so a
    // token change empties the cache. Bounded: cleared wholesale when it grows past the cap.
    private const int EtagCacheCap = 1024;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string ETag, string Body)> _etagCache = new();
    private GitHubRateLimit? _cachedRateLimit;
    private DateTime _rateLimitCacheExpiry;

    public bool IsAuthenticated => !string.IsNullOrEmpty(_accessToken);

    public GitHubApiClient(
        HttpClient httpClient,
        GitHubAuthConfig? config = null,
        GitHubRetryPolicy? retryPolicy = null)
    {
        _httpClient = httpClient;
        _config = config ?? new GitHubAuthConfig();
        _retryPolicy = retryPolicy ?? new GitHubRetryPolicy();
        _rateLimitSemaphore = new SemaphoreSlim(1, 1);

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        ConfigureHttpClient();
    }

    public async Task<T?> GetAsync<T>(string endpoint, CancellationToken cancellationToken = default) where T : class
    {
        return await ExecuteWithRetryAsync<T>(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                if (_etagCache.TryGetValue(endpoint, out var cached))
                    request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
                return _httpClient.SendAsync(request, cancellationToken);
            },
            cancellationToken,
            etagKey: endpoint);
    }

    public async Task<T?> PostAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class
    {
        var content = CreateJsonContent(body);
        return await ExecuteWithRetryAsync<T>(
            () => _httpClient.PostAsync(endpoint, content, cancellationToken),
            cancellationToken);
    }

    public async Task<T?> PutAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class
    {
        var content = CreateJsonContent(body);
        return await ExecuteWithRetryAsync<T>(
            () => _httpClient.PutAsync(endpoint, content, cancellationToken),
            cancellationToken);
    }

    public async Task<T?> PatchAsync<T>(string endpoint, object? body = null, CancellationToken cancellationToken = default) where T : class
    {
        var content = CreateJsonContent(body);
        var request = new HttpRequestMessage(new HttpMethod("PATCH"), endpoint) { Content = content };
        return await ExecuteWithRetryAsync<T>(
            () => _httpClient.SendAsync(request, cancellationToken),
            cancellationToken);
    }

    public async Task<bool> DeleteAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        try
        {
            await ExecuteWithRetryAsync<object>(
                () => _httpClient.DeleteAsync(endpoint, cancellationToken),
                cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<GitHubRateLimit> GetRateLimitAsync(CancellationToken cancellationToken = default)
    {
        // Return cached rate limit if still valid
        if (_cachedRateLimit != null && DateTime.UtcNow < _rateLimitCacheExpiry)
        {
            return _cachedRateLimit;
        }

        try
        {
            var response = await _httpClient.GetAsync("rate_limit", cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            using var document = JsonDocument.Parse(content);
            var coreLimit = document.RootElement.GetProperty("resources").GetProperty("core");

            var rateLimit = new GitHubRateLimit
            {
                Limit = coreLimit.GetProperty("limit").GetInt32(),
                Remaining = coreLimit.GetProperty("remaining").GetInt32(),
                Used = coreLimit.GetProperty("used").GetInt32(),
                ResetTime = DateTimeOffset.FromUnixTimeSeconds(coreLimit.GetProperty("reset").GetInt64()).DateTime,
                Resource = "core"
            };

            _cachedRateLimit = rateLimit;
            _rateLimitCacheExpiry = DateTime.UtcNow.AddMinutes(1);

            return rateLimit;
        }
        catch
        {
            // Return default rate limit if API call fails
            return new GitHubRateLimit
            {
                Limit = 5000,
                Remaining = 5000,
                Used = 0,
                ResetTime = DateTime.UtcNow.AddHours(1),
                Resource = "core"
            };
        }
    }

    public void SetAuthenticationToken(string accessToken)
    {
        if (!string.Equals(_accessToken, accessToken, StringComparison.Ordinal))
            _etagCache.Clear();
        _accessToken = accessToken;
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", accessToken);
    }

    public void SetAuthenticationToken(SecretValue accessToken)
    {
        if (!accessToken.HasValue)
        {
            ClearAuthenticationToken();
            return;
        }
        SetAuthenticationToken(accessToken.Reveal()!);
    }

    public void ClearAuthenticationToken()
    {
        _etagCache.Clear();
        _accessToken = null;
        _httpClient.DefaultRequestHeaders.Authorization = null;
    }

    private async Task<T?> ExecuteWithRetryAsync<T>(
        Func<Task<HttpResponseMessage>> requestFunc,
        CancellationToken cancellationToken,
        string? etagKey = null) where T : class
    {
        Exception? lastException = null;

        for (int attempt = 0; attempt <= _retryPolicy.MaxRetries; attempt++)
        {
            try
            {
                // Check rate limiting before request
                if (_retryPolicy.HandleRateLimiting)
                {
                    await HandleRateLimitingAsync(cancellationToken);
                }

                var response = await requestFunc();

                // Update rate limit cache from response headers
                UpdateRateLimitFromHeaders(response);

                if (etagKey != null && response.StatusCode == HttpStatusCode.NotModified)
                {
                    // The entry can vanish between sending and here (token change, cap reset);
                    // ask again without a validator rather than fail the call.
                    if (!_etagCache.TryGetValue(etagKey, out var unchanged))
                    {
                        if (attempt < _retryPolicy.MaxRetries) continue;
                        return default(T);
                    }
                    return string.IsNullOrEmpty(unchanged.Body)
                        ? default(T)
                        : JsonSerializer.Deserialize<T>(unchanged.Body, _jsonOptions);
                }

                // Handle specific HTTP status codes
                if (response.IsSuccessStatusCode)
                {
                    if (typeof(T) == typeof(object))
                    {
                        return default(T); // For DELETE operations
                    }

                    var content = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (etagKey != null)
                        RememberEtag(etagKey, response, content);
                    if (string.IsNullOrEmpty(content))
                    {
                        return default(T);
                    }

                    return JsonSerializer.Deserialize<T>(content, _jsonOptions);
                }

                var primaryRateLimit = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues)
                    && remainingValues.FirstOrDefault() == "0";
                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter is null && response.Headers.RetryAfter?.Date is { } retryDate)
                    retryAfter = retryDate - DateTimeOffset.UtcNow;
                var rateLimitResetAt = primaryRateLimit ? GetRateLimitResetTime(response) : (DateTime?)null;

                // Short rate-limit waits are cheap enough to absorb inside one API call. Long waits
                // are surfaced with reset metadata so daemon callers can pause the whole poll loop
                // instead of every registration independently retrying every 30 seconds.
                if ((primaryRateLimit || response.StatusCode == HttpStatusCode.TooManyRequests || retryAfter > TimeSpan.Zero)
                    && attempt < _retryPolicy.MaxRetries)
                {
                    var waitTime = retryAfter ?? (rateLimitResetAt - DateTime.UtcNow);
                    if (waitTime > TimeSpan.Zero && waitTime <= _retryPolicy.MaxDelay)
                    {
                        await Task.Delay(waitTime.Value, cancellationToken);
                        continue;
                    }
                }

                // Handle other retryable status codes
                if (IsRetryableStatusCode(response.StatusCode) && attempt < _retryPolicy.MaxRetries)
                {
                    var delay = CalculateRetryDelay(attempt);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                // Handle non-retryable errors
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                var error = ParseApiError(errorContent);
                var messageSaysRateLimit = error.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                throw new GitHubApiException(
                    $"GitHub API error: {error.Message}",
                    response.StatusCode,
                    error,
                    isRateLimit: primaryRateLimit || response.StatusCode == HttpStatusCode.TooManyRequests || retryAfter > TimeSpan.Zero || messageSaysRateLimit,
                    rateLimitResetAt: rateLimitResetAt,
                    retryAfter: retryAfter);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (attempt < _retryPolicy.MaxRetries)
            {
                lastException = ex;
                var delay = CalculateRetryDelay(attempt);
                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex) when (!(ex is GitHubApiException))
            {
                lastException = ex;
                break;
            }
        }

        throw new GitHubApiException(
            $"GitHub API request failed after {_retryPolicy.MaxRetries + 1} attempts",
            HttpStatusCode.InternalServerError,
            lastException);
    }

    private async Task HandleRateLimitingAsync(CancellationToken cancellationToken)
    {
        await _rateLimitSemaphore.WaitAsync(cancellationToken);
        try
        {
            var rateLimit = await GetRateLimitAsync(cancellationToken);

            if (rateLimit.Remaining <= 1)
            {
                var waitTime = rateLimit.ResetTime - DateTime.UtcNow;
                if (waitTime > TimeSpan.Zero && waitTime < _retryPolicy.MaxDelay)
                {
                    await Task.Delay(waitTime, cancellationToken);
                }
            }
        }
        finally
        {
            _rateLimitSemaphore.Release();
        }
    }

    private void UpdateRateLimitFromHeaders(HttpResponseMessage response)
    {
        try
        {
            if (response.Headers.TryGetValues("X-RateLimit-Limit", out var limitValues) &&
                response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) &&
                response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues))
            {
                _cachedRateLimit = new GitHubRateLimit
                {
                    Limit = int.Parse(limitValues.First()),
                    Remaining = int.Parse(remainingValues.First()),
                    Used = int.Parse(limitValues.First()) - int.Parse(remainingValues.First()),
                    ResetTime = DateTimeOffset.FromUnixTimeSeconds(long.Parse(resetValues.First())).DateTime,
                    Resource = "core"
                };
                _rateLimitCacheExpiry = DateTime.UtcNow.AddMinutes(1);
            }
        }
        catch
        {
            // Ignore header parsing errors
        }
    }

    private static DateTime GetRateLimitResetTime(HttpResponseMessage response)
    {
        try
        {
            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues))
            {
                var resetUnixTime = long.Parse(resetValues.First());
                return DateTimeOffset.FromUnixTimeSeconds(resetUnixTime).DateTime;
            }
        }
        catch
        {
            // Ignore parsing errors
        }

        return DateTime.UtcNow.AddMinutes(1);
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.InternalServerError ||
               statusCode == HttpStatusCode.BadGateway ||
               statusCode == HttpStatusCode.ServiceUnavailable ||
               statusCode == HttpStatusCode.GatewayTimeout ||
               statusCode == HttpStatusCode.RequestTimeout;
    }

    private TimeSpan CalculateRetryDelay(int attempt)
    {
        var delay = TimeSpan.FromTicks((long)(_retryPolicy.BaseDelay.Ticks * Math.Pow(_retryPolicy.BackoffMultiplier, attempt)));
        return delay > _retryPolicy.MaxDelay ? _retryPolicy.MaxDelay : delay;
    }

    private static GitHubApiError ParseApiError(string errorContent)
    {
        try
        {
            return JsonSerializer.Deserialize<GitHubApiError>(errorContent, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? new GitHubApiError { Message = "Unknown API error" };
        }
        catch
        {
            return new GitHubApiError { Message = errorContent };
        }
    }

    private StringContent? CreateJsonContent(object? body)
    {
        if (body == null)
        {
            return null;
        }

        var json = JsonSerializer.Serialize(body, _jsonOptions);
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    private void RememberEtag(string endpoint, HttpResponseMessage response, string content)
    {
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrEmpty(etag))
        {
            _etagCache.TryRemove(endpoint, out _);
            return;
        }
        if (_etagCache.Count >= EtagCacheCap && !_etagCache.ContainsKey(endpoint))
            _etagCache.Clear();
        _etagCache[endpoint] = (etag, content);
    }

    private void ConfigureHttpClient()
    {
        _httpClient.BaseAddress = new Uri(_config.ApiBaseUrl);
        _httpClient.DefaultRequestHeaders.Clear();
        _httpClient.DefaultRequestHeaders.Add("User-Agent", _config.UserAgent);
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/vnd.github.v3+json");
    }

    public void Dispose()
    {
        _rateLimitSemaphore?.Dispose();
    }
}

/// <summary>
/// Exception thrown by GitHub API operations
/// </summary>
public class GitHubApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public GitHubApiError? ApiError { get; }
    public bool IsRateLimit { get; }
    public DateTime? RateLimitResetAt { get; }
    public TimeSpan? RetryAfter { get; }

    public GitHubApiException(
        string message,
        HttpStatusCode statusCode,
        GitHubApiError? apiError = null,
        bool isRateLimit = false,
        DateTime? rateLimitResetAt = null,
        TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        ApiError = apiError;
        IsRateLimit = isRateLimit;
        RateLimitResetAt = rateLimitResetAt;
        RetryAfter = retryAfter;
    }

    public GitHubApiException(string message, HttpStatusCode statusCode, Exception? innerException)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}
