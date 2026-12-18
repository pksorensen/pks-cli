using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// A Coolify lookup that could not produce a complete answer.
///
/// It exists so that an incomplete answer is never mistaken for a complete one. Until 2026-12 the
/// broker logged a warning and carried on whenever arvo's Coolify throttled it (Laravel's
/// <c>throttle:api</c>, 200 requests a minute per token), which registered an empty application
/// list or applications with a blank environment as if that were the truth. The deploy then failed
/// with "Proxy returned HTTP 404 for environment 'production'", a message that names the wrong
/// cause. Throwing this instead, and carrying its message to the job, is the whole point.
/// </summary>
public sealed class CoolifyLookupException : Exception
{
    public CoolifyLookupException(string message, string instanceUrl, bool rateLimited, int attempts,
        TimeSpan? retryAfter = null, Exception? inner = null)
        : base(message, inner)
    {
        InstanceUrl = instanceUrl;
        RateLimited = rateLimited;
        Attempts = attempts;
        RetryAfter = retryAfter;
    }

    public string InstanceUrl { get; }

    /// <summary>The last failure was an HTTP 429.</summary>
    public bool RateLimited { get; }

    /// <summary>How many requests were sent before giving up.</summary>
    public int Attempts { get; }

    /// <summary>The server's last <c>Retry-After</c>, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Whether trying the same thing again later can succeed. A 401 or 403 cannot.</summary>
    public bool Retryable { get; init; } = true;
}

