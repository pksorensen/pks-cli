using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PKS.Infrastructure.Services.Expo;
using PKS.Infrastructure.Services.TypeSafe;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Lightweight HTTP server running on a Unix socket that serves git credentials to job
/// containers.
///
/// It serves one of two things, and which one is a deliberate configuration choice rather
/// than an accident of what happens to be available:
///
///   * <b>GitHub App mode</b> — when an <see cref="IGitHubAppTokenService"/> is supplied, every
///     request is answered with an installation token scoped to the single repository being
///     cloned, valid for an hour, able to write only contents and pull requests. The App's
///     private key never leaves the runner process.
///   * <b>Operator mode</b> — otherwise, the locally stored device-code OAuth token. This is
///     the operator's own identity with the operator's full scope, so everything the job does
///     is attributed to a person and reaches every repo that person can reach.
///
/// App mode never silently degrades to operator mode. If the App is configured and a token
/// cannot be minted, the request fails: falling back would attribute the App's work to a human
/// and hand a job far more access than it asked for, which is the outcome App mode exists to
/// prevent.
/// </summary>
public class GitCredentialServer : IAsyncDisposable
{
    private readonly string _socketDir;
    private readonly string _socketPath;
    private readonly IGitHubAuthenticationService _githubAuth;
    private readonly Action<string>? _onLog;
    private readonly IJobTokenService? _tokenService;
    private readonly ICoolifyTokenStore? _tokenStore;
    private readonly IRegistryConfigurationService? _registryConfig;
    private readonly ICertStore? _certStore;
    private readonly IExpoCredentialService? _expoCredentials;
    private readonly IRepositoryTokens? _appTokens;
    private readonly ITypeSafeCredentialService? _typeSafe;
    private WebApplication? _app;

    /// <summary>The App's keys that jobs have now. Null when the login is served.</summary>
    private readonly RepositoryKeys? _keys;

    /// <summary>What the name of every server's socket folder starts with.</summary>
    internal const string FolderPrefix = "pks-credentials-";

    public GitCredentialServer(
        IGitHubAuthenticationService githubAuth,
        string socketId,
        Action<string>? onLog = null,
        IJobTokenService? tokenService = null,
        ICoolifyTokenStore? tokenStore = null,
        IRegistryConfigurationService? registryConfig = null,
        ICertStore? certStore = null,
        IExpoCredentialService? expoCredentials = null,
        IRepositoryTokens? appTokens = null,
        ITypeSafeCredentialService? typeSafe = null)
    {
        // Use a stable directory so we can bind-mount the directory (not the file).
        // Directory mounts survive socket file recreation across runner restarts.
        _socketDir = Path.Combine(Path.GetTempPath(), FolderPrefix + socketId);
        _socketPath = Path.Combine(_socketDir, "creds.sock");
        _githubAuth = githubAuth;
        _onLog = onLog;
        _tokenService = tokenService;
        _tokenStore = tokenStore;
        _registryConfig = registryConfig;
        _certStore = certStore;
        _expoCredentials = expoCredentials;
        _appTokens = appTokens;
        _keys = appTokens is null ? null : new RepositoryKeys(appTokens, onLog);
        _typeSafe = typeSafe;
    }

    /// <summary>
    /// The credential each running job was given for its own repository when that repository is
    /// not on GitHub — today git.agentics.dk, where agentics.dk hands the job a repository token
    /// (the commit-back token). Keyed by job id, because the job token is what a request proves.
    /// </summary>
    private readonly ConcurrentDictionary<string, JobRepositoryCredential> _jobRepositories = new(StringComparer.Ordinal);

    private sealed record JobRepositoryCredential(string Host, string Path, string Token);

    /// <summary>
    /// Records the repository token a job may use for its own non-GitHub repository. A GitHub URL,
    /// a URL that does not parse, or an empty token registers nothing.
    /// </summary>
    /// <remarks>
    /// With no explicit token, the password in the URL's userinfo is used. agentics.dk only sends
    /// <c>commitBackRepository</c> (and its token) for an autoGit station; a station that commits
    /// and pushes itself gets the token only inside <c>repository</c>
    /// (<c>https://x-access-token:&lt;token&gt;@git.agentics.dk/…</c>). Without this fallback
    /// nothing was registered, every <c>git pull</c>/<c>git push</c> inside such a container was
    /// refused with a 404 here, and the agent reported "unauthorized" (Wire lines, 2026-12-05).
    /// </remarks>
    public void RegisterJobRepositoryCredential(string jobId, string? repositoryUrl, string? token)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return;
        if (!Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        if (IsGitHubHost(uri.Host)) return;
        if (string.IsNullOrWhiteSpace(token)) token = PasswordFromUserInfo(uri);
        if (string.IsNullOrWhiteSpace(token)) return;
        _jobRepositories[jobId] = new JobRepositoryCredential(uri.Host, NormalizeRepoPath(uri.AbsolutePath), token);
    }

    private static string? PasswordFromUserInfo(Uri uri)
    {
        var colon = uri.UserInfo.IndexOf(':');
        return colon < 0 ? null : Uri.UnescapeDataString(uri.UserInfo[(colon + 1)..]);
    }

