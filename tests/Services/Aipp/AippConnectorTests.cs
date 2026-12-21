using System.Net;
using FluentAssertions;
using PKS.CLI.Tests.Infrastructure;
using PKS.Commands.Aipp;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Aipp;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Security;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Aipp;

[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class AippConnectorTests : IDisposable
{
    private const string Home = HomeUpstreamFactory.Origin;
    private const string Client = "11111111-1111-1111-1111-111111111111";
    private const string Tenant = "22222222-2222-2222-2222-222222222222";
    private const string Authority = $"https://login.microsoftonline.com/{Tenant}";
    private const string AccessUrl = $"{Home}/api/v1/foundry/gateway/me/access";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pks-aipp-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AspTestPlatform _net = new();
    private readonly ScriptedLogin _login = new() { RefreshToken = "refresh-1" };
    private readonly PlatformLoginStore _store;

    public AippConnectorTests()
    {
        _store = new PlatformLoginStore(_root);
        ServeHome();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private void ServeHome()
    {
        _net.On("GET", $"{Home}/downloads/Install-FoundryCodex.ps1", () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""
                # $clientId = '99999999-9999-9999-9999-999999999999'
                $clientId = '{{Client}}'
                $tenantId = '{{Tenant}}'
                $u = "https://login.microsoftonline.com/$tenantId/oauth2/v2.0/authorize?"
                """.Replace("\n", "\r\n")),
        });
        _net.Json(AccessUrl, $"[{Customer("alpha")},{Customer("beta", initiative: "pilot")},{Customer("gone", state: "Suspended")}]");
        _net.Json($"{Home}/api/v1/foundry/tool-policies", """[{"businessLine":"line","codexDefaultModel":"gpt-b","codexHiddenModels":["gpt-hidden"]}]""");
        _net.Json($"{AccessUrl}/sub-alpha/key", """{"subscriptionId":"sub-alpha","primaryKey":"key-alpha"}""");
    }

    private static string Customer(string id, string initiative = "default", string state = "Active", string gateway = "https://gateway.test/") => $$"""
        {"customerId":"{{id}}","customerDisplayName":"{{id}} A/S","initiativeCode":"{{initiative}}","initiativeName":null,"businessLine":"line",
         "subscriptionId":"sub-{{id}}","state":"{{state}}","gatewayBaseUrl":"{{gateway}}",
         "models":[{"gatewayName":"chat-only","format":"OpenAI","responsesApi":false},{"gatewayName":"gpt-a","format":"OpenAI","responsesApi":true},{"gatewayName":"gpt-b","format":"OpenAI","responsesApi":true},
                   {"gatewayName":"gpt-hidden","format":"OpenAI","responsesApi":true},{"gatewayName":"other","format":"DeepSeek","responsesApi":false}]}
        """;

    private Task<IAippUpstream> Connect(string platform = "home.contextand.com", bool forceLogin = false)
        => new AippConnector(_net.Client(_store, _login), _store, new HomeUpstreamFactory(new HttpClient(_net, disposeHandler: false), _login, _store))
            .ConnectAsync(platform, forceLogin, new AgentSetupCallbacks(_ => { }));

    private static PlatformLogin Kept(DateTimeOffset expires, string client = Client)
        => new(Authority, client, SecretValue.From("kept"), SecretValue.From("refresh-0"), expires);

    private void Refreshes(string token) => _net.On("POST", $"{Authority}/oauth2/v2.0/token",
        () => AspTestPlatform.Json($$"""{"access_token":"{{token}}","refresh_token":"refresh-new","expires_in":3600}"""));

    // ---- Home ----

    [Fact]
    public async Task Home_SignsInAsItsOwnInstallerDoes()
    {
        await Connect();

        var asked = _login.Requests.Should().ContainSingle().Subject;
        asked.ClientId.Should().Be(Client);
        asked.Scope.Should().Be($"api://{Client}/access offline_access");
        asked.Endpoints.AuthorizationEndpoint.Should().Be($"{Authority}/oauth2/v2.0/authorize");
        asked.Endpoints.TokenEndpoint.Should().Be($"{Authority}/oauth2/v2.0/token");
        asked.Resource.Should().BeNull();
        asked.SendScopeWithCode.Should().BeTrue();
        asked.RedirectUris.Should().ContainSingle().Which.Should().MatchRegex(@"^http://localhost:\d+$");
    }

    [Fact]
    public async Task Home_GivesEachCustomerItsOwnGatewayAddressAndModels()
    {
        var projects = (await Connect()).Projects;

        projects.Select(p => p.Id).Should().Equal("alpha", "beta--pilot");
        projects[0].BaseUrl.Should().Be("https://gateway.test/line/openai/v1");
        projects[0].KeyHeader.Should().Be("Ocp-Apim-Subscription-Key");
        projects[0].Models.Should().Equal("chat-only", "gpt-a", "gpt-b", "gpt-hidden");
        projects[0].DefaultModel.Should().Be("gpt-b");
    }

    [Fact]
    public async Task Home_WithoutADefault_PicksAModelThatCodexMayUse()
    {
        _net.Json($"{Home}/api/v1/foundry/tool-policies", """[{"businessLine":"line","codexHiddenModels":["gpt-a"]}]""");

        (await Connect()).Projects[0].DefaultModel.Should().Be("gpt-b");
    }

    [Fact]
    public async Task Home_UsesTheSignInFromLastTime()
    {
        _store.SaveLogin(Home, Kept(DateTimeOffset.UtcNow.AddHours(1)));

        await Connect();

        _login.Requests.Should().BeEmpty();
        _net.TokensSentTo(AccessUrl).Should().OnlyContain(t => t == "kept");
    }

    [Fact]
    public async Task Home_RenewsAnOldSignInWithoutABrowser_AndKeepsTheNewRefreshToken()
    {
        _store.SaveLogin(Home, Kept(DateTimeOffset.UtcNow.AddMinutes(-5)));
        Refreshes("renewed");

        await Connect();

        _login.Requests.Should().BeEmpty();
        _net.TokensSentTo(AccessUrl).Should().OnlyContain(t => t == "renewed");
        _store.LoadLogin(Home)!.RefreshToken.Should().Be(SecretValue.From("refresh-new"));
    }

    [Theory]
    [InlineData(true, Client)]
    [InlineData(false, "33333333-3333-3333-3333-333333333333")]
    public async Task Home_SignsInAgain_WhenAskedToOrWhenTheSignInWasForAnotherApplication(bool force, string client)
    {
        _store.SaveLogin(Home, Kept(DateTimeOffset.UtcNow.AddHours(1), client));

        await Connect(forceLogin: force);

        _login.Requests.Should().ContainSingle();
        _net.TokensSentTo(AccessUrl).Should().OnlyContain(t => t == "token-1");
    }

    [Fact]
    public async Task Home_RenewsWhenAKeyIsAskedForWithATokenThatRanOut()
    {
        var upstream = await Connect();
        Refreshes("renewed");
        _net.On("GET", $"{AccessUrl}/sub-alpha/key", () => _net.TokensSentTo(AccessUrl).Last() == "renewed"
            ? AspTestPlatform.Json("""{"primaryKey":"key-later"}""")
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));

        (await upstream.KeyAsync(upstream.Projects[0])).Should().Be(SecretValue.From("key-later"));

        _login.Requests.Should().ContainSingle("nobody is at the browser while an app waits");
    }

    [Fact]
    public async Task Home_DoesNotShowWhatAnErrorBodySays()
    {
        _net.Json(AccessUrl, "secret detail", HttpStatusCode.InternalServerError);

        var act = () => Connect();

        (await act.Should().ThrowAsync<AippException>()).Which.Message.Should().Contain("500").And.NotContain("secret detail");
    }

    [Fact]
    public async Task Home_LeavesOutAGatewayWithoutTls()
    {
        _net.Json(AccessUrl, $"[{Customer("alpha", gateway: "http://gateway.test")}]");

        (await Connect()).Projects.Should().BeEmpty();
    }

    // ---- other platforms ----

    [Fact]
    public async Task AnotherHostWithACopyOfTheScript_IsNotSignedInTo()
    {
        _net.On("GET", "https://evil.test/downloads/Install-FoundryCodex.ps1", _net.Routes[$"GET {Home}/downloads/Install-FoundryCodex.ps1"]);

        await FluentActions.Awaiting(() => Connect("evil.test")).Should().ThrowAsync<AippException>();

        _login.Requests.Should().BeEmpty();
        _net.Requests.Should().NotContain(r => r.Url.Contains("Install-FoundryCodex"));
    }

    [Fact]
    public async Task APlatformWithAgentSetup_NeedsNoAdapter_AndANewKeyIsMadeWhenTheKeptOneIsRefused()
    {
        _net.Serve(AspTestPlatform.Good);
        _net.Profiles(AspTestPlatform.Good, "example",
            AspTestPlatform.WithProvider(AspTestPlatform.Good, "p1", header: "x-key"), AspTestPlatform.Context(AspTestPlatform.Good, "docs-only"));
        _net.Mints(AspTestPlatform.Good, "p1", TimeSpan.FromHours(1));

        var upstream = await Connect(AspTestPlatform.Good);
        var project = upstream.Projects.Should().ContainSingle().Subject;

        project.BaseUrl.Should().Be($"{AspTestPlatform.Good}/openai/v1");
        project.KeyHeader.Should().Be("x-key");
        project.DefaultModel.Should().Be("model-a");
        (await upstream.KeyAsync(project)).Should().Be(SecretValue.From("key-1"));
        (await upstream.KeyAsync(project)).Should().Be(SecretValue.From("key-2"));
    }

    // ---- who pays ----

    private sealed record Upstream(string Origin, IReadOnlyList<AippProject> Projects) : IAippUpstream
    {
        public Task<SecretValue> KeyAsync(AippProject project, CancellationToken ct = default) => Task.FromResult(SecretValue.From("k"));
    }

    private static AippProject Project(string id) => new(id, id, null, "https://gateway.test/openai/v1", null, ["m"], "m");

    [Fact]
    public void SeveralCustomers_AreNeverChosenBetweenSilently()
    {
        var console = new TestConsole();
        console.Profile.Width = 200;
        var command = new AippCommand(null!, console);
        var upstream = new Upstream(Home, [Project("alpha"), Project("beta")]);

        command.Choose(upstream, null).Should().BeNull();
        console.Output.Should().Contain("--use").And.Contain("alpha, beta");
        command.Choose(upstream, "gamma").Should().BeNull();
        command.Choose(upstream, "BETA")!.Id.Should().Be("beta");
        command.Choose(upstream with { Projects = [Project("only")] }, null)!.Id.Should().Be("only");
    }

    [Fact]
    public void AGatewayOnAnotherAddress_IsAcceptedForHomeOrByNameOnly()
    {
        var command = new AippCommand(null!, new TestConsole());

        command.ConfirmGateway(new Upstream(Home, []), Project("a"), null).Should().BeTrue();
        command.ConfirmGateway(new Upstream("https://gateway.test", []), Project("a"), null).Should().BeTrue();
        command.ConfirmGateway(new Upstream("https://other.test", []), Project("a"), null).Should().BeFalse();
        command.ConfirmGateway(new Upstream("https://other.test", []), Project("a"), "https://gateway.test").Should().BeTrue();
    }
}