/// <summary>Knobs for the Coolify lookup cache and its retry policy. The defaults are the production values.</summary>
public sealed class CoolifyLookupOptions
{
    /// <summary>How long the flat application list of one instance is trusted.</summary>
    public TimeSpan AppsTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the project list and each project's environment names are trusted.</summary>
    public TimeSpan ProjectsTtl { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The youngest a cached value may be and still be refetched because something was missing from it.
    /// Most dispatched jobs belong to repositories with no Coolify application at all, so without this
    /// floor every such dispatch would turn a cache miss into a fresh fetch and the cache would buy nothing.
    /// </summary>
    public TimeSpan MinRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Retries after the first attempt, for 429, 5xx, timeouts and non-JSON bodies.</summary>
    public int MaxRetries { get; set; } = 5;

    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The longest single <c>Retry-After</c> honoured. Laravel's throttle window is one minute.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The total waiting one request may do across all its retries before it gives up.</summary>
    public TimeSpan MaxTotalWait { get; set; } = TimeSpan.FromSeconds(75);

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>Where a cached read came from — logged, because "one cached lookup" is what verification looks for.</summary>
public enum CoolifyCacheSource
{
    /// <summary>Served from cache, no request sent.</summary>
    Hit,

    /// <summary>This caller's refresh went to Coolify and succeeded.</summary>
    Fetched,

    /// <summary>Another caller's in-flight refresh was joined and succeeded.</summary>
    Shared,

    /// <summary>The refresh failed and an older value was served instead.</summary>
    Stale
}

public readonly record struct CoolifyCacheRead<T>(T Value, CoolifyCacheSource Source, Exception? RefreshError = null);

/// <summary>
/// One cached value with single-flight refresh and stale-on-error.
///
/// Single-flight matters more than the TTL here. A release run dispatches three or four jobs within
/// seconds of each other, and every one of them used to walk arvo's whole Coolify on its own — about
/// 110 requests each against a 200-a-minute budget. With the refresh shared, concurrent dispatches
/// cost one walk between them, and a failure is shared too instead of being retried once per caller.
/// </summary>
internal sealed class SingleFlightCache<T> where T : class
{
    private readonly object _gate = new();
    private T? _value;
    private DateTimeOffset _fetchedAt;
    private Task<T>? _inflight;

    public T? Peek(out DateTimeOffset fetchedAt)
    {
        lock (_gate)
        {
            fetchedAt = _fetchedAt;
            return _value;
        }
    }

    public bool IsFresh(TimeProvider time, TimeSpan ttl)
    {
        lock (_gate)
            return _value != null && time.GetUtcNow() - _fetchedAt < ttl;
    }

    public void Invalidate()
    {
        lock (_gate)
            _fetchedAt = DateTimeOffset.MinValue;
    }

    /// <param name="force">
    /// Refetch even though the value is within its TTL — because the caller looked for something and it
    /// was not there. Still refused when the value is younger than <paramref name="minRefreshInterval"/>.
    /// </param>
    public async Task<CoolifyCacheRead<T>> GetAsync(
        Func<Task<T>> fetch, TimeProvider time, TimeSpan ttl, bool force, TimeSpan minRefreshInterval)
    {
        Task<T> task;
        bool joined;

        lock (_gate)
        {
            if (_value != null)
            {
                var age = time.GetUtcNow() - _fetchedAt;
                if ((!force && age < ttl) || (force && age < minRefreshInterval))
                    return new CoolifyCacheRead<T>(_value, CoolifyCacheSource.Hit);
            }

            joined = _inflight != null;
            task = _inflight ??= FetchAndStoreAsync(fetch, time);
        }

        try
        {
            var value = await task.ConfigureAwait(false);
            return new CoolifyCacheRead<T>(value, joined ? CoolifyCacheSource.Shared : CoolifyCacheSource.Fetched);
        }
        catch (Exception ex)
        {
            T? stale;
            lock (_gate)
                stale = _value;

            if (stale != null)
                return new CoolifyCacheRead<T>(stale, CoolifyCacheSource.Stale, ex);

            throw;
        }
    }

    private async Task<T> FetchAndStoreAsync(Func<Task<T>> fetch, TimeProvider time)
    {
        // Leave the lock before running anything: a fetch that completed synchronously would otherwise
        // clear _inflight before the caller assigned it, leaving a finished task parked there for good.
        await Task.Yield();

        try
        {
            var value = await fetch().ConfigureAwait(false);
            lock (_gate)
            {
                _value = value;
                _fetchedAt = time.GetUtcNow();
            }
            return value;
        }
        finally
        {
            lock (_gate)
                _inflight = null;
        }
    }
}

/// <summary>
/// GET against a Coolify API with bounded, jittered retries that honour <c>Retry-After</c>.
/// </summary>
internal sealed class CoolifyApiClient
{
    private readonly HttpClient _http;
    private readonly CoolifyLookupOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Random _random;
    private readonly Action<string>? _trace;
    private long _requests;

    public CoolifyApiClient(HttpClient http, CoolifyLookupOptions options,
        Func<TimeSpan, CancellationToken, Task> delay, Random random, Action<string>? trace)
    {
        _http = http;
        _options = options;
        _delay = delay;
        _random = random;
        _trace = trace;
    }

    /// <summary>Requests sent since construction, retries included.</summary>
    public long RequestCount => Interlocked.Read(ref _requests);

    public async Task<JsonDocument> GetJsonAsync(CoolifyInstance instance, string path, CancellationToken ct = default)
    {
        var baseUrl = instance.Url.TrimEnd('/');
        var url = baseUrl + path;
        var waited = TimeSpan.Zero;
        var rateLimited = false;
        TimeSpan? lastRetryAfter = null;
        string lastProblem = "";
        Exception? lastException = null;

        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.Token);
                // Without this Laravel renders its throttle and error pages as HTML, which is how a
                // non-JSON body reached the deploy action's jq and killed the step.
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_options.RequestTimeout);

                Interlocked.Increment(ref _requests);
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return JsonDocument.Parse(body);
                    }
                    catch (JsonException ex)
                    {
                        lastProblem = $"HTTP {status} with a non-JSON body ({Excerpt(body)})";
                        lastException = ex;
                        rateLimited = false;
                    }
                }
                else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    rateLimited = true;
                    retryAfter = ReadRetryAfter(response, _options.MaxRetryAfter);
                    lastRetryAfter = retryAfter ?? lastRetryAfter;
                    lastProblem = "HTTP 429";
                }
                else if (status >= 500)
                {
                    rateLimited = false;
                    lastProblem = $"HTTP {status}";
                }
                else
                {
                    // 401, 403, 404: asking again will not change the answer.
                    throw new CoolifyLookupException(
                        $"Coolify API answered HTTP {status} for {url} ({Excerpt(body)})",
                        baseUrl, rateLimited: false, attempts: attempt)
                    { Retryable = false };
                }
            }
            catch (CoolifyLookupException)
            {
                throw;
            }
            catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !ct.IsCancellationRequested)
            {
                rateLimited = false;
                lastProblem = ex is HttpRequestException ? $"request failed: {ex.Message}" : "request timed out";
                lastException = ex;
            }

            var retriesUsed = attempt - 1;
            var delay = retryAfter ?? Backoff(retriesUsed);
            delay += Jitter(delay);

            if (retriesUsed >= _options.MaxRetries || waited + delay > _options.MaxTotalWait)
            {
                var message = rateLimited
                    ? $"Coolify API rate-limited (429) after {attempt} attempts in {waited.TotalSeconds:0}s on {url}"
                    : $"Coolify API failed after {attempt} attempts in {waited.TotalSeconds:0}s on {url}: {lastProblem}";
                _trace?.Invoke(message);
                throw new CoolifyLookupException(message, baseUrl, rateLimited, attempt, lastRetryAfter, lastException);
            }

            _trace?.Invoke(
                $"{lastProblem} from {url}; retry {retriesUsed + 1}/{_options.MaxRetries} in {delay.TotalSeconds:0.0}s" +
                (retryAfter != null ? " (Retry-After)" : ""));

            await _delay(delay, ct).ConfigureAwait(false);
            waited += delay;
        }
    }

    private TimeSpan Backoff(int retriesUsed)
    {
        var ms = _options.BaseBackoff.TotalMilliseconds * Math.Pow(2, retriesUsed);
        return TimeSpan.FromMilliseconds(Math.Min(ms, _options.MaxBackoff.TotalMilliseconds));
    }

    /// <summary>Up to a quarter of the delay plus half a second, so concurrent waiters do not return in lockstep.</summary>
    private TimeSpan Jitter(TimeSpan delay)
    {
        double next;
        lock (_random)
            next = _random.NextDouble();
        return TimeSpan.FromMilliseconds(next * (delay.TotalMilliseconds / 4 + 500));
    }

    internal static TimeSpan? ReadRetryAfter(HttpResponseMessage response, TimeSpan cap)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? value = null;

        if (header?.Delta is { } delta)
            value = delta;
        else if (header?.Date is { } date)
            value = date - DateTimeOffset.UtcNow;
        else if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resets) &&
                 long.TryParse(resets.FirstOrDefault(), out var epoch))
            value = DateTimeOffset.FromUnixTimeSeconds(epoch) - DateTimeOffset.UtcNow;

        if (value == null)
            return null;
        if (value < TimeSpan.Zero)
            return TimeSpan.Zero;
        return value > cap ? cap : value;
    }

    internal static string Excerpt(string body)
    {
        var text = (body ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return text.Length <= 120 ? text : text[..120] + "…";
    }
}
