using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PKS.Infrastructure.Services.Runner;

public class CoolifyAppMatch
{
    public string Uuid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Fqdn { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string WebhookUrl { get; set; } = "";
    public string InstanceUrl { get; set; } = "";
    public string Token { get; set; } = "";

    /// <summary>The role of the instance this match came from — see <see cref="CoolifyInstance.Role"/>.</summary>
    public string InstanceRole { get; set; } = CoolifyInstanceRoles.Primary;

    public bool IsStandby => string.Equals(InstanceRole, CoolifyInstanceRoles.Standby, StringComparison.OrdinalIgnoreCase);
}

public interface ICoolifyLookupService
{
    /// <summary>
    /// Find the Coolify application matching a GitHub repository and branch.
    /// When <paramref name="environment"/> is provided, prefer applications whose
    /// Coolify environment name matches the GitHub environment name.
    /// Returns null if no match found, throws if multiple matches found.
    /// </summary>
    Task<CoolifyAppMatch?> FindAppAsync(string owner, string repo, string branch, string? environment = null);

    /// <summary>
    /// Find ALL Coolify applications matching a GitHub repository and branch,
    /// across all environments, without filtering or disambiguation.
    ///
    /// Served from a per-instance cache. Throws <see cref="CoolifyLookupException"/> rather than
    /// returning a partial list: an empty list means "this repository has no application", never
    /// "Coolify did not answer".
    /// </summary>
    Task<List<CoolifyAppMatch>> FindAllAppsAsync(string owner, string repo, string branch);

    /// <summary>
    /// As <see cref="FindAllAppsAsync(string, string, string)"/>, but with <paramref name="forceRefresh"/>
    /// the cached lists are refetched first (unless younger than the minimum refresh interval) — for a
    /// caller that asked for an application the cache does not have, such as one created a minute ago.
    /// </summary>
    Task<List<CoolifyAppMatch>> FindAllAppsAsync(string owner, string repo, string branch, bool forceRefresh);

    /// <summary>
    /// Where cache, refresh and retry lines go. The daemon points it at runner.log, because the
    /// <c>ILogger</c> here is filtered to warnings on the console and never reaches that file.
    /// </summary>
    Action<string>? Diagnostics { get; set; }
}

public class CoolifyLookupService : ICoolifyLookupService
{
    private readonly ICoolifyConfigurationService _configService;
    private readonly ICoolifyApiService _apiService;
    private readonly ILogger<CoolifyLookupService> _logger;
    private readonly CoolifyLookupOptions _options;
    private readonly TimeProvider _time;
    private readonly CoolifyApiClient _api;
    private readonly ConcurrentDictionary<string, InstanceCache> _caches = new();

    public CoolifyLookupService(
        ICoolifyConfigurationService configService,
        ICoolifyApiService apiService,
        ILogger<CoolifyLookupService> logger)
        : this(configService, apiService, logger, new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            new CoolifyLookupOptions(), TimeProvider.System, (d, ct) => Task.Delay(d, ct), Random.Shared)
    {
    }

    /// <summary>Test seam: the HTTP handler, the clock, the delay and the jitter source are all injectable.</summary>
    internal CoolifyLookupService(
        ICoolifyConfigurationService configService,
        ICoolifyApiService apiService,
        ILogger<CoolifyLookupService> logger,
        HttpClient http,
        CoolifyLookupOptions options,
        TimeProvider time,
        Func<TimeSpan, CancellationToken, Task> delay,
        Random random)
    {
        _configService = configService;
        _apiService = apiService;
        _logger = logger;
        _options = options;
        _time = time;
        _api = new CoolifyApiClient(http, options, delay, random, msg => Trace(msg));
    }

    public Action<string>? Diagnostics { get; set; }

    /// <summary>Requests sent to Coolify by the cached lookup, retries included.</summary>
    internal long RequestCount => _api.RequestCount;

    private void Trace(string message)
    {
        _logger.LogInformation("{Message}", message);
        try { Diagnostics?.Invoke(message); } catch { /* a broken log sink must not break a lookup */ }
    }

