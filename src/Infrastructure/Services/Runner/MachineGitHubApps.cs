using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>A GitHub App whose key is on this machine, without the key.</summary>
/// <param name="Account">The GitHub account that owns the App. It is private, so it only works on that account's repositories.</param>
public sealed record MachineGitHubApp(string Account, bool Organization, string AppId, string Slug)
{
    public string InstallUrl => $"https://github.com/apps/{Slug}/installations/new";

    public string SettingsUrl => SettingsUrlFor(Account, Organization, Slug);

    internal static string SettingsUrlFor(string account, bool organization, string slug) =>
        $"https://github.com/{(organization ? $"organizations/{account}/" : "")}settings/apps/{slug}";
}

/// <summary>
/// The GitHub Apps that belong to this machine, one per GitHub account that owns repositories.
///
/// The keys are in the encrypted secret store and never leave this class. What comes out is a token
/// for one repository that lasts an hour. Who asks for it, and for what, is not known here.
/// </summary>
public sealed partial class MachineGitHubApps : IRepositoryTokens, IDisposable
{
    private const string KeyPrefix = "github-app:";

    private readonly ISecretStore _store;
    private readonly ISecretResolver _secrets;
    private readonly HttpClient _http;
    private readonly Dictionary<string, (SecretDescriptor Stored, GitHubAppTokenService Tokens)> _services = new();

