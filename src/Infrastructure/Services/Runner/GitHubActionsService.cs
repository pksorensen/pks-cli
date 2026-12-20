using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Service for interacting with GitHub Actions API endpoints (JIT runners, workflow runs, permissions)
/// </summary>
public class GitHubActionsService : IGitHubActionsService
{
    private readonly IGitHubApiClient _apiClient;
    private readonly IGitHubAuthenticationService _authService;

    public GitHubActionsService(IGitHubApiClient apiClient, IGitHubAuthenticationService authService)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
    }

    private async Task EnsureAuthenticatedAsync()
    {
        // Always pull the latest token from storage. The runner daemon shares
        // storage but not its IGitHubApiClient instance with this service —
        // each singleton consumer receives a separate transient client from
        // AddHttpClient. After a refresh the daemon updates its own client and
        // writes the new token to storage; without re-reading here, this
        // service would keep submitting the revoked old token, GitHub would
        // 401 it, the daemon would refresh again, and the cycle would never
        // settle.
        var storedToken = await _authService.GetStoredTokenAsync();
        if (storedToken != null && storedToken.AccessToken.HasValue)
        {
            _apiClient.SetAuthenticationToken(storedToken.AccessToken);
        }
    }

    /// <inheritdoc />
    public async Task<GitHubJitRunnerConfig> GenerateJitConfigAsync(
        string owner,
        string repo,
        string name,
        string[] labels,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        var endpoint = $"repos/{owner}/{repo}/actions/runners/generate-jitconfig";

        var body = new
        {
            name,
            runner_group_id = 1,
            labels
        };

        var response = await _apiClient.PostAsync<GitHubJitRunnerConfigResponse>(endpoint, body, cancellationToken);

        if (response == null)
        {
            throw new GitHubApiException("Failed to generate JIT runner config: null response", System.Net.HttpStatusCode.InternalServerError);
        }

        return new GitHubJitRunnerConfig
        {
            RunnerId = response.Runner.Id,
            EncodedJitConfig = response.EncodedJitConfig
        };
    }

    /// <inheritdoc />
    public async Task<bool> DeleteRunnerAsync(
        string owner,
        string repo,
        int runnerId,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        var endpoint = $"repos/{owner}/{repo}/actions/runners/{runnerId}";
        return await _apiClient.DeleteAsync(endpoint, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<QueuedWorkflowRun>> GetQueuedRunsAsync(
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        var endpoint = $"repos/{owner}/{repo}/actions/runs?status=queued&per_page=10";

        var response = await _apiClient.GetAsync<WorkflowRunsResponse>(endpoint, cancellationToken);

        return response?.WorkflowRuns ?? new List<QueuedWorkflowRun>();
    }

    /// <inheritdoc />
    public async Task<bool> CheckAdminPermissionAsync(
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureAuthenticatedAsync();
            var endpoint = $"repos/{owner}/{repo}";
            var response = await _apiClient.GetAsync<GitHubRepositoryResponse>(endpoint, cancellationToken);

            return response?.Permissions?.Admin ?? false;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<(bool IsInstalled, bool HasAdmin)> CheckAppInstallationAsync(
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureAuthenticatedAsync();
            var endpoint = $"repos/{owner}/{repo}";
            var response = await _apiClient.GetAsync<GitHubRepositoryResponse>(endpoint, cancellationToken);

            if (response == null)
                return (false, false);

            // If we get a response, the app is installed (or the token has access)
            var hasAdmin = response.Permissions?.Admin ?? false;
            return (true, hasAdmin);
        }
        catch (GitHubApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // 404 means app is not installed on this repo
            return (false, false);
        }
        catch (GitHubApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            // 403 means app is installed but doesn't have sufficient permissions
            return (true, false);
        }
        catch
        {
            return (false, false);
        }
    }

    /// <inheritdoc />
    public async Task<List<WorkflowJob>> GetJobsForRunAsync(
        string owner, string repo, long runId,
        CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        var endpoint = $"repos/{owner}/{repo}/actions/runs/{runId}/jobs?filter=latest&per_page=100";

        var response = await _apiClient.GetAsync<WorkflowJobsResponse>(endpoint, cancellationToken);
        return response?.Jobs ?? new List<WorkflowJob>();
    }

    /// <inheritdoc />
    public async Task<ClaimRefResult> TryCreateRefAsync(
        string owner, string repo, string name, string sha, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        try
        {
            await _apiClient.PostAsync<GitRefResponse>(
                $"repos/{owner}/{repo}/git/refs", new { @ref = $"refs/{name}", sha }, cancellationToken);
            return ClaimRefResult.Created;
        }
        catch (GitHubApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            // 422 is both "Reference already exists" and "Object does not exist" (a sha this
            // repository does not have). Only the first is a claim held by someone else.
            return ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                ? ClaimRefResult.Exists
                : ClaimRefResult.Invalid;
        }
        catch (GitHubApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden
                                                or System.Net.HttpStatusCode.NotFound
                                            && !ex.IsRateLimit)
        {
            return ClaimRefResult.NotPermitted;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteRefAsync(
        string owner, string repo, string name, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        return await _apiClient.DeleteAsync($"repos/{owner}/{repo}/git/refs/{name}", cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListRefsAsync(
        string owner, string repo, string prefix, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        var refs = await _apiClient.GetAsync<List<GitRefResponse>>(
            $"repos/{owner}/{repo}/git/matching-refs/{prefix}", cancellationToken);
        return refs?.Select(r => r.Ref).ToList() ?? new List<string>();
    }

    /// <inheritdoc />
    public async Task<WorkflowJob?> GetJobAsync(
        string owner, string repo, long jobId, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        try
        {
            return await _apiClient.GetAsync<WorkflowJob>($"repos/{owner}/{repo}/actions/jobs/{jobId}", cancellationToken);
        }
        catch (GitHubApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetDefaultBranchShaAsync(
        string owner, string repo, CancellationToken cancellationToken = default)
    {
        await EnsureAuthenticatedAsync();
        try
        {
            var commit = await _apiClient.GetAsync<CommitResponse>($"repos/{owner}/{repo}/commits/HEAD", cancellationToken);
            return string.IsNullOrEmpty(commit?.Sha) ? null : commit.Sha;
        }
        catch (GitHubApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Conflict
                                                or System.Net.HttpStatusCode.NotFound)
        {
            return null; // 409: the repository is empty
        }
    }

    private sealed class CommitResponse
    {
        public string Sha { get; set; } = string.Empty;
    }

    private sealed class GitRefResponse
    {
        public string Ref { get; set; } = string.Empty;
    }
}
