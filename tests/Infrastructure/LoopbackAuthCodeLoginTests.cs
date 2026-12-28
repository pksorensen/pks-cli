using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Web;
using FluentAssertions;
using PKS.Infrastructure.Services.Oidc;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// The redirects a platform published, with a real listener on a free loopback port. An authorization
/// server may compare the string, so it has to arrive as it was published, down to the last slash.
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Category, "Core")]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public sealed class LoopbackAuthCodeLoginTests
{
    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public string? RedirectUri { get; private set; }

        public string Answer { get; init; } = """{"access_token":"t","expires_in":60}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RedirectUri = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct))["redirect_uri"];

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer) };
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Plays the browser: follows the authorize address straight back with <paramref name="answer"/>.</summary>
    private static async Task<(OidcLoginResult Result, string? Authorize, string? Token)> SignIn(
        IReadOnlyList<string> redirects, string answer, string? expectedIssuer = null, string endpoint = "https://login.test/auth", List<string>? opened = null,
        bool sendsIssuer = false, string scope = "openid", string? tokenAnswer = null)
    {
        var tokens = tokenAnswer is null ? new TokenEndpoint() : new TokenEndpoint { Answer = tokenAnswer };
        string? asked = null;
        var shown = new List<string>();
        var browsed = new List<string>();
        var result = await new LoopbackAuthCodeLogin(new HttpClient(tokens)) { OpenBrowser = browsed.Add }.LoginAsync(new LoopbackLoginRequest(
            new OidcEndpoints("https://login.test", "https://login.test/token", null, endpoint) { SendsIssuer = sendsIssuer },
            "client", scope, "https://api.test", RedirectPorts: [], RedirectPath: "", url =>
            {
                shown.Add(url);
                opened?.Add(url);
                var query = HttpUtility.ParseQueryString(new Uri(url).Query);
                asked = query["redirect_uri"];
                _ = Task.Run(async () =>
                {
                    using var browser = new HttpClient();
                    await browser.GetAsync($"{asked}?state={query["state"]}&{answer}");
                });
            })
        { RedirectUris = redirects, ExpectedIssuer = expectedIssuer }, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

        browsed.Should().Equal(shown, "the browser gets the address that was printed, once");

        return (result, asked, tokens.RedirectUri);
    }

    [Theory]
    [InlineData("http://127.0.0.1:{0}/callback")]
    [InlineData("http://127.0.0.1:{0}/")]
    [InlineData("http://127.0.0.1:{0}")]
    [InlineData("http://localhost:{0}")]
    [InlineData("http://localhost:{0}/a/b/")]
    public async Task ThePublishedRedirect_IsSentAsItIs_AndAnswered(string shape)
    {
        var redirect = string.Format(shape, FreePort());

        var (result, authorize, token) = await SignIn([redirect], "code=c");

        result.Ok.Should().BeTrue(result.Error);
        authorize.Should().Be(redirect);
        token.Should().Be(redirect, "the token request has to repeat the same string");
    }

    [Fact]
    public async Task APortThatIsTaken_MovesOnToTheNextPublishedOne()
    {
        using var taken = new HttpListener();
        var busy = FreePort();
        taken.Prefixes.Add($"http://127.0.0.1:{busy}/");
        taken.Start();
        var second = $"http://127.0.0.1:{FreePort()}/cb";

        var (result, authorize, _) = await SignIn([$"http://127.0.0.1:{busy}/cb", second], "code=c");

        result.Ok.Should().BeTrue(result.Error);
        authorize.Should().Be(second);
    }

    [Fact]
    public async Task WhatTheServerSaysAboutAnError_IsPassedOn()
    {
        var (result, _, _) = await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "error=invalid_request&error_description=no%20resource%20here");

        result.Error.Should().Be("invalid_request: no resource here");
    }

    /// <summary>
    /// The mix-up: a platform's sign-in address sends the browser on to somebody else's genuine sign-in
    /// page, with our redirect and our challenge. The code that comes back is for the other one, and this
    /// client would hand it, with its verifier, to the platform. Only <c>iss</c> tells (RFC 9207).
    /// </summary>
    [Theory]
    [InlineData("https://other.test/realms/r", false)]
    [InlineData("https://other.test/realms/r&iss=https://login.test", false)]
    [InlineData("https://login.test/", false)]
    [InlineData("https://LOGIN.test", false)]
    [InlineData("", false)]
    [InlineData("https://login.test", true)]
    [InlineData(null, true)]
    public async Task ACodeFromAnotherIssuer_IsNeverSentAnywhere(string? iss, bool ok)
    {
        var (result, _, token) = await SignIn([$"http://127.0.0.1:{FreePort()}/cb"],
            "code=c" + (iss is null ? "" : "&iss=" + string.Join("&iss=", iss.Split("&iss=").Select(Uri.EscapeDataString))), expectedIssuer: "https://login.test");

        result.Ok.Should().Be(ok, result.Error);
        (token is not null).Should().Be(ok);
        if (!ok) result.Error.Should().Contain("this sign-in was for https://login.test");
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("&iss=https%3A%2F%2Flogin.test", true)]
    public async Task AServerThatSaysItNamesItself_HasToDoSo(string iss, bool ok)
    {
        var (result, _, token) = await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c" + iss,
            expectedIssuer: "https://login.test", sendsIssuer: true);

        result.Ok.Should().Be(ok, result.Error);
        (token is not null).Should().Be(ok);
        if (!ok) result.Error.Should().Contain("does not say").And.Contain("https://login.test");
    }

    [Fact]
    public async Task AnErrorFromAnotherIssuer_IsNotTakenForAnAnswerFromOurs()
        => (await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "error=invalid_request&error_description=resource&iss=https%3A%2F%2Fother.test",
            expectedIssuer: "https://login.test")).Result.Error.Should().StartWith("you signed in at https://other.test");

    [Theory]
    [InlineData("", false)]
    [InlineData("a b", true)]
    public async Task WithoutAScope_TheParameterIsLeftOut(string scope, bool sent)
    {
        var opened = new List<string>();
        await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c", opened: opened, scope: scope);

        opened.Single().Contains("scope=", StringComparison.Ordinal).Should().Be(sent);
    }

    [Fact]
    public async Task HalfACharacter_InTheToken_IsAFailedSignIn_NotACrash()
        => (await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c", tokenAnswer: "{\"access_token\":\"\\ud83d\"}")).Result.Ok.Should().BeFalse();

    [Fact]
    public async Task ACallerThatExpectsNoIssuer_IsNotStoppedByOne()
        => (await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c&iss=https%3A%2F%2Fother.test")).Result.Ok.Should().BeTrue();

    [Fact]
    public async Task AnEndpointWithAQueryOfItsOwn_KeepsIt()
    {
        // RFC 6749 §3.1: it may have one, and it has to be kept.
        var opened = new List<string>();
        var (result, authorize, _) = await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c", endpoint: "https://login.test/auth?tenant=a%26b", opened: opened);

        result.Ok.Should().BeTrue(result.Error);
        authorize.Should().NotBeNull();
        opened.Single().Should().StartWith("https://login.test/auth?tenant=a%26b&response_type=code&");
    }

    [Theory]
    [InlineData("https://login.test/auth?response_type=code&resource=https%3A%2F%2Fother.test&x=")]
    [InlineData("https://login.test/auth?RESOURCE=https%3A%2F%2Fother.test")]
    [InlineData("https://login.test/auth?re%73ource=https%3A%2F%2Fother.test")]
    [InlineData("https://login.test/auth?state=mine")]
    [InlineData("https://login.test/auth#x")]
    public async Task AnEndpointThatAnswersOurQuestionsForUs_IsNotOpened(string endpoint)
    {
        // Two `resource` values, and which one counts is up to the server.
        var opened = new List<string>();
        var (result, _, token) = await SignIn([$"http://127.0.0.1:{FreePort()}/cb"], "code=c", endpoint: endpoint, opened: opened);

        result.Ok.Should().BeFalse();
        opened.Should().BeEmpty();
        token.Should().BeNull();
    }

    [Theory]
    [InlineData("http://127.0.0.1:1/cb", true)]
    [InlineData("http://[::1]:65535", true)]
    [InlineData("http://127.0.0.1/cb", false)]
    [InlineData("http://127.0.0.1:65536/cb", false)]
    [InlineData("https://127.0.0.1:1/cb", false)]
    [InlineData("http://127.0.0.1:1/cb?x=1", false)]
    [InlineData("http://127.0.0.1:1/cb#x", false)]
    [InlineData("http://127.0.0.1:1@evil.test/cb", false)]
    [InlineData("http://127.0.0.1.evil.test:1/cb", false)]
    [InlineData("http://127.0.0.1:1/cb\n", false)]
    public void OnlyALoopbackAddressWithAPort_CanBeListenedOn(string uri, bool expected)
        => LoopbackLoginRequest.TryParseLoopback(uri, out _, out _).Should().Be(expected);
}
