using PKS.CLI.Tests.Security;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using Xunit;

namespace PKS.CLI.Tests.Services.MsGraph;

// MsGraphProfile is process-wide, so these run alone: a selected profile must not leak
// into another class's test that expects the default keys.
[CollectionDefinition(Name, DisableParallelization = true)]
public class MsGraphProfileCollection { public const string Name = "MsGraphProfile (process-wide)"; }

[Collection(MsGraphProfileCollection.Name)]
public class MsGraphProfileTests : IDisposable
{
    private readonly string? _envBefore = Environment.GetEnvironmentVariable(MsGraphProfile.EnvironmentVariable);
    private readonly string? _secretEnvBefore = Environment.GetEnvironmentVariable("PKS_MSGRAPH_CLIENT_SECRET");

    public MsGraphProfileTests()
    {
        MsGraphProfile.Reset();
        Environment.SetEnvironmentVariable(MsGraphProfile.EnvironmentVariable, null);
        Environment.SetEnvironmentVariable("PKS_MSGRAPH_CLIENT_SECRET", null);
    }

    public void Dispose()
    {
        MsGraphProfile.Reset();
        Environment.SetEnvironmentVariable(MsGraphProfile.EnvironmentVariable, _envBefore);
        Environment.SetEnvironmentVariable("PKS_MSGRAPH_CLIENT_SECRET", _secretEnvBefore);
    }

    [Fact]
    public void NoProfile_UsesTheOriginalKeys()
    {
        MsGraphProfile.Current.Should().BeNull();
        MsGraphProfile.TokenKey(null).Should().Be("msgraph.auth.token");
        MsGraphProfile.ConfigKey(null).Should().Be("msgraph.auth.config");
    }

    [Fact]
    public void Profile_GetsItsOwnKeys_AndTheSecretKeysAreClassifiedAsSecrets()
    {
        MsGraphProfile.Select("kjeldager");
        MsGraphProfile.Current.Should().Be("kjeldager");
        MsGraphProfile.TokenKey("kjeldager").Should().Be("msgraph.kjeldager.auth.token");
        MsGraphProfile.ConfigKey("kjeldager").Should().Be("msgraph.kjeldager.auth.config");

        PKS.Infrastructure.Services.Security.SecretKeys.IsSecret(MsGraphProfile.TokenKey("ctx")).Should().BeTrue();
        PKS.Infrastructure.Services.Security.SecretKeys.IsSecret(MsGraphProfile.ClientSecretKey("ctx")).Should().BeTrue();
        PKS.Infrastructure.Services.Security.SecretKeys.IsSecret(MsGraphProfile.ConfigKey("ctx")).Should().BeFalse();
    }

    [Fact]
    public void Environment_ChoosesTheProfile_AndTheFlagWins()
    {
        Environment.SetEnvironmentVariable(MsGraphProfile.EnvironmentVariable, "ctx");
        MsGraphProfile.Current.Should().Be("ctx");
        MsGraphProfile.Select("kjeldager");
        MsGraphProfile.Current.Should().Be("kjeldager");
        MsGraphProfile.Select("default");
        MsGraphProfile.Current.Should().BeNull();
    }

    [Fact]
    public void Select_RejectsANameThatIsNotAKeySegment()
    {
        var act = () => MsGraphProfile.Select("../etc");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Refresh_UsesTheProfilesStoredSecret_AndItsOwnToken()
    {
        // The failure this exists for: a profile signed in as a confidential client, and an
        // hour later the refresh went out without client_secret (AADSTS7000218).
        MsGraphProfile.Select("ctx");
        var store = new Dictionary<string, string>
        {
            ["msgraph.ctx.auth.config"] = """{"client_id":"ctx-client","tenant_id":"ctx-tenant"}""",
            ["msgraph.ctx.auth.token"] = JsonSerializer.Serialize(new { access_token = "old", refresh_token = "ctx-refresh", scopes = new[] { "Mail.Read" }, expires_at = DateTime.UtcNow.AddMinutes(-5), is_valid = true }),
            ["msgraph.ctx.auth.client_secret"] = "ctx-secret",
            ["msgraph.auth.token"] = JsonSerializer.Serialize(new { access_token = "default-token", refresh_token = "default-refresh", expires_at = DateTime.UtcNow.AddMinutes(-5), is_valid = true }),
        };
        var config = new Mock<IConfigurationService>();
        config.Setup(c => c.GetAsync(It.IsAny<string>())).ReturnsAsync((string k) => store.GetValueOrDefault(k));
        config.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback((string k, string v, bool _, bool _) => store[k] = v).Returns(Task.CompletedTask);

        string? body = null;
        Uri? uri = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage req, CancellationToken _) =>
            {
                uri = req.RequestUri;
                body = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"new","refresh_token":"r2","expires_in":3600,"scope":"Mail.Read"}""")
                };
            });

        var service = new MsGraphAuthenticationService(
            new HttpClient(handler.Object), config.Object, Mock.Of<ILogger<MsGraphAuthenticationService>>(),
            FakeSecretResolver.BackedBy(config.Object.GetAsync));

        var token = await service.GetValidAccessTokenAsync();

        token.Should().Be("new");
        uri!.ToString().Should().Contain("/ctx-tenant/");
        body.Should().Contain("client_id=ctx-client").And.Contain("refresh_token=ctx-refresh").And.Contain("client_secret=ctx-secret");
        store["msgraph.auth.token"].Should().Contain("default-token", "the default sign-in is not touched by another profile");
    }

    [Fact]
    public async Task StoreClientSecret_Null_ForgetsAnEarlierSecret()
    {
        MsGraphProfile.Select("kjeldager");
        var config = new Mock<IConfigurationService>();
        var service = new MsGraphAuthenticationService(
            new HttpClient(Mock.Of<HttpMessageHandler>()), config.Object, Mock.Of<ILogger<MsGraphAuthenticationService>>(),
            FakeSecretResolver.BackedBy(config.Object.GetAsync));

        await service.StoreClientSecretAsync(null);

        config.Verify(c => c.DeleteAsync("msgraph.kjeldager.auth.client_secret"), Times.Once);
    }
}