    public MachineGitHubApps(ISecretStore store, ISecretResolver secrets, HttpMessageHandler? handler = null)
    {
        _store = store;
        _secrets = secrets;
        // Without a propagator there is no trace of the requests. The address of one of them is a secret.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { ActivityHeadersPropagator = null, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>What is stored. A class and not a record, so that no log line can print the key.</summary>
    private sealed class StoredApp
    {
        public string Account { get; set; } = "";
        public bool Organization { get; set; }
        public string AppId { get; set; } = "";
        public string Slug { get; set; } = "";
        public string Pem { get; set; } = "";
    }

    /// <summary>Reads owner/repo, or the address of a repository on github.com.</summary>
    public static (string Owner, string Repo)? ParseRepository(string? value) =>
        RepositoryShape().Match(value?.Trim() ?? "") is { Success: true } match ? (match.Groups[1].Value, match.Groups[2].Value) : null;

    [GeneratedRegex(@"\A(?:https://(?:[^/@]+@)?github\.com/|git@github\.com:)?([A-Za-z0-9_-]+)/([A-Za-z0-9._-]+?)(?:\.git)?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex RepositoryShape();

    private static string KeyFor(string account) => KeyPrefix + account.ToLowerInvariant();

    private async Task<StoredApp?> LoadAsync(string account) =>
        await _secrets.RevealAsync(KeyFor(account)) is { } json ? JsonSerializer.Deserialize<StoredApp>(json) : null;

    public async Task<MachineGitHubApp?> FindAsync(string account) =>
        await LoadAsync(account) is { } app ? new MachineGitHubApp(app.Account, app.Organization, app.AppId, app.Slug) : null;

    public async Task<IReadOnlyList<MachineGitHubApp>> ListAsync()
    {
        var apps = new List<MachineGitHubApp>();
        foreach (var stored in await _store.ListAsync())
            if (stored.Key.StartsWith(KeyPrefix, StringComparison.Ordinal) && await FindAsync(stored.Key[KeyPrefix.Length..]) is { } app)
                apps.Add(app);
        return apps;
    }

    /// <summary>Whether the account is an organisation, or null when GitHub does not say.</summary>
    public async Task<bool?> IsOrganizationAsync(string account, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"https://api.github.com/users/{Uri.EscapeDataString(account)}", ct);
            if (!response.IsSuccessStatusCode) return null;
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.TryGetProperty("type", out var type) ? type.GetString() == "Organization" : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Trades the code GitHub sent back for the new App and saves its key. The code works once, so
    /// this is not cancelled halfway. No message from here holds the code, the address or the answer.
    /// </summary>
    public async Task<MachineGitHubApp> CreateAsync(string account, string code)
    {
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(HttpMethod.Post, $"https://api.github.com/app-manifests/{Uri.EscapeDataString(code)}/conversions", default);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new InvalidOperationException("GitHub did not answer, so the App's key could not be fetched. Delete the App on GitHub and start again.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"GitHub did not hand over the App's key (HTTP {(int)response.StatusCode}). It does so once, and within an hour. Delete the App on GitHub and start again.");

            var app = new StoredApp();
            try
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var root = body.RootElement;
                var owner = root.GetProperty("owner");
                app.AppId = root.GetProperty("id").GetInt64().ToString();
                app.Slug = root.GetProperty("slug").GetString() ?? "";
                app.Pem = root.GetProperty("pem").GetString() ?? "";
                app.Account = owner.GetProperty("login").GetString() ?? "";
                app.Organization = owner.TryGetProperty("type", out var type) && type.GetString() == "Organization";
                // The key is read here, so that one that cannot be used is not found out by a thread.
                new GitHubAppTokenService(new GitHubAppConfig(app.AppId, app.Slug, app.Pem), _http).Dispose();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
            {
                throw new InvalidOperationException("GitHub's answer about the new App could not be read. Delete the App on GitHub and start again.");
            }

            var settings = MachineGitHubApp.SettingsUrlFor(app.Account, app.Organization, app.Slug);
            if (!app.Account.Equals(account, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"the App was made on the account {app.Account}, but the repositories belong to {account}. Its key was not saved. " +
                    $"Delete it at {settings}, sign in to GitHub as {account} and start again");
            try
            {
                await _store.SetAsync(KeyFor(app.Account), JsonSerializer.Serialize(app));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"the App's key could not be saved: {ex.Message} Delete the App at {settings} and start again");
            }
            return new MachineGitHubApp(app.Account, app.Organization, app.AppId, app.Slug);
        }
    }

    public Task<InstallationToken> GetInstallationTokenAsync(string owner, string repo, CancellationToken cancellationToken = default) =>
        AskAsync(owner, tokens => tokens.GetInstallationTokenAsync(owner, repo, cancellationToken));

    public Task<InstallationToken> MakeTokenAsync(string owner, string repo, CancellationToken cancellationToken = default) =>
        AskAsync(owner, tokens => tokens.MakeTokenAsync(owner, repo, cancellationToken));

    public Task GiveBackAsync(InstallationToken token, CancellationToken cancellationToken = default) =>
        GitHubAppTokenService.GiveBackAsync(_http, token, cancellationToken);

    private async Task<InstallationToken> AskAsync(string owner, Func<GitHubAppTokenService, Task<InstallationToken>> ask)
    {
        var (tokens, used) = await TokensAsync(owner, forget: false);
        try
        {
            return await ask(tokens);
        }
        catch (GitHubAppRefusedException) when (used)
        {
            // It remembers installations, and this one may have been removed and made again.
            (tokens, _) = await TokensAsync(owner, forget: true);
            return await ask(tokens);
        }
    }

    /// <summary>
    /// Whether there can be a token for this repository. GitHub is asked every time. Throws an
    /// <see cref="HttpRequestException"/> when it does not give an answer.
    /// </summary>
    public async Task<RepositoryAccess> CheckAsync(string owner, string repo, CancellationToken cancellationToken = default)
    {
        if (await LoadAsync(owner) is not { } app) return new(NoApp(owner, repo));
        try
        {
            using (var fresh = new GitHubAppTokenService(new GitHubAppConfig(app.AppId, app.Slug, app.Pem), _http))
                if (await fresh.FindInstallationIdAsync(owner, repo, cancellationToken) is null) return NotInstalled();
            await GetInstallationTokenAsync(owner, repo, cancellationToken);
            return new(null);
        }
        catch (GitHubAppNotInstalledException)
        {
            return NotInstalled();
        }
        catch (GitHubAppRefusedException ex)
        {
            return new($"GitHub refuses the App {app.Slug} (HTTP {(int)ex.Status}). If it or its key was deleted, run 'pks github app {owner}/{repo} --replace'");
        }
        catch (WrongRepositoryKeyException ex)
        {
            return new(ex.Message.TrimEnd('.'));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new HttpRequestException("GitHub did not answer");
        }

        RepositoryAccess NotInstalled() => new(
            $"the GitHub App {app.Slug} may not use {owner}/{repo} yet. Run 'pks github app {owner}/{repo}', or give it the repository at https://github.com/apps/{app.Slug}/installations/new",
            NotInstalled: true);
    }

    private static string NoApp(string owner, string repo) =>
        $"this machine has no GitHub App for {owner}. Run 'pks github app {owner}/{repo}'";

    /// <returns>The App's token service, and whether it has been handed out before.</returns>
    private async Task<(GitHubAppTokenService Tokens, bool Used)> TokensAsync(string owner, bool forget)
    {
        // Looked up every time: another pks may have made the App, or replaced it, a moment ago.
        var stored = await _store.DescribeAsync(KeyFor(owner));
        var app = stored is null ? null : await LoadAsync(owner);
        if (app is null) throw new InvalidOperationException(NoApp(owner, "REPO"));
        lock (_services)
        {
            if (!forget && _services.TryGetValue(stored!.Key, out var known) && known.Stored == stored) return (known.Tokens, true);
            var tokens = new GitHubAppTokenService(new GitHubAppConfig(app.AppId, app.Slug, app.Pem), _http);
            _services[stored!.Key] = (stored, tokens);
            return (tokens, false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("pks-cli");
        return await _http.SendAsync(request, ct);
    }

    public void Dispose() => _http.Dispose();
}

/// <param name="Problem">Why there is no token, or null when there is one.</param>
/// <param name="NotInstalled">The App works, and only lacks the repository.</param>
public sealed record RepositoryAccess(string? Problem, bool NotInstalled = false);

/// <summary>GitHub said no to the App itself: a bad key, a deleted App or a removed installation.</summary>
public sealed class GitHubAppRefusedException(string message, HttpStatusCode status) : InvalidOperationException(message)
{
    public HttpStatusCode Status { get; } = status;
}
