using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// A job whose repository lives on git.agentics.dk used to be handed the operator's GitHub token
/// for it: git.agentics.dk refused the push, and the same answer gave a customer's job the
/// operator's GitHub identity for any repository it cared to name. Measured 2026-12-04 on the
/// first order-built site.
/// </summary>
public class GitCredentialSelfHostedRepoTests : TestBase
{
    private const string RepoUrl = "https://git.agentics.dk/havnen-kajak-aps/hjemmeside.git";

    private static HttpClient ClientFor(string socketPath) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    });

    private static (GitCredentialServer Server, JobTokenService Tokens) Build()
    {
        var tokens = new JobTokenService();
        var github = new Mock<IGitHubAuthenticationService>();
        github.Setup(g => g.GetStoredTokenAsync())
            .ReturnsAsync(new GitHubStoredToken { AccessToken = PKS.Infrastructure.Services.Security.SecretValue.From("ghu_operator"), IsValid = true });
        var server = new GitCredentialServer(github.Object, Guid.NewGuid().ToString("n")[..8], tokenService: tokens);
        return (server, tokens);
    }

    private static async Task<(HttpStatusCode Status, string? Password, string? Username)> AskAsync(
        GitCredentialServer server, string query, string? bearer)
    {
        using var http = ClientFor(server.SocketPath);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost/git-credential?{query}");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await http.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, null, null);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode,
            json.TryGetProperty("password", out var p) ? p.GetString() : null,
            json.TryGetProperty("username", out var u) ? u.GetString() : null);
    }

    private static string JobToken(JobTokenService tokens, string jobId) =>
        tokens.CreateToken("havnen-kajak-aps", "hjemmeside", "main", "", "", jobId,
            entitledRepos: new[] { "havnen-kajak-aps/hjemmeside" });

    /// <summary>
    /// A station without autoGit gets no commitBackRepository; its token only rides in the
    /// repository URL. Wire stations' own pushes were refused because nothing was registered.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task Without_an_explicit_token_the_password_in_the_repository_url_is_used()
    {
        var (server, tokens) = Build();
        server.RegisterJobRepositoryCredential("job-1",
            "https://x-access-token:url-token-1@git.agentics.dk/havnen-kajak-aps/hjemmeside.git", null);
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", JobToken(tokens, "job-1"));
            r.Status.Should().Be(HttpStatusCode.OK);
            r.Password.Should().Be("url-token-1");
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task The_job_gets_its_own_repository_token_for_its_self_hosted_repository()
    {
        var (server, tokens) = Build();
        server.RegisterJobRepositoryCredential("job-1", RepoUrl, "repo-token-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", JobToken(tokens, "job-1"));
            r.Status.Should().Be(HttpStatusCode.OK);
            r.Password.Should().Be("repo-token-1");
            r.Username.Should().Be("x-access-token");
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task A_job_with_a_self_hosted_repository_never_gets_the_operators_GitHub_token()
    {
        var (server, tokens) = Build();
        server.RegisterJobRepositoryCredential("job-1", RepoUrl, "repo-token-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=github.com&repo=pksorensen/agentic-live-www.git", JobToken(tokens, "job-1"));
            r.Status.Should().Be(HttpStatusCode.Forbidden);
        }
        finally { await server.DisposeAsync(); }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    [InlineData("host=git.agentics.dk&repo=someone-else/site.git", true)]
    [InlineData("host=git.example.com&repo=havnen-kajak-aps/hjemmeside.git", true)]
    [InlineData("host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", false)]
    public async Task A_non_GitHub_host_is_never_answered_with_the_GitHub_token(string query, bool withToken)
    {
        var (server, tokens) = Build();
        server.RegisterJobRepositoryCredential("job-1", RepoUrl, "repo-token-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, query, withToken ? JobToken(tokens, "job-1") : null);
            r.Status.Should().NotBe(HttpStatusCode.OK);
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task A_forgotten_job_gets_nothing_and_another_job_keeps_its_own()
    {
        var (server, tokens) = Build();
        server.RegisterJobRepositoryCredential("job-1", RepoUrl, "repo-token-1");
        server.RegisterJobRepositoryCredential("job-2", RepoUrl, "repo-token-2");
        server.ForgetJob("job-1");
        await server.StartAsync();
        try
        {
            var gone = await AskAsync(server, "host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", JobToken(tokens, "job-1"));
            gone.Status.Should().NotBe(HttpStatusCode.OK);
            var kept = await AskAsync(server, "host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", JobToken(tokens, "job-2"));
            kept.Password.Should().Be("repo-token-2");
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task A_GitHub_job_is_unchanged()
    {
        var (server, tokens) = Build();
        await server.StartAsync();
        try
        {
            var token = tokens.CreateToken("pksorensen", "commuteconnects", "main", "", "", "job-9");
            var r = await AskAsync(server, "host=github.com&repo=pksorensen/commuteconnects.git", token);
            r.Status.Should().Be(HttpStatusCode.OK);
            r.Password.Should().Be("ghu_operator");
        }
        finally { await server.DisposeAsync(); }
    }
    /// <summary>
    /// A line bound to a hosted repository (agentics.dk's boundRepo) is isolated from code. Before
    /// 2026-12-13 the runner did not read the field, so in operator mode such a job could still be
    /// answered with the operator's GitHub token.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task A_bound_job_never_gets_a_GitHub_identity_even_without_a_registered_repository_token()
    {
        var (server, tokens) = Build();
        server.RegisterBoundJob("job-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=github.com&repo=pksorensen/agentic-live-www.git", JobToken(tokens, "job-1"));
            r.Status.Should().Be(HttpStatusCode.Forbidden);
        }
        finally { await server.DisposeAsync(); }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    [InlineData(null)]
    [InlineData("not-a-valid-job-token")]
    public async Task While_a_bound_job_runs_an_unauthenticated_GitHub_request_is_refused(string? bearer)
    {
        var (server, _) = Build();
        server.RegisterBoundJob("job-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=github.com&repo=pksorensen/agentic-live-www.git", bearer);
            r.Status.Should().Be(HttpStatusCode.Forbidden);
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task A_bound_job_still_gets_its_own_hosted_repository_and_others_keep_GitHub()
    {
        var (server, tokens) = Build();
        server.RegisterBoundJob("job-1");
        server.RegisterJobRepositoryCredential("job-1", RepoUrl, "repo-token-1");
        await server.StartAsync();
        try
        {
            var own = await AskAsync(server, "host=git.agentics.dk&repo=havnen-kajak-aps/hjemmeside.git", JobToken(tokens, "job-1"));
            own.Password.Should().Be("repo-token-1");

            var other = tokens.CreateToken("pksorensen", "commuteconnects", "main", "", "", "job-9");
            var gh = await AskAsync(server, "host=github.com&repo=pksorensen/commuteconnects.git", other);
            gh.Password.Should().Be("ghu_operator");
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Speed", "Medium")]
    public async Task Forgetting_the_bound_job_reopens_unauthenticated_requests()
    {
        var (server, _) = Build();
        server.RegisterBoundJob("job-1");
        server.ForgetJob("job-1");
        await server.StartAsync();
        try
        {
            var r = await AskAsync(server, "host=github.com&repo=pksorensen/commuteconnects.git", null);
            r.Password.Should().Be("ghu_operator");
        }
        finally { await server.DisposeAsync(); }
    }
}