    /// <summary>
    /// Jobs whose line is bound to a hosted repository (agentics.dk's <c>boundRepo</c>). Such a job
    /// is isolated from code by contract: it gets its own repository's token and nothing else.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _boundJobs = new(StringComparer.Ordinal);

    /// <summary>
    /// Marks a job as bound to a hosted repository. From here until <see cref="ForgetJob"/> the
    /// server never answers that job with a GitHub identity, and — because a request without a
    /// valid job token cannot be told apart from that job — never answers an unauthenticated
    /// GitHub request either. Every container exports its own job token, so other jobs on the
    /// runner are unaffected.
    /// </summary>
    public void RegisterBoundJob(string jobId)
    {
        if (!string.IsNullOrWhiteSpace(jobId)) _boundJobs[jobId] = 0;
    }

    /// <summary>
    /// Only answers a GitHub request that shows a valid job token. Every job's container has one.
    /// </summary>
    public bool RefuseGitHubWithoutJobToken { get; set; }

    /// <summary>
    /// Never answers a GitHub request, whatever token it shows. For threads whose code is elsewhere.
    /// </summary>
    public bool NeverGitHub { get; init; }

    /// <summary>Forgets a finished job's repository token and its binding.</summary>
    /// <param name="keepBinding">Its container lives on, so the binding does too.</param>
    public void ForgetJob(string jobId, bool keepBinding = false)
    {
        if (string.IsNullOrEmpty(jobId)) return;
        _jobRepositories.TryRemove(jobId, out _);
        if (!keepBinding) _boundJobs.TryRemove(jobId, out _);
    }

    internal static bool IsGitHubHost(string? host) =>
        string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
        (host?.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ?? false);

    private static string NormalizeRepoPath(string? path)
    {
        var p = (path ?? "").Trim().Trim('/');
        if (p.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) p = p[..^4];
        return p.ToLowerInvariant();
    }

    /// <summary>
    /// The part of /git-credential that is about the job's own repository rather than GitHub.
    /// Returns null when the request is an ordinary GitHub request from a job whose repository is
    /// on GitHub — the paths below it then answer as before.
    ///
    /// Two refusals live here. A non-GitHub host is only ever answered with the token the job was
    /// given for exactly that repository, never with a GitHub token: git would send it as a
    /// password to whoever asked. And a job whose own repository is not on GitHub — an agentics.dk
    /// managed project, i.e. a customer's site, whose prompt is the customer's own text — is not
    /// handed the operator's GitHub identity at all.
    /// </summary>
    private CredentialAnswer? AnswerForJobRepository(HttpRequest request, string host)
    {
        var (_, claims) = ClassifyRequest(request);
        JobRepositoryCredential? own = null;
        if (claims != null) _jobRepositories.TryGetValue(claims.JobId, out own);

        if (!IsGitHubHost(host))
        {
            var requested = NormalizeRepoPath(request.Query["repo"].FirstOrDefault());
            var matches = own != null
                && string.Equals(own.Host, host, StringComparison.OrdinalIgnoreCase)
                && (requested.Length == 0 || requested == own.Path);
            if (matches)
            {
                _onLog?.Invoke($"Credential served for {host}/{own!.Path} with job {claims!.JobId}'s repository token");
                return CredentialAnswer.Key(own.Token);
            }
            _onLog?.Invoke($"Credential refused (404) for {host}/{requested}: no repository token for it in job {(claims == null ? "(none)" : claims.JobId)}");
            return CredentialAnswer.Refused(
                $"No credential for {host}/{requested}. A job only gets a token for its own repository on {host}, never a GitHub token.",
                HttpStatusCode.NotFound);
        }

        if (NeverGitHub)
        {
            _onLog?.Invoke($"Credential refused (403) for {host}: these containers never get a GitHub identity");
            return CredentialAnswer.Refused("This thread's repository is not on GitHub; the runner does not hand it a GitHub identity.",
                HttpStatusCode.Forbidden);
        }

        if (claims != null && _boundJobs.ContainsKey(claims.JobId))
        {
            _onLog?.Invoke($"Credential refused (403) for {host}: job {claims.JobId} is bound to a hosted repository");
            return CredentialAnswer.Refused(
                "This job's line is bound to a hosted repository; the runner does not hand it a GitHub identity.",
                HttpStatusCode.Forbidden);
        }

        if (claims == null && RefuseGitHubWithoutJobToken)
        {
            _onLog?.Invoke($"Credential refused (403) for {host}: no valid job token");
            return CredentialAnswer.Refused("This runner only answers a GitHub request that carries a valid job token.",
                HttpStatusCode.Forbidden);
        }

        if (claims == null && !_boundJobs.IsEmpty)
        {
            _onLog?.Invoke($"Credential refused (403) for {host}: no valid job token while a job bound to a hosted repository is running");
            return CredentialAnswer.Refused(
                "A job bound to a hosted repository is running on this runner, so a GitHub request without a valid job token is refused: it could be that job asking.",
                HttpStatusCode.Forbidden);
        }

        if (own != null)
        {
            _onLog?.Invoke($"Credential refused (403) for {host}: job {claims!.JobId}'s repository is on {own.Host}");
            return CredentialAnswer.Refused(
                $"This job's repository lives on {own.Host}; the runner does not hand it a GitHub identity.",
                HttpStatusCode.Forbidden);
        }
        return null;
    }

