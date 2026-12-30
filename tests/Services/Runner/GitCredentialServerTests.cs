using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// The credential server is the one place where masking a credential would be worse than leaking it:
/// its whole job is to hand git the token, and the response is an anonymous object serialized with
/// default options — which masks <see cref="SecretValue"/> by design. Nothing else in the suite would
/// notice a regression here, because a masked token still produces a well-formed 200 response and only
/// fails much later, inside a container, as an authentication error that names the wrong cause.
/// </summary>
public class GitCredentialServerTests
{
    private static HttpClient ClientFor(string socketPath) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    })
    { BaseAddress = new Uri("http://localhost") };

    private static GitCredentialServer ServerWith(GitHubStoredToken? stored, string socketId)
    {
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>())).ReturnsAsync(stored);
        return new GitCredentialServer(auth.Object, socketId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task ServesThePlaintextToken_NotTheMask()
    {
        await using var server = ServerWith(
            new GitHubStoredToken { AccessToken = SecretValue.From("gho_live_token"), IsValid = true },
            $"test-{Guid.NewGuid():N}");
        await server.StartAsync();

        using var client = ClientFor(server.SocketPath);
        var response = await client.GetAsync("/git-credential?host=github.com");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("password").GetString().Should().Be("gho_live_token");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task ReportsUnavailableWhenNothingIsStored()
    {
        // Absent is answered as 503, not as an empty password: a blank credential looks to git like a
        // wrong one, and whoever debugs it goes after the wrong problem.
        await using var server = ServerWith(null, $"test-{Guid.NewGuid():N}");
        await server.StartAsync();

        using var client = ClientFor(server.SocketPath);
        var response = await client.GetAsync("/git-credential?host=github.com");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    private static async Task<HttpResponseMessage> AskAsync(Mock<IGitHubAuthenticationService> auth)
    {
        await using var server = new GitCredentialServer(auth.Object, $"test-{Guid.NewGuid():N}");
        await server.StartAsync();
        using var client = ClientFor(server.SocketPath);
        return await client.GetAsync("/git-credential?host=github.com");
    }

    private static async Task<string?> PasswordOf(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("password").GetString();

    private static GitHubStoredToken AppUserToken(string value, TimeSpan expiresIn) => new()
    {
        AccessToken = SecretValue.From(value),
        RefreshToken = SecretValue.From("ghr_refresh"),
        IsValid = true,
        ExpiresAt = DateTime.UtcNow + expiresIn
    };

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task RefreshesAnExpiredAppUserToken_BeforeServingIt()
    {
        // GitHub App user tokens live eight hours. Serving the stored one past that made every clone
        // fail with "Invalid username or token" from the ninth hour after the operator's login.
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_expired", TimeSpan.FromHours(-20)));
        auth.Setup(a => a.RefreshTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_fresh", TimeSpan.FromHours(8)));

        var response = await AskAsync(auth);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PasswordOf(response)).Should().Be("ghu_fresh");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task RefreshesATokenAboutToExpire()
    {
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_old", TimeSpan.FromMinutes(3)));
        auth.Setup(a => a.RefreshTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_fresh", TimeSpan.FromHours(8)));

        (await PasswordOf(await AskAsync(auth))).Should().Be("ghu_fresh");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task DoesNotRefreshATokenWithTimeLeft()
    {
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_valid", TimeSpan.FromHours(5)));

        (await PasswordOf(await AskAsync(auth))).Should().Be("ghu_valid");
        auth.Verify(a => a.RefreshTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task DoesNotRefreshATokenWithoutExpiry()
    {
        // A PAT or a classic OAuth token records no expiry and has nothing to refresh with.
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(new GitHubStoredToken { AccessToken = SecretValue.From("gho_classic"), IsValid = true });

        (await PasswordOf(await AskAsync(auth))).Should().Be("gho_classic");
        auth.Verify(a => a.RefreshTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task ExpiredAndUnrefreshable_IsUnavailable_NotADeadToken()
    {
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_expired", TimeSpan.FromHours(-1)));
        auth.Setup(a => a.RefreshTokenAsync(It.IsAny<string?>())).ReturnsAsync((GitHubStoredToken?)null);

        (await AskAsync(auth)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task NearlyExpiredAndRefreshFails_StillServesTheCurrentToken()
    {
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(AppUserToken("ghu_still_good", TimeSpan.FromMinutes(4)));
        auth.Setup(a => a.RefreshTokenAsync(It.IsAny<string?>())).ReturnsAsync((GitHubStoredToken?)null);

        (await PasswordOf(await AskAsync(auth))).Should().Be("ghu_still_good");
    }
}
