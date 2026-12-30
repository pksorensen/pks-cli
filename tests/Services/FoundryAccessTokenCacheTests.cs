using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services;

/// <summary>
/// A runner redeemed the refresh token once per model call. Two orders at a time was enough for Entra
/// to answer AADSTS50196 and refuse for minutes, which failed every job on the box.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class FoundryAccessTokenCacheTests
{
    private const string Key = "foundry.auth.credentials";
    private const string Models = "https://cognitiveservices.azure.com/.default";
    private const string Management = "https://management.azure.com/.default";

    private sealed class Handler(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var nr = Interlocked.Increment(ref Calls);
            await Task.Delay(20, ct);
            return answer(nr);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<ILogger<AzureFoundryAuthService>> _log = new();
    private readonly Clock _clock = new();
    private readonly FoundryAccessTokenCache _cache;

    public FoundryAccessTokenCacheTests()
    {
        _cache = new FoundryAccessTokenCache(_clock);
        SignIn("refresh-0");
    }

    private void SignIn(string refreshToken)
    {
        lock (_store)
            _store[Key] = JsonSerializer.Serialize(
                new FoundryStoredCredentials { TenantId = "tenant", RefreshToken = SecretValue.From(refreshToken) }, SecretJson.Persistence);
    }

    private static HttpResponseMessage Token(int nr, bool rotate = true) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""{"access_token":"access-{{nr}}","expires_in":3600{{(rotate ? $",\"refresh_token\":\"refresh-{nr}\"" : "")}}}""")
    };

    /// <summary>A new instance each time, as the container hands them out.</summary>
    private AzureFoundryAuthService Service(HttpMessageHandler handler)
    {
        var configuration = new Mock<IConfigurationService>();
        configuration.Setup(x => x.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback<string, string, bool, bool>((k, v, _, _) => { lock (_store) _store[k] = v; }).Returns(Task.CompletedTask);
        var secrets = new Mock<ISecretResolver>();
        secrets.Setup(x => x.RevealAsync(It.IsAny<string>())).Returns((string k) => { lock (_store) return Task.FromResult<string?>(_store.GetValueOrDefault(k)); });
        return new AzureFoundryAuthService(new HttpClient(handler), configuration.Object, _log.Object, secrets.Object, new AzureFoundryAuthConfig(), accessTokens: _cache);
    }

    [Fact]
    public async Task ABurstFromSeveralJobs_RedeemsOnce()
    {
        var handler = new Handler(nr => Token(nr));

        var tokens = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => Service(handler).GetAccessTokenAsync(Models))));

        tokens.Should().OnlyContain(t => t == "access-1");
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ATokenNearItsEnd_IsReplaced()
    {
        var handler = new Handler(nr => Token(nr));
        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-1");

        _clock.Now += TimeSpan.FromMinutes(45);
        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-1");
        _clock.Now += TimeSpan.FromMinutes(6);
        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-2");
    }

    [Fact]
    public async Task ScopesAreKeptApart_AndSurviveEachOthersRotation()
    {
        var handler = new Handler(nr => Token(nr));

        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-1");
        (await Service(handler).GetAccessTokenAsync(Management)).Should().Be("access-2");
        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-1");
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task ANewSignIn_NeverGetsTheOldToken()
    {
        var handler = new Handler(nr => Token(nr, rotate: false));
        await Service(handler).GetAccessTokenAsync(Models);

        SignIn("someone-else");

        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-2");
    }

    [Fact]
    public async Task ARequestLoopAnswer_IsNotCalledAnExpiredSignIn_AndDoesNotBlockTheNextTry()
    {
        var handler = new Handler(nr => nr == 1
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant","error_description":"AADSTS50196: The server terminated an operation because it encountered a client request loop."}""") }
            : Token(nr));

        (await Service(handler).GetAccessTokenAsync(Models)).Should().BeNull();
        _log.Invocations.Select(i => i.Arguments[2].ToString()).Should().ContainSingle().Which.Should().Contain("too many requests").And.NotContain("expired");
        (await Service(handler).GetAccessTokenAsync(Models)).Should().Be("access-2");
    }
}
