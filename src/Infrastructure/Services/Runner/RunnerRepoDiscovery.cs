using System.Net;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// A repository the signed-in identity can see, with the two facts that decide whether the
/// devcontainer runner can serve it: admin permission (GitHub only issues JIT runner tokens to
/// admins, so <c>register</c> refuses without it) and a devcontainer definition at one of the two
/// paths <c>devcontainer up</c> picks up by default.
/// </summary>
public sealed record RunnerRepoCandidate(
    string Owner,
    string Name,
    bool IsAdmin,
    bool HasDevcontainer,
    bool IsPrivate,
    bool IsArchived)
{
    public string FullName => $"{Owner}/{Name}";

    /// <summary>Admin, not archived, and has a devcontainer.</summary>
    public bool IsEligible => IsAdmin && HasDevcontainer && !IsArchived;
}

public interface IRunnerRepoDiscovery
{
    /// <summary>
    /// Lists the repositories the authenticated client can reach. The client must already carry a
    /// token. Repositories the Agentics Live app is installed on are listed through the app's
    /// installations; a Personal Access Token, which has no installations, falls back to
    /// <c>/user/repos</c>.
    /// </summary>
    Task<List<RunnerRepoCandidate>> DiscoverAsync(IProgress<string>? progress = null, CancellationToken ct = default);
}

public sealed class RunnerRepoDiscovery : IRunnerRepoDiscovery
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int ProbeConcurrency = 6;

    private readonly IGitHubApiClient _api;

    public RunnerRepoDiscovery(IGitHubApiClient api)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
    }

    public async Task<List<RunnerRepoCandidate>> DiscoverAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("Listing repositories...");
        var repos = await ListViaInstallationsAsync(ct) ?? await ListViaUserReposAsync(ct);

        // Same repo can appear through more than one installation.
        var unique = repos
            .GroupBy(r => r.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        progress?.Report($"Looking for devcontainer definitions in {unique.Count} repositories...");
        using var gate = new SemaphoreSlim(ProbeConcurrency);
        var probes = unique.Select(async r =>
        {
            // Archived repos cannot run jobs, and repos we cannot administer cannot be registered:
            // skip the API calls for both.
            if (r.IsArchived || !r.IsAdmin) return r;
            await gate.WaitAsync(ct);
            try { return r with { HasDevcontainer = await HasDevcontainerAsync(r.Owner, r.Name, ct) }; }
            finally { gate.Release(); }
        });

        var result = await Task.WhenAll(probes);
        return result
            .OrderBy(r => r.Owner, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Null when the token cannot list app installations (a PAT): the caller falls back.</summary>
    private async Task<List<RunnerRepoCandidate>?> ListViaInstallationsAsync(CancellationToken ct)
    {
        JsonNode? installations;
        try
        {
            installations = await _api.GetAsync<JsonNode>($"user/installations?per_page={PageSize}", ct);
        }
        catch (GitHubApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized
                                              or HttpStatusCode.Forbidden
                                              or HttpStatusCode.NotFound)
        {
            return null;
        }

        var ids = (installations?["installations"] as JsonArray ?? new JsonArray())
            .Select(i => i?["id"]?.GetValue<long>())
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToList();
        if (ids.Count == 0) return null;

        var repos = new List<RunnerRepoCandidate>();
        foreach (var id in ids)
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var resp = await _api.GetAsync<JsonNode>(
                    $"user/installations/{id}/repositories?per_page={PageSize}&page={page}", ct);
                var items = resp?["repositories"] as JsonArray ?? new JsonArray();
                repos.AddRange(items.Select(ToCandidate).OfType<RunnerRepoCandidate>());
                if (items.Count < PageSize) break;
            }
        }
        return repos;
    }

    private async Task<List<RunnerRepoCandidate>> ListViaUserReposAsync(CancellationToken ct)
    {
        var repos = new List<RunnerRepoCandidate>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var resp = await _api.GetAsync<JsonNode>(
                $"user/repos?affiliation=owner,collaborator,organization_member&per_page={PageSize}&page={page}", ct);
            var items = resp as JsonArray ?? new JsonArray();
            repos.AddRange(items.Select(ToCandidate).OfType<RunnerRepoCandidate>());
            if (items.Count < PageSize) break;
        }
        return repos;
    }

    private static RunnerRepoCandidate? ToCandidate(JsonNode? repo)
    {
        var fullName = repo?["full_name"]?.GetValue<string>();
        if (string.IsNullOrEmpty(fullName) || !fullName.Contains('/')) return null;
        var slash = fullName.IndexOf('/');
        return new RunnerRepoCandidate(
            Owner: fullName[..slash],
            Name: fullName[(slash + 1)..],
            IsAdmin: repo?["permissions"]?["admin"]?.GetValue<bool>() ?? false,
            HasDevcontainer: false,
            IsPrivate: repo?["private"]?.GetValue<bool>() ?? false,
            IsArchived: repo?["archived"]?.GetValue<bool>() ?? false);
    }

    /// <summary>
    /// <c>devcontainer up</c> without <c>--config</c> reads <c>.devcontainer/devcontainer.json</c>
    /// or <c>.devcontainer.json</c>; a config only in a subfolder is not picked up, so it does not count.
    /// </summary>
    private async Task<bool> HasDevcontainerAsync(string owner, string name, CancellationToken ct)
    {
        foreach (var path in new[] { ".devcontainer/devcontainer.json", ".devcontainer.json" })
        {
            try
            {
                var node = await _api.GetAsync<JsonNode>($"repos/{owner}/{name}/contents/{path}", ct);
                if (node is JsonObject obj && obj["type"]?.GetValue<string>() == "file") return true;
            }
            catch (GitHubApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound
                                                  or HttpStatusCode.Forbidden
                                                  or HttpStatusCode.Conflict) // 409 = empty repository
            {
            }
        }
        return false;
    }
}