    public async Task<CoolifyAppMatch?> FindAppAsync(string owner, string repo, string branch, string? environment = null)
    {
        var instances = await _configService.ListInstancesAsync();
        if (!instances.Any())
        {
            _logger.LogDebug("No Coolify instances registered");
            return null;
        }

        var fullRepo = $"{owner}/{repo}";
        var matches = new List<(CoolifyAppMatch Match, string? EnvironmentName)>();

        foreach (var instance in instances)
        {
            try
            {
                // Always use projects API to get environment context for each match
                await FindAppsViaProjectsAsync(instance, fullRepo, branch, environment, matches);

                // Fallback to flat list if projects API found nothing (backward compat)
                if (matches.Count == 0)
                {
                    await FindAppsViaFlatListAsync(instance, fullRepo, branch, matches);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to query Coolify instance {Url}", instance.Url);
            }
        }

        // Filter by environment if specified
        if (!string.IsNullOrEmpty(environment) && matches.Count > 1)
        {
            var envFiltered = matches.Where(m =>
                string.Equals(m.EnvironmentName, environment, StringComparison.OrdinalIgnoreCase)).ToList();
            if (envFiltered.Count > 0)
            {
                _logger.LogInformation("Filtered {Total} matches to {Filtered} by environment '{Env}'",
                    matches.Count, envFiltered.Count, environment);
                matches = envFiltered;
            }
            else
            {
                _logger.LogWarning("No matches for environment '{Env}', falling back to all {Count} matches",
                    environment, matches.Count);
            }
        }

        if (matches.Count == 0)
        {
            _logger.LogDebug("No Coolify app found for {Repo}@{Branch} (environment={Environment})",
                fullRepo, branch, environment ?? "(any)");
            return null;
        }

        // When environment is provided and we have multiple matches, prefer the environment-matched one
        if (matches.Count > 1 && !string.IsNullOrEmpty(environment))
        {
            var envMatches = matches
                .Where(m => string.Equals(m.EnvironmentName, environment, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (envMatches.Count == 1)
            {
                _logger.LogInformation(
                    "Resolved ambiguity: selected app {Name} in environment '{Env}' (out of {Total} matches)",
                    envMatches[0].Match.Name, environment, matches.Count);
                return envMatches[0].Match;
            }

            if (envMatches.Count > 1)
            {
                _logger.LogError(
                    "Multiple Coolify apps match {Repo}@{Branch} in environment '{Env}': {Apps}",
                    fullRepo, branch, environment,
                    string.Join(", ", envMatches.Select(m => $"{m.Match.Name} ({m.Match.Uuid})")));
                throw new InvalidOperationException(
                    $"Ambiguous: {envMatches.Count} Coolify apps match {fullRepo}@{branch} in environment '{environment}'. " +
                    "Ensure only one application points at this repository and branch per environment.");
            }

            // No exact environment match found among multiple matches — fall through to original error
        }

        if (matches.Count > 1)
        {
            // No environment from GitHub — try defaulting to "production"
            var prodMatches = matches
                .Where(m => string.Equals(m.EnvironmentName, "production", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (prodMatches.Count == 1)
            {
                _logger.LogInformation(
                    "Multiple matches for {Repo}@{Branch}, defaulting to production environment: {Name} ({Uuid})",
                    fullRepo, branch, prodMatches[0].Match.Name, prodMatches[0].Match.Uuid);
                return prodMatches[0].Match;
            }

            // Still ambiguous — warn and pick the first one instead of throwing
            _logger.LogWarning(
                "Multiple Coolify apps match {Repo}@{Branch}: {Apps}. Using first match. " +
                "Use GitHub Actions 'environment:' to disambiguate.",
                fullRepo, branch,
                string.Join(", ", matches.Select(m => $"{m.Match.Name} ({m.Match.Uuid}) env={m.EnvironmentName}")));
            return matches[0].Match;
        }

        return matches[0].Match;
    }

    public Task<List<CoolifyAppMatch>> FindAllAppsAsync(string owner, string repo, string branch)
        => FindAllAppsAsync(owner, repo, branch, forceRefresh: false);

    public async Task<List<CoolifyAppMatch>> FindAllAppsAsync(string owner, string repo, string branch, bool forceRefresh)
    {
        var instances = await _configService.ListInstancesAsync();
        if (!instances.Any())
            return new List<CoolifyAppMatch>();

        var fullRepo = $"{owner}/{repo}";
        var result = new List<CoolifyAppMatch>();
        var failures = new List<(CoolifyInstance Instance, CoolifyLookupException Error)>();

        foreach (var instance in instances)
        {
            try
            {
                result.AddRange(await LookupInstanceAsync(instance, fullRepo, branch, forceRefresh));
            }
            catch (CoolifyLookupException ex)
            {
                failures.Add((instance, ex));
            }
        }

        if (failures.Count == 0)
            return result;

        // A primary that did not answer makes the whole answer unusable: with its applications
        // missing, a standby's copy of the same application is the only candidate left and wins
        // without a tie to break — the wrong-box deploy of 2026-11-01. A standby that did not answer
        // cannot do that (it only ever loses ties), so its absence is logged and tolerated; the worst
        // it causes is a loud "not found" for an application that lives only on the standby.
        var primaryFailures = failures.Where(f => !IsStandby(f.Instance)).ToList();
        foreach (var (instance, error) in failures.Where(f => IsStandby(f.Instance)))
            Trace($"WARNING: standby instance {instance.Url} skipped for {fullRepo}@{branch}: {error.Message}");

        if (primaryFailures.Count == 0)
            return result;

        var first = primaryFailures[0].Error;
        var message = primaryFailures.Count == 1
            ? $"Coolify lookup for {fullRepo}@{branch} failed: {first.Message}"
            : $"Coolify lookup for {fullRepo}@{branch} failed on {primaryFailures.Count} instances: " +
              string.Join("; ", primaryFailures.Select(f => f.Error.Message));
        Trace("ERROR: " + message);
        throw new CoolifyLookupException(message, first.InstanceUrl, first.RateLimited, first.Attempts, first.RetryAfter, first)
        {
            Retryable = primaryFailures.All(f => f.Error.Retryable)
        };
    }

    private static bool IsStandby(CoolifyInstance instance)
        => string.Equals(instance.Role, CoolifyInstanceRoles.Standby, StringComparison.OrdinalIgnoreCase);

    private InstanceCache CacheFor(CoolifyInstance instance)
        => _caches.GetOrAdd(instance.Url.TrimEnd('/') + "\n" + instance.Token, _ => new InstanceCache());

    private async Task<List<CoolifyAppMatch>> LookupInstanceAsync(
        CoolifyInstance instance, string fullRepo, string branch, bool forceRefresh)
    {
        var cache = CacheFor(instance);
        var before = _api.RequestCount;

        var appsRead = await cache.Apps.GetAsync(() => FetchAppRecordsAsync(instance), _time,
            _options.AppsTtl, forceRefresh, _options.MinRefreshInterval);
        var matched = Match(appsRead.Value, fullRepo, branch);

        // Nothing matched in a list we did not just fetch: the application may be newer than the
        // cache. Refetch once — the minimum refresh interval keeps the many repositories that have no
        // application at all from turning every dispatch into a fetch.
        if (matched.Count == 0 && appsRead.Source == CoolifyCacheSource.Hit && !forceRefresh)
        {
            appsRead = await cache.Apps.GetAsync(() => FetchAppRecordsAsync(instance), _time,
                _options.AppsTtl, force: true, _options.MinRefreshInterval);
            matched = Match(appsRead.Value, fullRepo, branch);
        }

        if (appsRead.Source == CoolifyCacheSource.Stale)
            Trace($"WARNING: serving stale application list for {instance.Url} — refresh failed: {appsRead.RefreshError?.Message}");

        if (matched.Count == 0)
        {
            Trace($"lookup {fullRepo}@{branch} on {instance.Url}: 0 app(s) [apps={Describe(appsRead.Source)}, requests={_api.RequestCount - before}]");
            return new List<CoolifyAppMatch>();
        }

        var wanted = matched
            .Where(a => string.IsNullOrEmpty(a.EnvironmentName) && a.EnvironmentId.HasValue)
            .Select(a => a.EnvironmentId!.Value)
            .ToHashSet();

        var envNames = wanted.Count == 0
            ? new Dictionary<int, string>()
            : await ResolveEnvironmentNamesAsync(instance, cache, wanted);

        var result = new List<CoolifyAppMatch>();
        foreach (var record in matched)
        {
            var envName = record.EnvironmentName;
            if (string.IsNullOrEmpty(envName) && record.EnvironmentId is { } id && envNames.TryGetValue(id, out var resolved))
                envName = resolved;

            if (string.IsNullOrEmpty(envName))
            {
                // Coolify does not have applications outside an environment, so a blank here means
                // the lookup is broken, not that the application is environment-less. Registering it
                // blank is what let a 'production' request see only the other box's copy.
                throw new CoolifyLookupException(
                    $"Coolify application {record.Name} (uuid={record.Uuid}) on {instance.Url} has environment_id=" +
                    $"{record.EnvironmentId?.ToString() ?? "null"}, which no project on that instance lists",
                    instance.Url.TrimEnd('/'), rateLimited: false, attempts: 0);
            }

            var match = BuildAppMatch(record, instance);
            match.EnvironmentName = envName;
            result.Add(match);
        }

        Trace($"lookup {fullRepo}@{branch} on {instance.Url}: {result.Count} app(s) " +
              $"[{string.Join(", ", result.Select(m => $"{m.Name}(uuid={m.Uuid}, env={m.EnvironmentName})"))}] " +
              $"[apps={Describe(appsRead.Source)}, requests={_api.RequestCount - before}]");

        return result;
    }

    private static string Describe(CoolifyCacheSource source) => source switch
    {
        CoolifyCacheSource.Hit => "cached",
        CoolifyCacheSource.Fetched => "fetched",
        CoolifyCacheSource.Shared => "shared-fetch",
        CoolifyCacheSource.Stale => "STALE",
        _ => source.ToString()
    };

    private static List<CoolifyAppRecord> Match(List<CoolifyAppRecord> apps, string fullRepo, string branch)
        => apps.Where(a => RepoMatches(a.GitRepository, fullRepo) &&
                           string.Equals(a.GitBranch, branch, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Name the environments behind <paramref name="wanted"/> ids, fetching as few projects as possible.
    ///
    /// The flat application list carries <c>environment_id</c> but no name, and nothing in Coolify 4.5
    /// maps an environment id to its project — neither the application detail nor the project list
    /// does. The names live only in each project's detail. This used to fetch every project's detail
    /// (through <c>GetProjectsWithResourcesAsync</c>, which also fetched every environment) on every
    /// dispatch. Now each project's environments are cached for <see cref="CoolifyLookupOptions.ProjectsTtl"/>
    /// and the walk stops at the first moment every wanted id has a name.
    /// </summary>
    private async Task<Dictionary<int, string>> ResolveEnvironmentNamesAsync(
        CoolifyInstance instance, InstanceCache cache, HashSet<int> wanted)
    {
        var names = new Dictionary<int, string>();
        var missing = new HashSet<int>(wanted);
        CoolifyLookupException? failure = null;

        void Take(Dictionary<int, string> envs)
        {
            foreach (var id in missing.ToList())
            {
                if (envs.TryGetValue(id, out var name))
                {
                    names[id] = name;
                    missing.Remove(id);
                }
            }
        }

        async Task<bool> ReadProjectAsync(string projectUuid, bool force)
        {
            var entry = cache.ProjectEnvironments.GetOrAdd(projectUuid, _ => new SingleFlightCache<Dictionary<int, string>>());
            try
            {
                var read = await entry.GetAsync(() => FetchProjectEnvironmentsAsync(instance, projectUuid), _time,
                    _options.ProjectsTtl, force, _options.MinRefreshInterval);
                if (read.Source == CoolifyCacheSource.Stale)
                    Trace($"WARNING: serving stale environments of project {projectUuid} on {instance.Url} — refresh failed: {read.RefreshError?.Message}");
                Take(read.Value);
                return true;
            }
            catch (CoolifyLookupException ex)
            {
                failure ??= ex;
                return false;
            }
        }

        // 1. Projects already known to hold a wanted id: fresh ones answer from cache, stale ones are
        //    refreshed (or served stale if the refresh fails). No project list needed.
        foreach (var (projectUuid, entry) in cache.ProjectEnvironments.ToArray())
        {
            if (missing.Count == 0)
                break;
            var known = entry.Peek(out _);
            if (known != null && known.Keys.Any(missing.Contains))
                await ReadProjectAsync(projectUuid, force: false);
        }

        if (missing.Count == 0)
            return names;

        // 2. Walk the projects we have not looked at (or whose entry is stale), stopping when done.
        //    Then, once, the same with a refreshed project list and refetched details — an
        //    environment can be added to a project whose cached entry is still fresh.
        for (var pass = 0; pass < 2 && missing.Count > 0 && failure == null; pass++)
        {
            var force = pass == 1;
            List<CoolifyProjectRef> projects;
            try
            {
                var read = await cache.Projects.GetAsync(() => FetchProjectRefsAsync(instance), _time,
                    _options.ProjectsTtl, force, _options.MinRefreshInterval);
                projects = read.Value;
            }
            catch (CoolifyLookupException ex)
            {
                failure = ex;
                break;
            }

            foreach (var project in projects)
            {
                if (missing.Count == 0 || failure != null)
                    break;
                if (!force && cache.ProjectEnvironments.TryGetValue(project.Uuid, out var entry) && entry.IsFresh(_time, _options.ProjectsTtl))
                    continue; // already consulted above or holds none of the wanted ids
                await ReadProjectAsync(project.Uuid, force);
            }
        }

        if (missing.Count > 0 && failure != null)
        {
            throw new CoolifyLookupException(
                $"{failure.Message} (while naming environment id(s) {string.Join(", ", missing)})",
                failure.InstanceUrl, failure.RateLimited, failure.Attempts, failure.RetryAfter, failure)
            { Retryable = failure.Retryable };
        }

        return names;
    }

    private async Task<List<CoolifyAppRecord>> FetchAppRecordsAsync(CoolifyInstance instance)
    {
        using var doc = await _api.GetJsonAsync(instance, "/api/v1/applications");
        var records = new List<CoolifyAppRecord>();

        foreach (var app in ArrayOf(doc.RootElement))
        {
            int? envId = app.TryGetProperty("environment_id", out var envIdProp) && envIdProp.TryGetInt32(out var id) ? id : null;
            // Older Coolify (the Hetzner instance) still fills environment_name; 4.5 sends null.
            var envName = app.TryGetProperty("environment_name", out var envNameProp) && envNameProp.ValueKind == JsonValueKind.String
                ? envNameProp.GetString() ?? "" : "";

            records.Add(new CoolifyAppRecord(
                Str(app, "uuid"), Str(app, "name"), Str(app, "fqdn"),
                Str(app, "git_repository"), Str(app, "git_branch"), envId, envName));
        }

        return records;
    }

    private async Task<List<CoolifyProjectRef>> FetchProjectRefsAsync(CoolifyInstance instance)
    {
        using var doc = await _api.GetJsonAsync(instance, "/api/v1/projects");
        return ArrayOf(doc.RootElement)
            .Select(p => new CoolifyProjectRef(Str(p, "uuid"), Str(p, "name")))
            .Where(p => !string.IsNullOrEmpty(p.Uuid))
            .ToList();
    }

    private async Task<Dictionary<int, string>> FetchProjectEnvironmentsAsync(CoolifyInstance instance, string projectUuid)
    {
        using var doc = await _api.GetJsonAsync(instance, $"/api/v1/projects/{Uri.EscapeDataString(projectUuid)}");
        var map = new Dictionary<int, string>();

        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("environments", out var envs) && envs.ValueKind == JsonValueKind.Array)
        {
            foreach (var env in envs.EnumerateArray())
            {
                if (env.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id) &&
                    env.TryGetProperty("name", out var nameProp) && nameProp.GetString() is { Length: > 0 } name)
                    map[id] = name;
            }
        }

        return map;
    }

    private static IEnumerable<JsonElement> ArrayOf(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().ToList();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            return data.EnumerateArray().ToList();
        return Array.Empty<JsonElement>();
    }

    private static string Str(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static CoolifyAppMatch BuildAppMatch(CoolifyAppRecord record, CoolifyInstance instance)
        => new()
        {
            Uuid = record.Uuid,
            Name = record.Name,
            Fqdn = record.Fqdn,
            WebhookUrl = $"{instance.Url}/api/v1/deploy?uuid={record.Uuid}",
            InstanceUrl = instance.Url,
            // Token and role come from coolify.json as read for this call, never from the cache.
            Token = instance.Token,
            InstanceRole = string.IsNullOrWhiteSpace(instance.Role) ? CoolifyInstanceRoles.Primary : instance.Role
        };

    internal sealed record CoolifyAppRecord(
        string Uuid, string Name, string Fqdn, string GitRepository, string GitBranch, int? EnvironmentId, string EnvironmentName);

    internal sealed record CoolifyProjectRef(string Uuid, string Name);

    private sealed class InstanceCache
    {
        public readonly SingleFlightCache<List<CoolifyAppRecord>> Apps = new();
        public readonly SingleFlightCache<List<CoolifyProjectRef>> Projects = new();
        public readonly ConcurrentDictionary<string, SingleFlightCache<Dictionary<int, string>>> ProjectEnvironments = new();
    }

    /// <summary>
    /// Environment-aware lookup using the projects API to resolve applications within
    /// Coolify environments that match the GitHub environment name.
    /// </summary>
    private async Task FindAppsViaProjectsAsync(
        CoolifyInstance instance,
        string fullRepo,
        string branch,
        string? environment,
        List<(CoolifyAppMatch Match, string? EnvironmentName)> matches)
    {
        var projects = await _apiService.GetProjectsWithResourcesAsync(instance);

        // Also fetch the flat applications list to get git_repository/git_branch details
        // since the projects API resources don't include git info
        var apps = await FetchApplicationsAsync(instance);
        var appsByUuid = new Dictionary<string, JsonElement>();
        foreach (var app in apps)
        {
            var uuid = app.GetProperty("uuid").GetString() ?? "";
            if (!string.IsNullOrEmpty(uuid))
                appsByUuid[uuid] = app;
        }

        // Now walk projects -> environments -> applications to find matches with environment context
        foreach (var project in projects)
        {
            try
            {
                // Fetch project detail to get environments with their resources
                var rawJson = await _apiService.GetRawProjectsJsonAsync(instance, project.Uuid);
                var doc = JsonDocument.Parse(rawJson);

                if (doc.RootElement.TryGetProperty("environments", out var envsProp) &&
                    envsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var env in envsProp.EnumerateArray())
                    {
                        var envName = env.TryGetProperty("name", out var envNameProp)
                            ? envNameProp.GetString() ?? "" : "";

                        // Extract application UUIDs from this environment
                        if (!env.TryGetProperty("applications", out var envApps) ||
                            envApps.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var envApp in envApps.EnumerateArray())
                        {
                            var appUuid = envApp.TryGetProperty("uuid", out var uuidProp)
                                ? uuidProp.GetString() ?? "" : "";

                            if (string.IsNullOrEmpty(appUuid) || !appsByUuid.TryGetValue(appUuid, out var fullApp))
                                continue;

                            var gitRepo = fullApp.GetProperty("git_repository").GetString() ?? "";
                            var gitBranch = fullApp.GetProperty("git_branch").GetString() ?? "";

                            var repoMatch = RepoMatches(gitRepo, fullRepo);
                            var branchMatch = string.Equals(gitBranch, branch, StringComparison.OrdinalIgnoreCase);

                            if (repoMatch && branchMatch)
                            {
                                var match = BuildAppMatch(fullApp, instance, appUuid);
                                matches.Add((match, envName));

                                _logger.LogInformation(
                                    "Coolify match: {Name} (uuid={Uuid}) in environment '{Env}' on {Instance} fqdn={Fqdn}",
                                    match.Name, match.Uuid, envName, instance.Url, match.Fqdn);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch environments for project {Uuid}", project.Uuid);
            }
        }
    }

    /// <summary>
    /// Original flat lookup using GET /api/v1/applications (no environment context).
    /// </summary>
    private async Task FindAppsViaFlatListAsync(
        CoolifyInstance instance,
        string fullRepo,
        string branch,
        List<(CoolifyAppMatch Match, string? EnvironmentName)> matches)
    {
        var apps = await FetchApplicationsAsync(instance);

        foreach (var app in apps)
        {
            var gitRepo = app.GetProperty("git_repository").GetString() ?? "";
            var gitBranch = app.GetProperty("git_branch").GetString() ?? "";
            var uuid = app.GetProperty("uuid").GetString() ?? "";

            var repoMatch = RepoMatches(gitRepo, fullRepo);
            var branchMatch = string.Equals(gitBranch, branch, StringComparison.OrdinalIgnoreCase);

            if (repoMatch && branchMatch)
            {
                var match = BuildAppMatch(app, instance, uuid);
                matches.Add((match, null));

                _logger.LogInformation(
                    "Coolify match: {Name} (uuid={Uuid}) on {Instance} fqdn={Fqdn}",
                    match.Name, match.Uuid, instance.Url, match.Fqdn);
            }
        }
    }

    /// <summary>
    /// Does a Coolify application's <c>git_repository</c> denote exactly <paramref name="fullRepo"/>
    /// (an <c>owner/repo</c> slug)?
    ///
    /// This used to be a bare <c>Contains</c>, and that shipped a production deploy to the wrong
    /// application on 2026-09-20: <c>pksorensen/commuteconnects</c> is a *prefix* of
    /// <c>pksorensen/commuteconnects-landing</c>, so the release of the car-share platform
    /// redeployed the marketing site instead, and the smoke test passed because the real app
    /// happened to be up. Substring matching cannot tell a repository from its longer-named
    /// neighbour, and the failure is silent by construction.
    ///
    /// Coolify stores the field in whichever form the source produced — a short <c>owner/repo</c>
    /// slug, <c>https://github.com/owner/repo(.git)</c>, or <c>git@github.com:owner/repo.git</c> —
    /// so the comparison normalises rather than demanding one shape. The suffix arm is anchored on
    /// <c>/</c>, which is what makes it exact: <c>.../pksorensen/commuteconnects-landing</c> does
    /// not end with <c>/pksorensen/commuteconnects</c>.
    /// </summary>
    internal static bool RepoMatches(string gitRepository, string fullRepo)
    {
        if (string.IsNullOrWhiteSpace(gitRepository) || string.IsNullOrWhiteSpace(fullRepo))
            return false;

        var normalized = Normalize(gitRepository);
        var target = Normalize(fullRepo);

        return normalized == target || normalized.EndsWith("/" + target, StringComparison.Ordinal);

        static string Normalize(string value)
        {
            var text = value.Trim().ToLowerInvariant();

            if (text.EndsWith(".git", StringComparison.Ordinal))
                text = text[..^4];

            // git@host:owner/repo — the scp-like form has no scheme, so strip the host by hand.
            var colon = text.IndexOf(':');
            if (colon >= 0 && !text.Contains("://", StringComparison.Ordinal))
                text = text[(colon + 1)..];

            return text.Trim('/');
        }
    }

    private static CoolifyAppMatch BuildAppMatch(JsonElement app, CoolifyInstance instance, string uuid)
    {
        var fqdn = "";
        if (app.TryGetProperty("fqdn", out var fqdnProp))
            fqdn = fqdnProp.GetString() ?? "";

        var name = "";
        if (app.TryGetProperty("name", out var nameProp))
            name = nameProp.GetString() ?? "";

        return new CoolifyAppMatch
        {
            Uuid = uuid,
            Name = name,
            Fqdn = fqdn,
            WebhookUrl = $"{instance.Url}/api/v1/deploy?uuid={uuid}",
            InstanceUrl = instance.Url,
            Token = instance.Token,
            InstanceRole = string.IsNullOrWhiteSpace(instance.Role) ? CoolifyInstanceRoles.Primary : instance.Role
        };
    }

    private async Task<List<JsonElement>> FetchApplicationsAsync(CoolifyInstance instance)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", instance.Token);

        var response = await http.GetAsync($"{instance.Url}/api/v1/applications");
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json);

        // API may return array directly or wrapped in a data property
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            return doc.RootElement.EnumerateArray().ToList();
        }
        else if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            return data.EnumerateArray().ToList();
        }

        return new List<JsonElement>();
    }
}
