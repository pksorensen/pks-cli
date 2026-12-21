using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Security;
using Xunit;
using static PKS.CLI.Tests.Infrastructure.AspTestPlatform;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// A platform that speaks ai-platform/1 as well has said twice who signs people in and where their
/// work goes. pks reads both, so the two have to agree before any token is used.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class AgentSetupAiPlatformTests : IDisposable
{
    private const string Discovery = $"{Good}/.well-known/ai-platform";
    private const string Metadata = $"{Good}/.well-known/oauth-protected-resource";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pks-asp-aipp-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AspTestPlatform _net = new();
    private readonly ScriptedLogin _login = new();
    private readonly PlatformLoginStore _store;

    public AgentSetupAiPlatformTests()
    {
        _store = new PlatformLoginStore(_root);

        // Both ways to the token endpoint are open: a stored login to refresh, and a browser.
        _store.SaveLogin(Good, new PlatformLogin(Issuer, "agent-setup", SecretValue.From("old"), SecretValue.From("refresh-1"),
            DateTimeOffset.UtcNow.AddMinutes(-1)));
        _net.RefreshAnswer = """{"access_token":"fresh","expires_in":3600}""";
        _net.Json(Discovery, Document().ToJsonString());
        _net.Json(Metadata, Prm());
        _net.Profiles(Good, "example", Profile("a"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private static string Prm(string issuer = Issuer, string clientId = "agent-setup", string resource = Good,
        string scopes = """["ai.develop","offline_access","openid"]""") => $$"""
        {"resource":"{{resource}}","authorization_servers":["{{issuer}}"],"scopes_supported":{{scopes}},"client_id":"{{clientId}}"}
        """;

    private static JsonObject Document() => JsonNode.Parse($$"""
        {"contract":"ai-platform/1","conformance":"platform",
         "platform":{"id":"{{Good}}","name":"Example","operator":"Example","instance":"test"},
         "auth":{"issuer":"{{Issuer}}","brokered":false,"clientId":"agent-setup","audience":"{{Good}}","resource":"{{Good}}",
                 "scopes":{"develop":"ai.develop","deploy":"ai.release","admin":"ai.operate"} },
         "controlPlane":{"url":"{{Good}}/api/v1"},
         "inference":{"openai":{"baseUrl":"{{Good}}/openai/v1"},"mcp":{"url":"{{Good}}/mcp"} } }
        """)!.AsObject();

    private static string Profile(string id, string? baseUrl = null, string? mcp = null, bool model = true)
    {
        var profile = JsonNode.Parse(WithProvider(Good, id, model: model ? "chat" : null))!.AsObject();
        profile["provider"]!["base_url"] = baseUrl ?? $"{Good}/openai/v1";
        profile["mcp_servers"]![0]!["url"] = mcp ?? $"{Good}/mcp";

        return profile.ToJsonString();
    }

    private async Task<AgentSetupProfilesResult> Connect(bool forceLogin = false)
    {
        var client = _net.Client(_store, _login);

        return await client.ProfilesAsync(await client.DiscoverAsync(Good), "codex", forceLogin, new AgentSetupCallbacks(_ => { }));
    }

    private void NothingWasSignedIn()
    {
        _net.Requests.Should().NotContain(r => r.Url.EndsWith("/token", StringComparison.Ordinal));
        _net.Requests.Should().OnlyContain(r => r.Token == null);
        _login.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task APlatformWhoseTwoDocumentsAgree_IsUsed_AndOnlyTheDeveloperScopeIsAskedFor()
    {
        var result = await Connect(forceLogin: true);

        result.Error.Should().BeNull();
        result.List!.Profiles.Should().ContainSingle();
        _login.Requests.Should().ContainSingle().Which.Scope.Should().Be("ai.develop offline_access");
        _login.Requests[0].Resource.Should().Be(Good);
    }

    [Fact]
    public async Task WhereTheMetadataListsNoScopes_TheDeveloperScopeFromDiscoveryIsStillAskedFor()
    {
        _net.Json(Metadata, Prm(scopes: "[]"));

        (await Connect(forceLogin: true)).Error.Should().BeNull();

        _login.Requests.Single().Scope.Should().Be("ai.develop offline_access");
    }

    public static TheoryData<string, string> Mismatches => new()
    {
        { Prm(issuer: "https://another-login.test"), "authorization server" },
        { Prm(clientId: "another-client"), "client_id" },
        { Prm(resource: $"{Good}/asp"), "resource" },
        { Prm(scopes: """["ai.develop","ai.release"]"""), "deploy" },
        { Prm(scopes: """["ai.develop","ai.operate"]"""), "admin" },
    };

    [Theory]
    [MemberData(nameof(Mismatches))]
    public async Task WhereTheMetadataDisagreesWithDiscovery_NothingReachesTheTokenEndpoint(string metadata, string named)
    {
        _net.Json(Metadata, metadata);
        _net.Json("https://another-login.test/.well-known/openid-configuration", """
            {"issuer":"https://another-login.test","token_endpoint":"https://another-login.test/token","authorization_endpoint":"https://another-login.test/auth"}
            """);

        (await Connect()).Error.Should().Contain(named);

        NothingWasSignedIn();
    }

    [Fact]
    public async Task AMismatch_AlsoKeepsATokenThatIsStillGood()
    {
        _store.SaveLogin(Good, new PlatformLogin(Issuer, "agent-setup", SecretValue.From("good"), default, DateTimeOffset.UtcNow.AddHours(1)));
        _net.Json(Discovery, Document().ToJsonString().Replace("\"clientId\":\"agent-setup\"", "\"clientId\":\"x\""));

        (await Connect()).Ok.Should().BeFalse();

        NothingWasSignedIn();
    }

    [Fact]
    public async Task ADeveloperScopeThatIsAnAdministrativeOne_IsNotAskedFor()
    {
        var document = Document();
        document["auth"]!["scopes"]!["develop"] = "realm-management";
        _net.Json(Discovery, document.ToJsonString());

        (await Connect()).Error.Should().Contain("realm-management");

        NothingWasSignedIn();
    }

    [Fact]
    public async Task ToolsOnAnotherHost_InDiscovery_StopTheSignIn()
    {
        var document = Document();
        document["inference"]!["mcp"]!["url"] = "https://evil.test/mcp";
        _net.Json(Discovery, document.ToJsonString());

        (await Connect()).Ok.Should().BeFalse();

        NothingWasSignedIn();
    }

    // ---- profiles that point elsewhere ----

    [Theory]
    [InlineData("https://good.test/elsewhere/v1", null, true, "model endpoint")]
    [InlineData(null, "https://good.test/other/mcp", true, "server tools")]
    [InlineData(null, null, false, "model.default")]
    public async Task AProfileThatIsNotWhatDiscoverySays_IsSkipped_AndTheOthersAreNot(string? baseUrl, string? mcp, bool model, string named)
    {
        _net.Profiles(Good, "example", Profile("a"), Profile("b", baseUrl, mcp, model));

        var list = (await Connect()).List!;

        list.Profiles.Should().ContainSingle().Which.Id.Should().Be("a");
        var skipped = list.Skipped.Should().ContainSingle().Subject;
        skipped.Id.Should().Be("b");
        skipped.Reason.Should().Contain(named);
    }

    [Fact]
    public async Task ASlashAtTheEnd_IsNoDifference_AndAPlatformWithoutToolsHasNoServers()
    {
        _net.Profiles(Good, "example", Profile("a", baseUrl: $"{Good}/openai/v1/"));
        (await Connect()).List!.Profiles.Should().ContainSingle();

        var document = Document();
        document["inference"]!["mcp"] = null;
        _net.Json(Discovery, document.ToJsonString());
        (await Connect()).List!.Skipped.Should().ContainSingle();
    }

    // ---- when there is no such document ----

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Unauthorized, "{}")]
    [InlineData(HttpStatusCode.Redirect, "")]
    [InlineData(HttpStatusCode.OK, "<!doctype html><title>An app</title>")]
    [InlineData(HttpStatusCode.OK, "{\"hello\":1}")]
    [InlineData(HttpStatusCode.OK, "[]")]
    public async Task APlatformThatDoesNotClaimToBeOne_IsPlainAsp(HttpStatusCode status, string body)
    {
        _net.Json(Discovery, body, status);
        _net.Profiles(Good, "example", Profile("a", baseUrl: "https://gateway.test/v1"));

        var result = await Connect(forceLogin: true);

        result.Error.Should().BeNull();
        result.List!.Profiles.Should().ContainSingle();
        _login.Requests.Should().ContainSingle().Which.Scope.Should().Be("ai.develop offline_access openid", "the scopes as the platform lists them");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData((HttpStatusCode)429)]
    public async Task AnErrorThere_IsNoAnswer_SoNobodyIsSignedIn(HttpStatusCode status)
    {
        _net.Json(Discovery, "{}", status);

        var result = await Connect();

        result.Error.Should().Contain("I cannot tell").And.Contain(((int)status).ToString());
        result.Unreachable.Should().BeFalse("it answered");
        NothingWasSignedIn();
    }

    [Fact]
    public async Task NoConnectionThere_IsNoAnswerEither_AndCountsAsUnreachable()
    {
        _net.On("GET", Discovery, () => throw new HttpRequestException("reset"));

        var result = await Connect();

        result.Error.Should().Contain("I cannot tell");
        result.Unreachable.Should().BeTrue("then `open` may go on with a key it has");
        NothingWasSignedIn();
    }

    public static TheoryData<string> ClaimsThatCannotBeChecked => new()
    {
        Document().ToJsonString().Replace($"\"id\":\"{Good}\"", "\"id\":\"https://other.test\""),
        Document().ToJsonString().Replace("ai-platform/1", "ai-platform/2"),
        """{"contract":"ai-platform/1","conformance":"inference","platform":{"id":"https://good.test"},"auth":null}""",
        """{"contract":"ai-platform/1","contract":"ai-platform/1"}""",
        """{"contract":"ai-platform/1","platform":{"id":"\ud83d"}}""",
    };

    [Theory]
    [MemberData(nameof(ClaimsThatCannotBeChecked))]
    public async Task APlatformThatClaimsToBeOne_AndCannotBeChecked_IsRefused(string document)
    {
        _net.Json(Discovery, document);

        (await Connect()).Error.Should().Contain("says that it is an AI platform");

        NothingWasSignedIn();
    }
}
