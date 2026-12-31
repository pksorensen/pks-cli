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
/// Several runners on one machine share one GitHub login. After an update on 2026-12-31 two of them
/// started together with an expired token: one renewed it, GitHub refused the other, and that one
/// stood waiting for somebody to type a sign-in code although a working login was stored.
/// </summary>
[Trait("Category", "Core")]
[Trait("Speed", "Fast")]
public class GitHubSharedLoginTests
{
    private const string StorageKey = "github.auth.token";
    private const string Refused = """{"error":"bad_refresh_token","error_description":"The refresh token passed is incorrect or expired."}""";

    private static string Login(string token, DateTime expiresAt) => $$"""
        {"access_token":"{{token}}","refresh_token":"ghr_{{token}}","scopes":["repo"],"created_at":"2026-12-01T10:00:00Z",
         "expires_at":"{{expiresAt:yyyy-MM-ddTHH:mm:ssZ}}","is_valid":true,"last_validated":"2026-12-01T10:00:00Z"}
        """;

    private static readonly string Expired = Login("old", DateTime.UtcNow.AddMinutes(-5));

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond());
    }

    /// <param name="stored">What is stored at each look; the last one stays.</param>
    private static (GitHubAuthenticationService Service, Mock<IConfigurationService> Config) Build(Func<HttpResponseMessage> respond, params string[] stored)
    {
        var looks = 0;
        var config = new Mock<IConfigurationService>();
        return (new GitHubAuthenticationService(
            new HttpClient(new StubHandler(respond)),
            config.Object,
            NullLogger<GitHubAuthenticationService>.Instance,
            FakeSecretResolver.BackedBy(_ => Task.FromResult<string?>(stored[Math.Min(looks++, stored.Length - 1)])),
            new GitHubAuthConfig { ApiBaseUrl = "https://api.github.test", TokenUrl = "https://github.test/token" })
        { RenewedElsewhereInterval = TimeSpan.Zero }, config);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

    [Fact]
    public async Task ARefusedRefresh_UsesTheLoginAnotherProcessStoredShortlyAfter()
    {
        var (service, _) = Build(() => Answer(HttpStatusCode.OK, Refused), Expired, Expired, Expired, Login("new", DateTime.UtcNow.AddHours(8)));

        (await service.RefreshTokenAsync())!.AccessToken.Reveal().Should().Be("new");
    }

    [Fact]
    public async Task ARefusedRefresh_IsStillAFailureWhenNobodyRenewedTheLogin()
    {
        var (same, _) = Build(() => Answer(HttpStatusCode.OK, Refused), Expired);
        (await same.RefreshTokenAsync()).Should().BeNull();

        var (alsoExpired, _) = Build(() => Answer(HttpStatusCode.OK, Refused), Expired, Login("other", DateTime.UtcNow.AddMinutes(-1)));
        (await alsoExpired.RefreshTokenAsync()).Should().BeNull("another login that has expired is no better");
    }

    [Fact]
    public async Task ARejectedToken_DoesNotDeleteTheLoginThatReplacedIt()
    {
        var later = DateTime.UtcNow.AddHours(8);
        var (service, config) = Build(() => Answer(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}"""), Login("old", later), Login("new", later));

        (await service.IsAuthenticatedAsync()).Should().BeTrue();
        config.Verify(c => c.DeleteAsync(StorageKey), Times.Never);
    }
}
