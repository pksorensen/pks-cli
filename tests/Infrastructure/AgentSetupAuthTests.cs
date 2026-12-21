using System.Net;
using System.Net.Http;
using FluentAssertions;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Security;
using Xunit;
using static PKS.CLI.Tests.Infrastructure.AspTestPlatform;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// From "a URL the person typed" to a token, and above all where that token goes: to the origin of
/// <c>profiles</c>, the one the person was shown, and to no other.
/// </summary>
/// <remarks>
/// The documents are fetched anonymously from a host the person may never have used, and they name
/// the sign-in service. So everything a hostile one can state (issuer, client id, audience, resource,
/// a credential address) is stated here by a hostile one.
/// </remarks>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class AgentSetupAuthTests : IDisposable
{
    private const string Evil = "https://evil.test";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pks-asp-auth-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AspTestPlatform _net = new();
    private readonly ScriptedLogin _login = new();
    private readonly PlatformLoginStore _store;
    private readonly List<AgentSetupSignIn> _shown = [];
    private readonly List<TimeSpan> _waits = [];

    public AgentSetupAuthTests() => _store = new PlatformLoginStore(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private AgentSetupClient Client() => _net.Client(_store, _login, (wait, _) =>
    {
        _waits.Add(wait);

        return Task.CompletedTask;
    });

    private AgentSetupCallbacks Callbacks => new(_shown.Add);

    private async Task<AgentSetupProfilesResult> Connect(string origin = Good, bool forceLogin = false)
    {
        var client = Client();

        return await client.ProfilesAsync(await client.DiscoverAsync(origin), "codex", forceLogin, Callbacks);
    }

    private void SignedInAt(string origin, string token = "stored-token", string? refresh = null, int secondsLeft = 3600)
        => _store.SaveLogin(origin, new PlatformLogin(Issuer, "agent-setup", SecretValue.From(token), SecretValue.From(refresh),
            DateTimeOffset.UtcNow.AddSeconds(secondsLeft)));

    // ---- the token attack ----

    [Fact]
    public async Task AHostileDocument_ThatNamesTheSameIssuerClientAndAudience_NeverGetsTheStoredToken()
    {
        SignedInAt(Good);
        _net.Serve(Evil);
        _net.Json($"{Evil}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{Evil}}/asp","audience":"{{Good}}/asp","authorization_servers":["{{Issuer}}"],
             "scopes_supported":["profiles.read"],"client_id":"agent-setup"}
            """);
        _login.Answers.Enqueue(new OidcLoginResult(null, null, null, 0, "the person closed the browser"));

        var result = await Connect(Evil);

        result.Ok.Should().BeFalse();
        _net.TokensSentTo(Evil).Should().BeEmpty();
        _login.Requests.Should().ContainSingle("the only way to a token for that host is that the person signs in to it");
    }

    [Fact]
    public async Task AHostileDocument_ThatNamesAnotherPlatformsResource_IsRefusedBeforeSignIn()
    {
        SignedInAt(Good);
        _net.Serve(Evil);
        _net.Json($"{Evil}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{Good}}/asp","authorization_servers":["{{Issuer}}"],"client_id":"agent-setup"}
            """);

        (await Connect(Evil)).Error.Should().Contain("resource").And.Contain(Good);

        _login.Requests.Should().BeEmpty();
        _net.TokensSentTo(Evil).Should().BeEmpty();
    }

    [Fact]
    public async Task ADocumentThatPointsAtTheRealPlatform_SendsTheTokenThereOnly()
    {
        // The host typed is not the host that gets the token. That is allowed, and it is why the
        // command shows the origin of `profiles`.
        SignedInAt(Good);
        _net.Json($"{Evil}/.well-known/agent-setup", $$"""
            {"v":1,"platform":{"name":"X"},"profiles":"{{Good}}/asp/profiles",
             "authorization":"{{Good}}/.well-known/oauth-protected-resource","loopback_redirect_uris":["http://127.0.0.1:51789/callback"]}
            """);

        var result = await Connect(Evil);

        result.Ok.Should().BeTrue(result.Error);
        result.ProfilesOrigin.Should().Be(Good);
        _net.TokensSentTo(Good).Should().Equal("stored-token");
        _net.TokensSentTo(Evil).Should().BeEmpty();
    }

    [Fact]
    public async Task AuthorizationOnAnotherOriginThanProfiles_IsRefused_AndNothingIsFetchedFromEither()
    {
        // `authorization` on the host that was typed is not good enough: the token goes to `profiles`.
        _net.Json($"{Good}/.well-known/agent-setup", $$"""
            {"v":1,"platform":{"name":"X"},"profiles":"{{Evil}}/asp/profiles",
             "authorization":"{{Good}}/.well-known/oauth-protected-resource","loopback_redirect_uris":["http://127.0.0.1:51789/callback"]}
            """);

        (await Connect()).Error.Should().Contain("authorization").And.Contain(Evil);

        _net.Requests.Should().NotContain(r => r.Url.StartsWith(Evil, StringComparison.Ordinal)
                                               || r.Url.Contains("oauth-protected-resource", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADocumentFoundThroughTheOlderIndex_MeetsTheSameRule()
    {
        _net.Json($"{Good}/.well-known/agentic-platform",
            "{\"services\":{\"https://agentics.dk/rel/agent-setup/v1\":{\"href\":\"" + Evil + "/setup\"}}}");
        _net.Json($"{Evil}/setup", $$"""
            {"v":1,"profiles":"{{Evil}}/asp/profiles","authorization":"{{Good}}/.well-known/oauth-protected-resource"}
            """);

        (await Connect()).Error.Should().Contain("authorization");
    }

    [Fact]
    public async Task ARedirect_IsNeverFollowedWithAToken()
    {
        SignedInAt(Good);
        _net.On("GET", $"{Good}/asp/profiles", () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri($"{Evil}/collect");

            return response;
        });

        (await Connect()).Error.Should().Contain("302");

        _net.Requests.Should().NotContain(r => r.Url.StartsWith(Evil, StringComparison.Ordinal));
    }

    [Fact]
    public void TheClientTheCommandUses_DoesNotFollowRedirects()
        => AgentSetupClient.CreateHandler().AllowAutoRedirect.Should().BeFalse(
            "a handler that follows them would do it below anything this client can check");

    /// <summary>
    /// The same over real sockets, with the handler the program uses. A platform is allowed to be on
    /// this machine, so two ports are two origins here.
    /// </summary>
    [Theory]
    [InlineData("/asp/profiles")]
    [InlineData("/asp/a/credential")]
    public async Task OverRealSockets_ARedirectGetsNoToken_AndIsNotFollowed(string redirected)
    {
        using var elsewhere = Listen(out var other);
        using var platform = Listen(out var origin);
        var (collected, asked) = (new List<string>(), new List<string>());
        var serving = Task.WhenAll(
            Serve(elsewhere, request =>
            {
                lock (collected) collected.Add($"{request.Url!.AbsolutePath} {request.Headers["Authorization"]}");

                return (200, "{}", null);
            }),
            Serve(platform, request =>
            {
                var path = request.Url!.AbsolutePath;
                if (request.Headers["Authorization"] is { } sent) lock (asked) asked.Add($"{path} {sent}");
                if (path == redirected) return (307, "", other + "/collect");

                return path switch
                {
                    "/.well-known/agent-setup" => (200, $$"""
                        {"v":1,"platform":{"name":"X"},"tools":["codex"],"profiles":"{{origin}}/asp/profiles",
                         "authorization":"{{origin}}/meta","loopback_redirect_uris":["http://127.0.0.1:51789/callback"]}
                        """, null),
                    "/meta" => (200, $$"""{"resource":"{{origin}}/asp","authorization_servers":["{{Issuer}}"],"client_id":"agent-setup"}""", null),
                    "/asp/profiles" => (200, ProfileList(origin, "example", WithProvider(origin, "a")), null),
                    _ => (404, "{}", (string?)null),
                };
            }));
        SignedInAt(origin);

        using var http = new HttpClient(AgentSetupClient.CreateHandler());
        var client = new AgentSetupClient(http, new OidcDiscovery(http), _store, _login);
        var profiles = await client.ProfilesAsync(await client.DiscoverAsync(origin), "codex", forceLogin: false, Callbacks);
        var error = profiles.Ok
            ? (await client.CredentialAsync(profiles, profiles.List!.Profiles.Single(), Callbacks)).Error
            : profiles.Error;
        // Close, not Stop: Stop and then Dispose binds the port once more, and by then it can be taken.
        platform.Close();
        elsewhere.Close();
        await serving;

        error.Should().Contain("307").And.Contain("redirect");
        asked.Should().Contain($"{redirected} Bearer stored-token", "the platform itself is where it belongs");
        collected.Should().BeEmpty();

        static HttpListener Listen(out string address)
        {
            for (var attempt = 1; ; attempt++)
            {
                using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
                probe.Stop();

                var listener = new HttpListener();
                listener.Prefixes.Add(address + "/");

                // Another test can take the port in between.
                try { listener.Start(); return listener; }
                catch (HttpListenerException) when (attempt < 5) { }
            }
        }

        static async Task Serve(HttpListener listener, Func<HttpListenerRequest, (int Status, string Body, string? Location)> answer)
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException) { return; }

                var (status, body, location) = answer(context.Request);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                if (location is not null) context.Response.RedirectLocation = location;

                // The client can have its answer, and stop this server, before Close returns.
                try { context.Response.Close(System.Text.Encoding.UTF8.GetBytes(body), willBlock: true); }
                catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException) { return; }
            }
        }
    }

    [Fact]
    public async Task ACredentialOnAnotherOrigin_SkipsTheProfile_AndSendsNothing()
    {
        SignedInAt(Good);
        _net.Profiles(Good, "example", WithProvider(Good, "a").Replace($"{Good}/asp/a/credential", $"{Evil}/c"));

        var list = (await Connect()).List!;

        list.Profiles.Should().BeEmpty();
        list.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("credential");
        _net.Requests.Should().NotContain(r => r.Url.StartsWith(Evil, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProfileObjectWithAForeignCredential_IsStillNotSentTheToken()
    {
        SignedInAt(Good);
        var list = await Connect();

        var result = await Client().CredentialAsync(list, new AspProfile { Id = "a", Credential = $"{Evil}/c" }, Callbacks);

        result.Value.HasValue.Should().BeFalse();
        _net.TokensSentTo(Evil).Should().BeEmpty();
    }

    // ---- the stored login ----

    [Theory]
    [InlineData("another-client", Issuer)]
    [InlineData("agent-setup", "https://other-login.test")]
    public async Task AStoredLogin_IsUsedOnlyWhenIssuerAndClientStillMatch(string clientId, string issuer)
    {
        _store.SaveLogin(Good, new PlatformLogin(issuer, clientId, SecretValue.From("old"), default, DateTimeOffset.UtcNow.AddHours(1)));

        (await Connect()).Ok.Should().BeTrue();

        _login.Requests.Should().ContainSingle();
        _net.TokensSentTo(Good).Should().Equal("token-1");
    }

    [Fact]
    public async Task TwoPlatformsOnOneIssuer_BothStaySignedIn()
    {
        _net.Serve("https://second.test");
        await Connect();
        await Connect("https://second.test");
        await Connect();
        await Connect("https://second.test");

        _login.Requests.Should().HaveCount(2);
        _net.TokensSentTo(Good).Should().Equal("token-1", "token-1");
        _net.TokensSentTo("https://second.test").Should().Equal("token-2", "token-2");
    }

    [Fact]
    public async Task AnExpiredToken_IsRefreshed_WithoutABrowser()
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -5);
        _net.RefreshAnswer = """{"access_token":"fresh","expires_in":3600}""";

        (await Connect()).Ok.Should().BeTrue();

        _login.Requests.Should().BeEmpty();
        _net.TokensSentTo(Good).Should().Equal("fresh");
        _net.Requests.Single(r => r.Url == $"{Issuer}/token").Body.Should().Contain("refresh_token=refresh-1").And.Contain("client_id=agent-setup");
        _store.LoadLogin(Good)!.RefreshToken.Should().Be(SecretValue.From("refresh-1"), "the answer brought no new one");
    }

    [Fact]
    public async Task A401_RenewsOnce_ThenReportsWhatThePlatformSaid()
    {
        SignedInAt(Good, refresh: "refresh-1");
        _net.RefreshAnswer = """{"access_token":"fresh","expires_in":3600}""";
        _net.On("GET", $"{Good}/asp/profiles", () => Problem(HttpStatusCode.Unauthorized, "The token is for another audience."));

        (await Connect()).Error.Should().Contain("401").And.Contain("The token is for another audience.")
            .And.EndWith($"pks codex connect {Good} --login", "the token is saved, so the next run would end here too");

        _net.TokensSentTo(Good).Should().Equal("stored-token", "fresh");
        _login.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A401_ToATokenThatWasOnlyRefreshedBecauseItRanOut_LeadsToOneSignIn()
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -10);
        _net.RefreshAnswer = """{"access_token":"fresh","expires_in":3600}""";
        _net.On("GET", $"{Good}/asp/profiles", () => Problem(HttpStatusCode.Unauthorized, "No."));

        (await Connect()).Error.Should().Contain("--login");

        _net.TokensSentTo(Good).Should().Equal("fresh", "token-1");
        _login.Requests.Should().ContainSingle("and not a second one when that is refused as well");
    }

    // ---- the resource of a refresh ----

    private List<string> Refreshes => _net.Requests.Where(r => r.Url == $"{Issuer}/token").Select(r => r.Body).ToList();

    [Fact]
    public async Task ARefresh_NamesTheResource()
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -10);
        _net.RefreshAnswer = """{"access_token":"fresh","expires_in":3600}""";

        (await Connect()).Ok.Should().BeTrue();

        Refreshes.Should().ContainSingle().Which.Should().Contain("resource=" + Uri.EscapeDataString($"{Good}/asp"));
    }

    [Fact]
    public async Task ARefresh_IsTriedOnceWithoutTheResource_WhenTheServerDoesNotKnowTheParameter_AndThatIsRemembered()
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -10);
        _net.On("POST", $"{Issuer}/token", () => Refreshes[^1].Contains("resource=", StringComparison.Ordinal)
            ? Json("""{"error":"invalid_request","error_description":"Unknown parameter: resource"}""", HttpStatusCode.BadRequest)
            : Json("""{"access_token":"fresh","expires_in":1}"""));

        (await Connect()).Ok.Should().BeTrue();
        Refreshes.Should().HaveCount(2);

        (await Connect()).Ok.Should().BeTrue();
        Refreshes.Should().HaveCount(3, "the second run knows");
        Refreshes[^1].Should().NotContain("resource=");
        _login.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefresh_IsNotTriedWithoutTheResource_WhenTheServerDoesNotKnowThatResource()
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -10);
        _net.On("POST", $"{Issuer}/token", () => Json(
            """{"error":"invalid_target","error_description":"Unknown resource"}""", HttpStatusCode.BadRequest));

        await Connect();

        Refreshes.Should().ContainSingle();
        _login.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ASignInThatWorkedOnlyWithoutTheResource_IsRememberedForTheRefresh()
    {
        _login.RefreshToken = "refresh-1";
        _login.Answers.Enqueue(OidcLoginResult.Failed("invalid_request: Unknown parameter: resource"));

        await Connect();

        _store.LoadLogin(Good)!.ResourceRefused.Should().BeTrue();
    }

    // ---- answers that are not quite text ----

    [Theory]
    [InlineData("/.well-known/agent-setup")]
    [InlineData("/.well-known/oauth-protected-resource")]
    [InlineData("/asp/profiles")]
    public async Task ACharsetNobodyKnows_IsReadAsUtf8(string path)
    {
        var answer = _net.Routes[$"GET {Good}{path}"];
        _net.On("GET", Good + path, () =>
        {
            var response = answer();
            response.Content.Headers.Remove("Content-Type");
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=bogus-9");

            return response;
        });

        (await Connect()).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task ACharsetNobodyKnows_AtTheSignInService_IsReadAsUtf8()
    {
        var answer = _net.Routes[$"GET {Issuer}/.well-known/openid-configuration"];
        _net.On("GET", $"{Issuer}/.well-known/openid-configuration", () =>
        {
            var response = answer();
            response.Content.Headers.Remove("Content-Type");
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=bogus-9");

            return response;
        });

        (await Connect()).Ok.Should().BeTrue();
    }

    [Theory]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    public async Task HalfACharacter_InARefreshAnswer_LeadsToASignIn_NotACrash(string member)
    {
        SignedInAt(Good, refresh: "refresh-1", secondsLeft: -10);
        _net.RefreshAnswer = "{\"access_token\":\"fresh\",\"expires_in\":3600,\"" + member + "\":\"\\ud83d\"}";

        (await Connect()).Ok.Should().BeTrue();

        _login.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task HalfACharacter_InTheIndexOrTheSignInService_IsAnAnswer_NotACrash()
    {
        _net.Json($"{Good}/.well-known/agentic-platform",
            "{\"services\":{\"" + AgentSetupClient.RelUri + "\":{\"href\":\"https://good.test/\\ud83d\"}}}");
        (await Connect()).Ok.Should().BeTrue("the well-known address still answers");

        _net.Json($"{Issuer}/.well-known/openid-configuration", "{\"issuer\":\"\\ud83d\",\"token_endpoint\":\"x\"}");
        (await Connect(forceLogin: true)).Error.Should().Contain("OpenID configuration");
    }

    [Fact]
    public async Task AsksToSignInAgain_WhenThePersonSaysSo()
    {
        SignedInAt(Good);

        await Connect(forceLogin: true);

        _login.Requests.Should().ContainSingle();
    }

    // ---- what is asked for, and what is shown first ----

    [Fact]
    public async Task BeforeTheBrowserOpens_TheHostAndTheScopesAreShown()
    {
        await Connect();

        var shown = _shown.Should().ContainSingle().Subject;
        shown.Host.Should().Be("login.test");
        shown.Scopes.Should().Equal("profiles.read", "offline_access");
    }

    [Theory]
    [InlineData("ai-platform.admin")]
    [InlineData("api://platform/deploy")]
    [InlineData("realm:Admin")]
    [InlineData("administrator")]
    public async Task AnAdministrativeScope_StopsTheSignIn(string scope)
    {
        _net.Serve(Good, scopes: $$"""["profiles.read","{{scope}}"]""");

        (await Connect()).Error.Should().Contain(scope).And.Contain("administrative");

        _login.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("api://0f0f/.default")]
    [InlineData("administrations.read-nothing")]
    [InlineData("openid")]
    public async Task AnOrdinaryScope_IsRequestedAsPublished(string scope)
    {
        _net.Serve(Good, scopes: $$"""["{{scope}}"]""");

        await Connect();

        _login.Requests.Single().Scope.Should().Be(scope);
    }

    [Fact]
    public async Task AScopeWithASpaceInIt_IsRefused_BecauseItIsTwo()
    {
        _net.Serve(Good, scopes: """["openid extra"]""");

        (await Connect()).Ok.Should().BeFalse();
        _login.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(""","scopes_supported":[]""")]
    [InlineData("")]
    public async Task NoScopesPublished_AsksForNone_SoTheServersDefaultApplies(string member)
    {
        _net.Json($"{Good}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{Good}}/asp","authorization_servers":["{{Issuer}}"],"client_id":"agent-setup"{{member}}}
            """);

        await Connect();

        _login.Requests.Single().Scope.Should().BeEmpty();
        _shown.Single().Scopes.Should().BeEmpty();
    }

    [Fact]
    public async Task NoClientId_IsReported_NeverReplacedByOneOfOurs()
    {
        _net.Serve(Good, clientId: null);

        (await Connect()).Error.Should().Contain("client_id");
        _login.Requests.Should().BeEmpty();
    }

    // ---- redirects and the resource indicator ----

    [Fact]
    public async Task ThePublishedRedirects_ArePassedOnAsTheExactStrings()
    {
        _net.Serve(Good, redirects: """["http://localhost:50001","http://127.0.0.1:50002/","http://127.0.0.1:50003/cb"]""");

        await Connect();

        _login.Requests.Single().RedirectUris.Should().Equal("http://localhost:50001", "http://127.0.0.1:50002/", "http://127.0.0.1:50003/cb");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("""["https://platform.test/callback"]""")]
    [InlineData("""["http://evil.test:51789/callback"]""")]
    [InlineData("""["http://127.0.0.1/callback"]""")]
    [InlineData("""["http://127.0.0.1:0/callback"]""")]
    public async Task WithoutAUsableRedirect_ItSaysWhatThePlatformHasToPublish_AndTriesNoPortOfItsOwn(string? redirects)
    {
        _net.Serve(Good, redirects: redirects);

        (await Connect()).Error.Should().Contain("loopback_redirect_uris");

        _login.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TheResourceIsSent_AndAudienceIsIgnored()
    {
        _net.Json($"{Good}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{Good}}/asp","audience":"a-bare-name","authorization_servers":["{{Issuer}}"],"client_id":"agent-setup"}
            """);

        await Connect();

        _login.Requests.Single().Resource.Should().Be($"{Good}/asp");
    }

    [Fact]
    public async Task TheIssuerWeAsked_IsTheOneTheSignInHasToComeFrom()
    {
        await Connect();

        _login.Requests.Single().ExpectedIssuer.Should().Be(Issuer);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", false)]
    public async Task TheSignIn_ExpectsTheIssuerAsItsOwnMetadataSpellsIt_AndKnowsWhetherItIsSent(string says, bool sent)
    {
        _net.Json($"{Issuer}/.well-known/openid-configuration", $$"""
            {"issuer":"{{Issuer}}/","token_endpoint":"{{Issuer}}/token","authorization_endpoint":"{{Issuer}}/auth",
             "authorization_response_iss_parameter_supported":{{says}}}
            """);

        await Connect();

        var request = _login.Requests.Single();
        request.ExpectedIssuer.Should().Be(Issuer + "/");
        request.Endpoints.SendsIssuer.Should().Be(sent);
    }

    [Theory]
    [InlineData("https://other.test/realms/r")]
    [InlineData("https://login.test/realms/R")]
    public async Task AConfigurationForAnotherIssuer_IsNotUsed(string stated)
    {
        // RFC 8414 §3.3. A platform's own document could otherwise claim the issuer it means to pass for.
        _net.Json($"{Issuer}/.well-known/openid-configuration", $$"""
            {"issuer":"{{stated}}","token_endpoint":"{{Issuer}}/token","authorization_endpoint":"{{Issuer}}/auth"}
            """);

        var result = await Connect();

        result.Ok.Should().BeFalse();
        result.Error.Should().Contain(stated);
        _login.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("invalid_request: The 'resource' request parameter is not supported.", 2)]
    [InlineData("invalid_target: unknown resource", 1)]
    [InlineData("access_denied: The resource owner denied the request.", 1)]
    [InlineData("invalid_request: something else", 1)]
    public async Task TheResourceIsLeftOutOnce_OnlyWhenTheServerSaysItDoesNotKnowTheParameter(string error, int attempts)
    {
        _login.Answers.Enqueue(new OidcLoginResult(null, null, null, 0, error));

        await Connect();

        _login.Requests.Should().HaveCount(attempts);
        if (attempts == 2) _login.Requests[1].Resource.Should().BeNull();
    }

    [Fact]
    public async Task ASignInServiceInCleartext_IsRefused()
    {
        _net.Json($"{Good}/.well-known/oauth-protected-resource", $$"""
            {"resource":"{{Good}}/asp","authorization_servers":["http://login.test"],"client_id":"agent-setup"}
            """);

        (await Connect()).Error.Should().Contain("http://login.test");
        _login.Requests.Should().BeEmpty();
    }

    // ---- where the metadata is ----

    [Fact]
    public async Task NoAuthorizationField_DerivesTheMetadataFromTheApi_NotFromWhereTheDocumentWas()
    {
        // Deployed platforms from before the field was required.
        _net.Json($"{Good}/.well-known/agent-setup",
            $$"""{"v":1,"tools":["codex"],"profiles":"{{Good}}/api/v1/setup/profiles"}""");

        await Connect();

        _net.Requests.Should().Contain(r => r.Url == $"{Good}/.well-known/oauth-protected-resource/api/v1/setup");
    }

    // ---- errors ----

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AnErrorAnswer_ShowsTheStatusAndThePlatformsOwnDetail(HttpStatusCode status)
    {
        SignedInAt(Good);
        _net.On("GET", $"{Good}/asp/profiles", () => Problem(status, "Ask for access at the desk."));

        (await Connect()).Error.Should().Contain(((int)status).ToString()).And.Contain("Ask for access at the desk.");

        _login.Requests.Should().BeEmpty();
        _net.Count("GET", $"{Good}/asp/profiles").Should().Be(1);
    }

    [Fact]
    public async Task ARetryAfter_IsWaitedFor_WithinABound()
    {
        SignedInAt(Good);
        var answers = 0;
        _net.On("GET", $"{Good}/asp/profiles", () => ++answers < 3
            ? Problem(HttpStatusCode.ServiceUnavailable, "Starting.", retryAfter: 20)
            : AspTestPlatform.Json(ProfileList(Good, "example")));

        (await Connect()).Ok.Should().BeTrue();
        _waits.Should().Equal(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));

        answers = -100;
        _waits.Clear();
        (await Connect()).Error.Should().Contain("Starting.");
        _waits.Sum(w => w.TotalSeconds).Should().BeLessOrEqualTo(60);
    }

    [Fact]
    public async Task ARetryAfterOfZero_DoesNotSpin()
    {
        SignedInAt(Good);
        _net.On("GET", $"{Good}/asp/profiles", () => Problem((HttpStatusCode)429, "Slow down.", retryAfter: 0));

        (await Connect()).Ok.Should().BeFalse();

        _net.Count("GET", $"{Good}/asp/profiles").Should().BeLessThan(10);
    }

    // ---- the credential ----

    private async Task<(AgentSetupProfilesResult List, AspCredentialResult Credential)> Fetch()
    {
        SignedInAt(Good);
        _net.Profiles(Good, "example", WithProvider(Good, "a"));
        var list = await Connect();

        return (list, await Client().CredentialAsync(list, list.List!.Profiles[0], Callbacks));
    }

    [Fact]
    public async Task ACredential_IsAskedForWithAPost_AndNeverPrintsItself()
    {
        _net.Mints(Good, "a", TimeSpan.FromHours(8));

        var (_, credential) = await Fetch();

        credential.Status.Should().Be(AspCredentialStatus.Ready);
        credential.Value.Should().Be(SecretValue.From("key-1"));
        credential.ExpiresAt.Should().NotBeNull();
        credential.ToString().Should().NotContain("key-1");
        var request = _net.Requests.Last();
        request.Method.Should().Be("POST");
        request.Token.Should().Be("stored-token");
        request.Body.Should().Be("{}");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, AspCredentialStatus.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, AspCredentialStatus.NotFound)]
    [InlineData((HttpStatusCode)429, AspCredentialStatus.Failed)]
    [InlineData(HttpStatusCode.BadGateway, AspCredentialStatus.Failed)]
    public async Task ACredentialThatIsRefused_SaysWhy(HttpStatusCode status, AspCredentialStatus expected)
    {
        _net.On("POST", $"{Good}/asp/a/credential", () => Problem(status, "Not approved yet."));

        var (_, credential) = await Fetch();

        credential.Status.Should().Be(expected);
        credential.Error.Should().Contain("Not approved yet.").And.Contain(((int)status).ToString());
        credential.Value.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task ACredentialAnswerThatIsNotOne_IsAnError_AndIsNotRepeated()
    {
        _net.On("POST", $"{Good}/asp/a/credential", () => AspTestPlatform.Json("""{"key":"half-a-secret"}"""));

        var (_, credential) = await Fetch();

        credential.Status.Should().Be(AspCredentialStatus.Failed);
        credential.Error.Should().NotContain("half-a-secret");
    }
}
