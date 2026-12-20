using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.CLI.Tests.Security;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using Xunit;

namespace PKS.CLI.Tests.Services.GitHub;

/// <summary>
/// IsAuthenticatedAsync re-validates a stored token against GET /user and deletes it when that
/// fails. On 2026-12-20 it failed because the account's rate limit was spent: GitHub answered 403,
/// `pks github runner init` treated that as a dead token and deleted the login on both runner
/// hosts. The daemons kept polling on the copy in memory, but every private clone failed and the
/// next refresh had nothing to refresh. Only GitHub saying the credential itself is bad — 401 —
/// may delete it.
/// </summary>
public class GitHubTokenValidationClearTests
{
    private const string StorageKey = "github.auth.token";

    // Validated long ago, so IsAuthenticatedAsync goes to the network.
    private const string StaleToken = """
        {"access_token":"gho_live","refresh_token":"ghr_live","scopes":["repo"],
         "created_at":"2026-12-01T10:00:00Z","is_valid":true,"last_validated":"2026-12-01T10:00:00Z"}
        """;

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond());
    }

    private static (GitHubAuthenticationService Service, Mock<IConfigurationService> Config) Build(Func<HttpResponseMessage> respond)
    {
        var config = new Mock<IConfigurationService>();
        var secrets = FakeSecretResolver.Empty.With(StorageKey, StaleToken);
        var service = new GitHubAuthenticationService(
            new HttpClient(new StubHandler(respond)),
            config.Object,
            NullLogger<GitHubAuthenticationService>.Instance,
            secrets,
            new GitHubAuthConfig { ApiBaseUrl = "https://api.github.test" });
        return (service, config);
    }

    private static HttpResponseMessage RateLimited()
    {
        var r = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"message":"API rate limit exceeded for user ID 1."}""")
        };
        r.Headers.Add("X-RateLimit-Remaining", "0");
        return r;
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task RateLimited403_KeepsTheStoredToken()
    {
        var (service, config) = Build(RateLimited);

        var authenticated = await service.IsAuthenticatedAsync();

        authenticated.Should().BeTrue("a spent rate limit says nothing about the credential");
        config.Verify(c => c.DeleteAsync(StorageKey), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ServerErrorOrNetworkFailure_KeepsTheStoredToken()
    {
        var (fiveHundred, config500) = Build(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        (await fiveHundred.IsAuthenticatedAsync()).Should().BeTrue();
        config500.Verify(c => c.DeleteAsync(StorageKey), Times.Never);

        var (offline, configOffline) = Build(() => throw new HttpRequestException("no route to host"));
        (await offline.IsAuthenticatedAsync()).Should().BeTrue();
        configOffline.Verify(c => c.DeleteAsync(StorageKey), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Unauthorized401_StillClearsTheStoredToken()
    {
        var (service, config) = Build(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"message":"Bad credentials"}""")
        });

        var authenticated = await service.IsAuthenticatedAsync();

        authenticated.Should().BeFalse();
        config.Verify(c => c.DeleteAsync(StorageKey), Times.Once);
    }
}
