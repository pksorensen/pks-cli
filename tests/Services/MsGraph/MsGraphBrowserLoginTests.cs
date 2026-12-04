using PKS.CLI.Tests.Security;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using Xunit;

namespace PKS.CLI.Tests.Services.MsGraph;

/// <summary>
/// Browser sign-in (authorization code + PKCE) — the way in when a tenant's Conditional
/// Access blocks the device code flow (AADSTS53003).
/// </summary>
public class MsGraphBrowserLoginTests
{
    [Fact]
    public void Pkce_ChallengeMatchesRfc7636AppendixB()
    {
        MsGraphPkce.ChallengeFor("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")
            .Should().Be("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
    }

    [Fact]
    public void Pkce_VerifierIsUrlSafeAndLongEnough()
    {
        var v = MsGraphPkce.CreateVerifier();
        v.Length.Should().BeInRange(43, 128);
        v.Should().MatchRegex("^[A-Za-z0-9_-]+$");
        MsGraphPkce.CreateVerifier().Should().NotBe(v);
    }

    [Fact]
    public void Callback_ParsesFullRedirectUrl()
    {
        var cb = MsGraphAuthorizationCallback.Parse("http://localhost:53100/?code=abc%2F123&state=xyz&session_state=s");
        cb.Code.Should().Be("abc/123");
        cb.State.Should().Be("xyz");
        cb.Error.Should().BeNull();
    }

    [Fact]
    public void Callback_ParsesBareQueryAndError()
    {
        var cb = MsGraphAuthorizationCallback.Parse("?error=access_denied&error_description=AADSTS53003%3A+blocked&state=xyz");
        cb.Code.Should().BeNull();
        cb.Error.Should().Be("access_denied");
        cb.ErrorDescription.Should().Be("AADSTS53003: blocked");
    }

    [Fact]
    public void Callback_ReturnsNullForTextWithoutCodeOrError()
    {
        MsGraphAuthorizationCallback.Parse("hello").Should().BeNull();
    }

    [Fact]
    public void AuthorizationUrl_CarriesPkceStateAndRedirect()
    {
        var service = CreateService(new Mock<HttpMessageHandler>());
        var url = service.BuildAuthorizationUrl(
            new[] { "https://graph.microsoft.com/User.Read", "offline_access" },
            "http://localhost:53100", "chal", "st8");

        url.Should().StartWith("https://login.microsoftonline.com/test-tenant-id/oauth2/v2.0/authorize?");
        url.Should().Contain("client_id=test-client-id");
        url.Should().Contain("response_type=code");
        url.Should().Contain("redirect_uri=http%3A%2F%2Flocalhost%3A53100");
        url.Should().Contain("code_challenge=chal");
        url.Should().Contain("code_challenge_method=S256");
        url.Should().Contain("state=st8");
        url.Should().Contain("scope=https%3A%2F%2Fgraph.microsoft.com%2FUser.Read%20offline_access");
    }

    [Fact]
    public async Task ExchangeCode_PostsVerifierAndReturnsTokens()
    {
        var handler = new Mock<HttpMessageHandler>();
        string? body = null;
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                req.RequestUri!.ToString().Should().Be("https://login.microsoftonline.com/test-tenant-id/oauth2/v2.0/token");
                body = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"at\",\"refresh_token\":\"rt\",\"expires_in\":3600,\"scope\":\"Mail.ReadWrite User.Read\"}")
                };
            });

        var result = await CreateService(handler).ExchangeAuthorizationCodeAsync(
            "the-code", "http://localhost:53100", "the-verifier", new[] { "User.Read" });

        result.IsAuthenticated.Should().BeTrue();
        result.AccessToken.Should().Be("at");
        result.RefreshToken.Should().Be("rt");
        result.Scopes.Should().Contain("Mail.ReadWrite");
        body.Should().Contain("grant_type=authorization_code");
        body.Should().Contain("code=the-code");
        body.Should().Contain("code_verifier=the-verifier");
        body.Should().Contain("redirect_uri=http%3A%2F%2Flocalhost%3A53100");
        body.Should().Contain("client_id=test-client-id");
        body.Should().NotContain("client_secret");
    }

    [Fact]
    public async Task ExchangeCode_SendsClientSecretOnlyWhenGiven()
    {
        var handler = new Mock<HttpMessageHandler>();
        string? body = null;
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, _) =>
            {
                body = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"at\"}") };
            });

        await CreateService(handler).ExchangeAuthorizationCodeAsync("c", "http://localhost:1", "v", new[] { "User.Read" }, default, "s3cret");

        body.Should().Contain("client_secret=s3cret");
        body.Should().Contain("code_verifier=v");
    }

    [Fact]
    public async Task ExchangeCode_ReturnsErrorFromEntra()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"invalid_grant\",\"error_description\":\"AADSTS54005: code already redeemed\"}")
            });

        var result = await CreateService(handler).ExchangeAuthorizationCodeAsync("c", "http://localhost:1", "v", new[] { "User.Read" });

        result.IsAuthenticated.Should().BeFalse();
        result.Error.Should().Be("invalid_grant");
        result.ErrorDescription.Should().Contain("AADSTS54005");
    }

    private static MsGraphAuthenticationService CreateService(Mock<HttpMessageHandler> handler)
    {
        var configService = new Mock<IConfigurationService>();
        return new MsGraphAuthenticationService(
            new HttpClient(handler.Object),
            configService.Object,
            new Mock<ILogger<MsGraphAuthenticationService>>().Object,
            FakeSecretResolver.BackedBy(configService.Object.GetAsync),
            new MsGraphAuthConfig { ClientId = "test-client-id", TenantId = "test-tenant-id" });
    }
}
