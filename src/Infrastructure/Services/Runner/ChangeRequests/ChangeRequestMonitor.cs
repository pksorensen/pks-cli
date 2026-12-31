using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner.ChangeRequests;

/// <summary>
/// Tells the platform how the pull requests are that its tasks wait for. The platform decides which
/// and how often; this only looks at those in the project's own repository. Independent of the job
/// poll, which stands still while a station runs.
/// </summary>
public sealed class ChangeRequestMonitor(
    IReadOnlyList<IChangeRequestReader> readers,
    IHttpClientFactory http,
    AgenticsRunnerRegistration registration,
    string? repositoryUrl,
    Func<Task<string?>> askForRepositoryUrl,
    Action<string> log)
{
    /// <summary>Tells the platform that this runner can read the project's pull requests.</summary>
    public const string Capability = "pr-monitor:v1";

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    /// <summary>For a platform that does not have the endpoint yet.</summary>
    internal static readonly TimeSpan UnsupportedInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RepositoryMaxAge = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Due(List<DueItem>? ChangeRequests);
    private sealed record DueItem(string? Url);

    private volatile RepositoryAddress? _repository = RepositoryAddress.Parse(repositoryUrl);
    private DateTime _repositoryAskedAt = DateTime.UtcNow;
    private readonly HashSet<string> _refused = [];

    private string Endpoint =>
        $"{registration.ApiBase}/api/owners/{registration.Owner}/projects/{registration.Project}/runners/change-requests";

    /// <summary>Whether a reader covers the project's host and has a credential. Does not use the network.</summary>
    public async Task<bool> CanReadAsync()
    {
        try
        {
            return ReaderFor(_repository) is { } reader && await reader.HasCredentialAsync();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Runs until <paramref name="ct"/> is cancelled, and never throws.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var delay = Interval;
        string? lastError = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                delay = await RunOnceAsync(ct) ? Interval : UnsupportedInterval;
                lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (ex.Message != lastError) log($"Pull request check failed: {ex.Message}");
                lastError = ex.Message;
                delay = delay * 2 < MaxBackoff ? delay * 2 : MaxBackoff;
            }

            await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>One round. False when the platform does not have the endpoint.</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _repositoryAskedAt > RepositoryMaxAge)
        {
            _repositoryAskedAt = DateTime.UtcNow;
            _repository = RepositoryAddress.Parse(await askForRepositoryUrl()) ?? _repository;
        }
        if (!await CanReadAsync()) return true;

        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", registration.Token);

        using var response = await client.GetAsync(Endpoint, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GET runners/change-requests returned {(int)response.StatusCode}");

        var due = await response.Content.ReadFromJsonAsync<Due>(Json, ct);
        foreach (var url in due?.ChangeRequests?.Select(item => item.Url).OfType<string>() ?? [])
        {
            var (report, failure) = await ReadAsync(url, ct);
            // One at a time, so that one the platform refuses does not take the others with it.
            using var answer = await client.PostAsJsonAsync(Endpoint, new
            {
                reports = report == null ? [] : new[] { report },
                failures = failure == null ? [] : new[] { new ChangeRequestFailure(url, failure) },
            }, Json, ct);
            if (answer.IsSuccessStatusCode) continue;
            var error = $"POST runners/change-requests returned {(int)answer.StatusCode}";
            if ((int)answer.StatusCode >= 500) throw new HttpRequestException(error);
            // About this one only, as when the project changed repository meanwhile. The others go on.
            if (_refused.Add(url)) log(error);
        }

        return true;
    }

    private async Task<ChangeRequestAnswer> ReadAsync(string url, CancellationToken ct)
    {
        // The address began as text an agent wrote. The platform checks it too, but it is this
        // machine's credential.
        var repository = _repository;
        if (repository == null || ChangeRequestAddress.Parse(url) is not { } address
            || !address.Repository.IsSameAs(repository) || ReaderFor(repository) is not { } reader)
            return ChangeRequestAnswer.Failed(ChangeRequestFailure.Error);

        try
        {
            return await reader.ReadAsync(address, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log($"Could not read a pull request on {reader.Host}: {ex.GetType().Name}");
            return ChangeRequestAnswer.Failed(ChangeRequestFailure.Error);
        }
    }

    private IChangeRequestReader? ReaderFor(RepositoryAddress? repository) =>
        repository == null ? null : readers.FirstOrDefault(r => r.Host.Equals(repository.Host, StringComparison.OrdinalIgnoreCase));
}