    /// <summary>True when this server issues GitHub App tokens rather than the operator's own.</summary>
    public bool ActsAsGitHubApp => _appTokens != null;

    /// <summary>
    /// The App's key for one repository, made for this job alone.
    /// </summary>
    /// <param name="holder">The job's token, or its id where there are no tokens.</param>
    internal Task<InstallationToken> GetKeyAsync(string holder, string owner, string repo, CancellationToken ct = default) =>
        _keys!.GetAsync(holder, owner, repo, ct);

    /// <summary>The job has ended, and so do its keys. Ends the token first, so that it cannot ask for new ones.</summary>
    public void End(string jobToken)
    {
        _tokenService?.End(jobToken);
        _keys?.GiveBack(jobToken);
    }

    /// <summary>
    /// Works out which repository a credential request is for.
    ///
    /// Git hands a credential helper a <c>path</c> like <c>pksorensen/commuteconnects.git</c>
    /// when <c>credential.useHttpPath</c> is set; the helper forwards it as <c>repo</c>. Anything
    /// deeper than owner/name (or shallower) is not a repository path and is refused rather than
    /// guessed at, because a wrong guess here mints a token for the wrong repository.
    /// </summary>
    internal static Tuple<string, string>? ParseRepository(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var trimmed = value.Trim().Trim('/');
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];

        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? Tuple.Create(parts[0], parts[1]) : null;
    }

    /// <summary>
    /// The directory containing the credential socket. Bind-mount this directory
    /// (not the socket file) so that containers survive runner restarts.
    /// </summary>
    public string SocketDirectory => _socketDir;

    public string SocketPath => _socketPath;

    /// <summary>
    /// Answers a credential request with the job's own GitHub App key for one repository.
    ///
    /// The job's token says which repositories it was started for, and it gets a key to those and to
    /// nothing else. Every failure is an error and never the operator's token: that is the whole point
    /// of the mode.
    /// </summary>
    private async Task<CredentialAnswer> ServeAppCredentialAsync(HttpRequest request, string host)
    {
        var (auth, claims) = ClassifyRequest(request);
        var named = request.Query["repo"].FirstOrDefault();
        // GIT_ASKPASS cannot say which repository it is for, so it is only answered when there is one.
        var repository = ParseRepository(named)
            ?? (string.IsNullOrWhiteSpace(named) && claims?.Repos.Count == 1 ? ParseRepository(claims.Repos[0]) : null);
        var wanted = repository is null ? "a repository it did not name" : $"{repository.Item1}/{repository.Item2}";
        var job = claims?.JobId ?? "(none)";

        CredentialAnswer Refuse(string code, string why, HttpStatusCode status = HttpStatusCode.Forbidden)
        {
            Say(code);
            return CredentialAnswer.Refused(why, status, code);
        }
        // One line for every key, and never the key. It is what makes a refusal possible to explain afterwards.
        void Say(string outcome) => _onLog?.Invoke(
            $"GitHub key: job={job} project={(claims is null ? "(none)" : $"{claims.Owner}/{claims.Repo}")} repository={wanted} access={Access} " +
            $"token={auth.ToString().ToLowerInvariant()} outcome={outcome}");

        if (claims is null)
            return Refuse("job_not_running", "This runner only gives a key to a job that is running, and the request carried no valid job token.");
        if (repository is null)
            return Refuse("not_on_the_list", string.IsNullOrWhiteSpace(named) && claims.Repos.Count > 1
                ? "This job has more than one repository, and the request did not say which. Git says it through its credential helper when credential.useHttpPath is set."
                : "The request did not name a repository on GitHub that this job was started for.");
        var (owner, repo) = (repository.Item1, repository.Item2);
        if (!claims.IsEntitledTo(owner, repo))
            return Refuse("not_on_the_list", $"{wanted} is not among the repositories this job was started for.");

        var token = request.Headers.Authorization.First()!["Bearer ".Length..];
        try
        {
            var key = await GetKeyAsync(token, owner, repo);
            // The job may have ended while GitHub was asked.
            if (_tokenService!.ValidateToken(token) is null)
            {
                _keys!.GiveBack(token);
                return Refuse("job_not_running", "The job has ended.");
            }
            Say("given");
            return CredentialAnswer.Key(key.Token) with { Expires = key.ExpiresAt };
        }
        catch (GitHubAppNotInstalledException ex)
        {
            return Refuse("not_selected_at_host", ex.Message);
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"GitHub gave no key for {wanted}: {ex.Message}");
            return Refuse("cannot_ask", $"There is no key for {wanted}: {ex.Message}", HttpStatusCode.ServiceUnavailable);
        }
    }

    /// <summary>What a key may do in its repository: write code and pull requests.</summary>
    private const string Access = "write";

    /// <summary>
    /// Why a request has no claims, kept separate from whether it has any.
    ///
    /// "No header at all" and "a header we rejected" are different failures with different
    /// fixes, and both will occur in production: the signing key is generated per process, so a
    /// container that outlives a runner restart presents a token signed with a key that no
    /// longer exists, and a job running longer than the token's four hours presents an expired
    /// one. Collapsing them into a single null makes the observation logs uninterpretable.
    /// </summary>
    private enum CredentialAuth
    {
        None,
        Rejected,
        Ok
    }

    private (CredentialAuth Outcome, JobTokenClaims? Claims) ClassifyRequest(HttpRequest request)
    {
        if (_tokenService == null) return (CredentialAuth.None, null);

        var authHeader = request.Headers.Authorization.FirstOrDefault();
        if (authHeader == null || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return (CredentialAuth.None, null);

        var claims = _tokenService.ValidateToken(authHeader["Bearer ".Length..]);

        return claims == null ? (CredentialAuth.Rejected, null) : (CredentialAuth.Ok, claims);
    }

    private JobTokenClaims? ValidateRequest(HttpRequest request) => ClassifyRequest(request).Claims;

    private CoolifyAppResolution ResolveApp(JobTokenClaims claims, HttpRequest request)
    {
        if (_tokenStore == null)
            return CoolifyAppResolution.NotFound();

        // Legacy path: token has a specific app_uuid. A uuid names one application outright, so
        // there is nothing here to be ambiguous about — and it stays the way out of an ambiguity,
        // since `coolify-app:` accepts a uuid as well as a name.
        if (!string.IsNullOrEmpty(claims.AppUuid))
        {
            var byUuid = _tokenStore.GetByAppUuid(claims.AppUuid);
            return byUuid == null ? CoolifyAppResolution.NotFound() : CoolifyAppResolution.Resolved(byUuid);
        }

        var env = request.Query["environment"].FirstOrDefault();

        // Strongest path: the workflow named the application (`coolify-app:` on the deploy action).
        // It wins over the environment because it is the more specific statement of intent, and it
        // does not fall through when it misses — see GetByJobIdAndApp for why silence is the bug.
        var app = request.Query["app"].FirstOrDefault();
        if (!string.IsNullOrEmpty(app))
            return _tokenStore.ResolveByJobIdAndApp(claims.JobId, app, env);

        // Usual path: resolve by job + environment query param
        if (!string.IsNullOrEmpty(env))
            return _tokenStore.ResolveByJobIdAndEnvironment(claims.JobId, env);

        // Fallback: the job's only registered app — and a refusal if it has several.
        return _tokenStore.ResolveByJobId(claims.JobId);
    }

    /// <summary>
    /// When the job asked for something it was not registered with, redo its lookup once (gated
    /// and shared — see <see cref="ICoolifyTokenStore.TryRelookupAsync"/>) and resolve again. This is
    /// what makes an application created after dispatch, or one missing because the dispatch-time
    /// lookup was throttled, deployable without a rerun.
    /// </summary>
    private async Task<CoolifyAppResolution> ResolveAppWithRelookupAsync(JobTokenClaims claims, HttpRequest request)
    {
        var resolution = ResolveApp(claims, request);
        if (resolution.IsResolved || resolution.IsAmbiguous || _tokenStore == null || !string.IsNullOrEmpty(claims.AppUuid))
            return resolution;

        var before = _tokenStore.GetAllByJobId(claims.JobId).Count;
        if (!await _tokenStore.TryRelookupAsync(claims.JobId))
            return resolution;

        var after = _tokenStore.GetAllByJobId(claims.JobId).Count;
        var failure = _tokenStore.GetLookupFailure(claims.JobId);
        _onLog?.Invoke(failure == null
            ? $"Relookup for job {claims.JobId}: {before} -> {after} app(s)"
            : $"Relookup for job {claims.JobId} failed: {failure.Message}");

        return ResolveApp(claims, request);
    }

    /// <summary>
    /// The answer for a job whose lookup failed: 503 with the reason, so the job log says
    /// "rate-limited (429) after N attempts" instead of "HTTP 404 for environment 'production'".
    /// </summary>
    private IResult LookupFailedResponse(CoolifyLookupFailure failure, HttpRequest request)
    {
        _onLog?.Invoke($"LOOKUP FAILED (503): app={request.Query["app"].FirstOrDefault() ?? "(none)"}, " +
                       $"env={request.Query["environment"].FirstOrDefault() ?? "(none)"}: {failure.Message}");
        return Results.Json(new
        {
            error = "coolify lookup failed",
            detail = failure.Message,
            retryable = failure.Retryable,
            rate_limited = failure.RateLimited,
            retry_after_seconds = failure.RetryAfterSeconds ?? 30,
            requested_app = request.Query["app"].FirstOrDefault() ?? "(none)",
            requested_environment = request.Query["environment"].FirstOrDefault() ?? "(none)"
        }, statusCode: 503);
    }

    private static readonly HttpClient CoolifyProxyHttp = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>
    /// Send one request to Coolify for the deploy action and turn whatever comes back into JSON.
    ///
    /// Coolify's own JSON (success or error) passes through with its status. Anything else — the HTML
    /// page Laravel renders for a 429 without <c>Accept: application/json</c>, a proxy's error page,
    /// an empty body — becomes <c>{error, upstream_status, retryable, retry_after_seconds}</c>. The
    /// action parses every body with jq under <c>bash -e</c>; an HTML body there is a
    /// <c>parse error</c> that kills the step (pks-agent-linkedin 0.0.72, build poll 8).
    ///
    /// <paramref name="retryOn429"/> retries a throttled request inside the broker, honouring
    /// <c>Retry-After</c>. It is safe for the deploy POST because Laravel's throttle rejects before
    /// the controller runs; timeouts are never retried there, since the deploy may have been queued.
    /// </summary>
    internal static async Task<IResult> ProxyCoolifyAsync(
        HttpClient http, Func<HttpRequestMessage> buildRequest, int retryOn429, Func<TimeSpan, Task>? delay = null)
    {
        delay ??= d => Task.Delay(d);

        for (var attempt = 0; ; attempt++)
        {
            using var request = buildRequest();
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            var status = (int)response.StatusCode;
            var retryAfter = CoolifyApiClient.ReadRetryAfter(response, TimeSpan.FromSeconds(60));

            if (status == 429 && attempt < retryOn429)
            {
                var wait = retryAfter ?? TimeSpan.FromSeconds(5 * (attempt + 1));
                if (wait > TimeSpan.FromSeconds(30))
                    wait = TimeSpan.FromSeconds(30);
                await delay(wait);
                continue;
            }

            if (IsJson(body))
                return Results.Text(body, "application/json", statusCode: status);

            var ok = status is >= 200 and < 300;
            return Results.Json(new
            {
                error = status == 429
                    ? "Coolify API rate-limited (429)"
                    : ok ? $"Coolify answered HTTP {status} with a non-JSON body" : $"Coolify answered HTTP {status}",
                upstream_status = status,
                retryable = status == 429 || status >= 500 || ok,
                retry_after_seconds = retryAfter is { } ra ? (int)Math.Ceiling(ra.TotalSeconds) : (int?)null,
                body_excerpt = CoolifyApiClient.Excerpt(body)
            }, statusCode: ok ? 502 : status);
        }
    }

    private static int StatusOf(IResult result) => result is IStatusCodeHttpResult { StatusCode: { } code } ? code : 200;

    private static bool IsJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;
        try
        {
            using var _ = JsonDocument.Parse(body);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The refusal for an ambiguous resolution: 409, every candidate named, and how to say which
    /// one was meant. Answering 2xx here is how a deploy reaches a box nobody chose, and the job
    /// cannot see the candidate list unless this response carries it.
    /// </summary>
    private IResult AmbiguousResponse(CoolifyAppResolution resolution, HttpRequest request)
    {
        var requestedApp = request.Query["app"].FirstOrDefault() ?? "(none)";
        var requestedEnv = request.Query["environment"].FirstOrDefault() ?? "(none)";

        _onLog?.Invoke(
            $"AMBIGUOUS (409): job asked for app={requestedApp}, env={requestedEnv} and " +
            $"{resolution.Candidates.Count} applications answer equally well: " +
            string.Join(", ", resolution.Candidates.Select(c => $"{c.Name}(uuid={c.Uuid}, env={c.EnvironmentName}, instance={c.InstanceUrl}, role={c.InstanceRole})")));

        return Results.Json(new
        {
            error = "ambiguous app",
            requested_app = requestedApp,
            requested_environment = requestedEnv,
            candidates = resolution.Candidates.Select(c => new
            {
                c.Name,
                c.Uuid,
                environment = c.EnvironmentName,
                instance = c.InstanceUrl,
                role = c.InstanceRole
            }),
            hint = "Several Coolify applications match this repository, branch and environment — "
                 + "usually the same application on two instances after a migration. Pass the uuid as "
                 + "`coolify-app:` to name one outright, or mark the instance that should lose the tie "
                 + "with \"role\": \"standby\" in ~/.pks-cli/coolify.json on the runner host."
        }, statusCode: 409);
    }

    private const string GitHubHost = "github.com";

    /// <summary>A runner that shares its owner's login lends it to git and to nothing else.</summary>
    internal const string NoLoginForGh =
        "This runner shares its owner's GitHub login with git only, so git push works and gh does not. "
        + "Push the branch and open the pull request in the browser. "
        + "For gh to work in threads, the runner's owner can give it a GitHub App: "
        + "pks agentics runner github-access owner/project --use own-app";

    /// <summary>A key, or why there is none.</summary>
    private sealed record CredentialAnswer(HttpStatusCode Status, string? Username, string? Password, string Why)
    {
        public static CredentialAnswer Key(string password, string? username = "x-access-token") => new(HttpStatusCode.OK, username, password, "");
        public static CredentialAnswer Refused(string why, HttpStatusCode status, string? code = null) => new(status, null, null, why) { Code = code };
        public string? Code { get; init; }
        public DateTimeOffset? Expires { get; init; }
    }

    private async Task<CredentialAnswer> ServeOperatorLoginAsync(string host)
    {
        var stored = await GetFreshOperatorTokenAsync(host);
        if (stored is { IsValid: true, AccessToken.HasValue: true })
        {
            _onLog?.Invoke($"Credential served successfully for host: {host}");
            return CredentialAnswer.Key(stored.AccessToken.Reveal(), username: null);
        }
        _onLog?.Invoke($"Credential unavailable (503) for host: {host}");
        return CredentialAnswer.Refused("No git credential available — run 'pks github runner register' first", HttpStatusCode.ServiceUnavailable);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(_socketDir);

        if (File.Exists(_socketPath))
            File.Delete(_socketPath);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(_socketPath);
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        _app = builder.Build();

        _app.MapGet("/git-credential", async (HttpRequest request) =>
        {
            var host = request.Query["host"].FirstOrDefault() ?? "unknown";
            _onLog?.Invoke($"Credential request received for host: {host}");

            var answer = AnswerForJobRepository(request, host)
                ?? (_appTokens != null ? await ServeAppCredentialAsync(request, host) : await ServeOperatorLoginAsync(host));
            // Revealed explicitly: this response *is* the credential handoff to git.
            if (answer.Password is null)
                return Results.Problem(answer.Why, statusCode: (int)answer.Status,
                    extensions: answer.Code is null ? null : new Dictionary<string, object?> { ["code"] = answer.Code });
            if (answer.Expires is { } expires)
                return Results.Json(new
                {
                    username = answer.Username,
                    password = answer.Password,
                    password_expiry_utc = expires.ToUnixTimeSeconds(),
                    access = Access,
                    // Who makes sure that the key cannot do more: GitHub itself.
                    enforcedBy = "github",
                });
            return answer.Username is null
                ? Results.Json(new { password = answer.Password })
                : Results.Json(new { username = answer.Username, password = answer.Password });
        });

        // The same question from the small gh in a container. The answer is the key and nothing else,
        // or what to tell whoever ran gh.
        _app.MapGet("/gh-credential", async (HttpRequest request) =>
        {
            var answer = AnswerForJobRepository(request, GitHubHost)
                ?? (_appTokens != null ? await ServeAppCredentialAsync(request, GitHubHost) : CredentialAnswer.Refused(NoLoginForGh, HttpStatusCode.Forbidden));
            if (answer.Password is null) _onLog?.Invoke($"gh got no login ({(int)answer.Status})");
            return Results.Text(answer.Password ?? answer.Why, "text/plain", statusCode: (int)answer.Status);
        });

        _app.MapGet("/coolify/token", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            var requestedEnv = request.Query["environment"].FirstOrDefault() ?? "(none)";
            var requestedApp = request.Query["app"].FirstOrDefault() ?? "(none)";

            // Log all available apps for this job for debugging
            var allApps = _tokenStore?.GetAllByJobId(claims.JobId) ?? new List<CoolifyAppMatch>();
            _onLog?.Invoke($"Token request: job={claims.JobId}, requested_app={requestedApp}, requested_env={requestedEnv}, available_apps=[{string.Join(", ", allApps.Select(a => $"{a.Name}(uuid={a.Uuid}, env={a.EnvironmentName})"))}]");

            var resolution = await ResolveAppWithRelookupAsync(claims, request);
            if (resolution.IsAmbiguous)
                return AmbiguousResponse(resolution, request);

            var app = resolution.App;
            if (app == null)
            {
                if (_tokenStore?.GetLookupFailure(claims.JobId) is { } failure)
                    return LookupFailedResponse(failure, request);

                allApps = _tokenStore?.GetAllByJobId(claims.JobId) ?? new List<CoolifyAppMatch>();
                return Results.Json(new { error = "app not found", requested_app = requestedApp, requested_environment = requestedEnv, available = allApps.Select(a => new { a.Name, a.Uuid, environment = a.EnvironmentName }) }, statusCode: 404);
            }

            allApps = _tokenStore?.GetAllByJobId(claims.JobId) ?? allApps;

            if (resolution.TieBreak != null)
                _onLog?.Invoke($"Tie broken by instance role: {resolution.TieBreak}");

            var resolved = requestedApp != "(none)" ? "app-name"
                : app.EnvironmentName == requestedEnv ? "exact"
                : "fallback";
            _onLog?.Invoke($"Resolved: {app.Name} (uuid={app.Uuid}, env={app.EnvironmentName}) [{resolved} match for '{requestedEnv}']");
            return Results.Json(new
            {
                webhook_url = app.WebhookUrl,
                fqdn = app.Fqdn,
                environment = app.EnvironmentName,
                resolved_from = resolved,
                available_environments = allApps.Select(a => new { a.Name, environment = a.EnvironmentName, a.Uuid })
            });
        });

        _app.MapPost("/coolify/deploy", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            var resolution = await ResolveAppWithRelookupAsync(claims, request);
            if (resolution.IsAmbiguous)
                return AmbiguousResponse(resolution, request);

            var app = resolution.App;
            if (app == null && _tokenStore?.GetLookupFailure(claims.JobId) is { } failure)
                return LookupFailedResponse(failure, request);

            if (app == null)
            {
                // Name the miss. This endpoint used to answer a bare "app not found", which reads as
                // "this repo has no Coolify app" even when the real cause is a name the job asked for
                // and cannot have.
                var candidates = _tokenStore?.GetAllByJobId(claims.JobId) ?? new List<CoolifyAppMatch>();
                return Results.Json(new
                {
                    error = "app not found",
                    requested_app = request.Query["app"].FirstOrDefault() ?? "(none)",
                    requested_environment = request.Query["environment"].FirstOrDefault() ?? "(none)",
                    available = candidates.Select(a => new { a.Name, a.Uuid, environment = a.EnvironmentName })
                }, statusCode: 404);
            }

            if (resolution.TieBreak != null)
                _onLog?.Invoke($"Tie broken by instance role: {resolution.TieBreak}");

            // claims.AppUuid is only set when the job named an app outright; the usual path resolves
            // it from the environment, so log what we are actually deploying, not the empty claim.
            _onLog?.Invoke($"Proxying deploy for app {app.Name} (uuid={app.Uuid}, instance={app.InstanceUrl}, job {claims.JobId})");

            try
            {
                var deployUrl = app.WebhookUrl;

                // POST, not GET. Coolify 4.3.14 moved every action endpoint (/deploy, and the
                // application start/restart/stop routes) to POST and answers GET with a 405 and
                // `Allow: POST` from OtherController::post_required. The uuid stays in the query
                // string — deploy() reads it with $request->input(), which covers both.
                var result = await ProxyCoolifyAsync(CoolifyProxyHttp, () =>
                {
                    var deployRequest = new HttpRequestMessage(HttpMethod.Post, deployUrl);
                    deployRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", app.Token);
                    return deployRequest;
                }, retryOn429: 2);

                _onLog?.Invoke($"Deploy proxy response: {StatusOf(result)} for app {app.Uuid}");
                return result;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"Deploy proxy error for app {app.Uuid}: {ex.Message}");
                return Results.Json(new { error = $"proxy error: {ex.Message}" }, statusCode: 502);
            }
        });

        _app.MapGet("/coolify/deployments/{uuid}", async (string uuid, HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            var resolution = ResolveApp(claims, request);
            if (resolution.IsAmbiguous)
                return AmbiguousResponse(resolution, request);

            var app = resolution.App;
            if (app == null && _tokenStore?.GetLookupFailure(claims.JobId) is { } failure)
                return LookupFailedResponse(failure, request);
            if (app == null)
                return Results.Json(new { error = "app not found" }, statusCode: 404);

            try
            {
                var baseUrl = app.InstanceUrl.TrimEnd('/');
                var result = await ProxyCoolifyAsync(CoolifyProxyHttp, () =>
                {
                    var statusRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/deployments/{uuid}");
                    statusRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", app.Token);
                    return statusRequest;
                }, retryOn429: 0);
                if (StatusOf(result) is not (>= 200 and < 300))
                    _onLog?.Invoke($"Deployment status proxy answered {StatusOf(result)} for deployment {uuid}");
                return result;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"Deployment status proxy error: {ex.Message}");
                return Results.Json(new { error = $"proxy error: {ex.Message}" }, statusCode: 502);
            }
        });

        _app.MapGet("/coolify/applications/{uuid}", async (string uuid, HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            var resolution = ResolveApp(claims, request);
            if (resolution.IsAmbiguous)
                return AmbiguousResponse(resolution, request);

            var app = resolution.App;
            if (app == null && _tokenStore?.GetLookupFailure(claims.JobId) is { } failure)
                return LookupFailedResponse(failure, request);
            if (app == null)
                return Results.Json(new { error = "app not found" }, statusCode: 404);

            try
            {
                var baseUrl = app.InstanceUrl.TrimEnd('/');
                var result = await ProxyCoolifyAsync(CoolifyProxyHttp, () =>
                {
                    var healthRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/applications/{uuid}");
                    healthRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", app.Token);
                    return healthRequest;
                }, retryOn429: 0);
                if (StatusOf(result) is not (>= 200 and < 300))
                    _onLog?.Invoke($"Application status proxy answered {StatusOf(result)} for app {uuid}");
                return result;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"Application status proxy error: {ex.Message}");
                return Results.Json(new { error = $"proxy error: {ex.Message}" }, statusCode: 502);
            }
        });

        _app.MapGet("/registry/credential", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            var hostname = request.Query["hostname"].FirstOrDefault();
            if (string.IsNullOrEmpty(hostname))
                return Results.Json(new { error = "hostname required" }, statusCode: 400);

            if (_registryConfig == null)
                return Results.Json(new { error = "registry service unavailable" }, statusCode: 503);

            var entry = await _registryConfig.GetByHostnameAsync(hostname);
            if (entry == null)
                return Results.Json(new { error = $"No registry registered for {hostname}" }, statusCode: 404);

            _onLog?.Invoke($"Registry credential served for: {hostname}");
            return Results.Json(new { username = entry.Username, password = entry.Password });
        });

        // Vend a short-lived, materialized signing PFX to an in-container `pks sign`. The encrypted
        // blob + KEK stay on the host; only a one-shot PFX (random password) crosses the socket.
        _app.MapGet("/cert/pfx", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            if (_certStore == null)
                return Results.Json(new { error = "cert service unavailable" }, statusCode: 503);

            var id = request.Query["id"].FirstOrDefault();
            CertRecord? record;
            if (!string.IsNullOrWhiteSpace(id)) record = await _certStore.FindAsync(id);
            else
            {
                var all = await _certStore.ListAsync();
                record = all.Count == 1 ? all[0] : null;
            }

            if (record == null)
                return Results.Json(new { error = "no certificate available" }, statusCode: 404);

            using var pfx = await _certStore.MaterializePfxAsync(record.Id);
            var bytes = await File.ReadAllBytesAsync(pfx.Path);
            _onLog?.Invoke($"Signing cert served: {record.Id} ({record.Thumbprint})");
            return Results.Json(new
            {
                pfxBase64 = Convert.ToBase64String(bytes),
                password = pfx.Password,
                thumbprint = record.Thumbprint,
                publicCertPem = record.PublicCertPem,
            });
        });

        // Vend the host's Expo robot token to a job that asked for it. Scoped twice: the per-job JWT
        // proves which repository the job belongs to, and that repository must have been registered
        // with `--expo`. Without the second check every repo on the box could spend the token.
        _app.MapGet("/expo/token", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            if (_expoCredentials == null)
                return Results.Json(new { error = "expo service unavailable" }, statusCode: 503);

            if (!await _expoCredentials.IsRepoAllowedAsync(claims.Owner, claims.Repo))
            {
                _onLog?.Invoke($"Expo token DENIED for {claims.Owner}/{claims.Repo} (not registered with --expo)");
                return Results.Json(
                    new { error = $"{claims.Owner}/{claims.Repo} is not registered for Expo access" },
                    statusCode: 403);
            }

            var token = await _expoCredentials.RevealTokenAsync();
            if (string.IsNullOrEmpty(token))
                return Results.Json(
                    new { error = "No Expo token stored — run 'pks expo init' on the runner host" },
                    statusCode: 404);

            _onLog?.Invoke($"Expo token served for {claims.Owner}/{claims.Repo} (job {claims.JobId})");
            // Revealed explicitly, for the same reason as /git-credential: this response *is* the
            // credential handoff, and a default-serialized SecretValue would ship "***" and fail
            // later with an error naming the wrong cause.
            return Results.Json(new { token });
        });

        // TypeSafe (Jev). Two routes, one gate: the job's repository must have been allowed with
        // `pks typesafe allow owner/repo`. The proxy is the one to use — the request body goes up
        // with the host's key and the answer comes back, so the key never enters the container.
        // /typesafe/token hands the raw key to a job that must run an SDK; same trade Expo makes.
        _app.MapPost("/typesafe/systemone", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            if (_typeSafe == null)
                return Results.Json(new { error = "typesafe service unavailable" }, statusCode: 503);

            if (!await _typeSafe.IsRepoAllowedAsync(claims.Owner, claims.Repo))
            {
                _onLog?.Invoke($"TypeSafe call DENIED for {claims.Owner}/{claims.Repo} (not allowed with 'pks typesafe allow')");
                return Results.Json(
                    new { error = $"{claims.Owner}/{claims.Repo} is not allowed to use TypeSafe on this runner" },
                    statusCode: 403);
            }

            string body;
            using (var reader = new StreamReader(request.Body))
                body = await reader.ReadToEndAsync();
            if (body.Length > 1_000_000)
                return Results.Json(new { error = "request body over 1 MB" }, statusCode: 413);

            var result = await _typeSafe.EvaluateAsync(body);
            _onLog?.Invoke($"TypeSafe call for {claims.Owner}/{claims.Repo} (job {claims.JobId}) → HTTP {result.StatusCode}");
            return Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
        });

        _app.MapGet("/typesafe/token", async (HttpRequest request) =>
        {
            var claims = ValidateRequest(request);
            if (claims == null)
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);

            if (_typeSafe == null)
                return Results.Json(new { error = "typesafe service unavailable" }, statusCode: 503);

            if (!await _typeSafe.IsRepoAllowedAsync(claims.Owner, claims.Repo))
            {
                _onLog?.Invoke($"TypeSafe token DENIED for {claims.Owner}/{claims.Repo} (not allowed with 'pks typesafe allow')");
                return Results.Json(
                    new { error = $"{claims.Owner}/{claims.Repo} is not allowed to use TypeSafe on this runner" },
                    statusCode: 403);
            }

            var apiKey = await _typeSafe.RevealApiKeyAsync();
            if (string.IsNullOrEmpty(apiKey))
                return Results.Json(
                    new { error = "No TypeSafe API key stored — run 'pks typesafe init' on the runner host" },
                    statusCode: 404);

            _onLog?.Invoke($"TypeSafe key served for {claims.Owner}/{claims.Repo} (job {claims.JobId})");
            // Revealed explicitly, for the same reason as /expo/token: this response *is* the
            // credential handoff, and a masked serialization would ship "***".
            return Results.Json(new
            {
                apiKey,
                model = await _typeSafe.GetDefaultModelAsync(),
                baseUrl = TypeSafeCredentialService.BaseUrl,
            });
        });

        await _app.StartAsync(ct);

        // Make socket world-accessible so container users (e.g. 'node') can connect
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (File.Exists(_socketPath))
            {
                File.SetUnixFileMode(_socketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
            }

        }
    }

    /// <inheritdoc cref="OperatorGitHubToken"/>
    internal Task<PKS.Infrastructure.Services.Models.GitHubStoredToken?> GetFreshOperatorTokenAsync(string host) =>
        OperatorGitHubToken.GetFreshAsync(_githubAuth, host, _onLog);

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (_keys != null) await _keys.DrainAsync(TimeSpan.FromSeconds(5));

        if (File.Exists(_socketPath))
            File.Delete(_socketPath);
    }
}
