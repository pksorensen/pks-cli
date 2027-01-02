using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>A runner with a GitHub App: which job gets a key to which repository, and when the key stops.</summary>
[Trait("Category", "Core")]
public sealed class GitCredentialEntitlementTests : TestBase
{
    private readonly FakeGitHub _github = new();
    private readonly Mock<IGitHubAuthenticationService> _login = new();
    private readonly JobTokenService _tokens = new();
    private readonly List<string> _log = [];

    public override void Dispose()
    {
        // A runner that acts as an App never looks at the login of the person who started it.
        _login.Invocations.Should().BeEmpty();
        _github.Dispose();
        base.Dispose();
    }

    private async Task<GitCredentialServer> StartAsync(JobTokenService? tokens, params string[] installed)
    {
        _github.Installed.UnionWith(installed);
        var server = new GitCredentialServer(_login.Object, Guid.NewGuid().ToString("n")[..8],
            onLog: message => { lock (_log) _log.Add(message); },
            tokenService: tokens, appTokens: await _github.WithAppAsync("acme", CreateTempDirectory()));
        await server.StartAsync();
        return server;
    }

    private Task<GitCredentialServer> StartAsync(params string[] installed) => StartAsync(_tokens, installed);

    private string Job(string id, params string[] repositories) =>
        _tokens.CreateToken("acme", "line", "main", "", "", id, entitledRepos: repositories);

    private static async Task<(HttpStatusCode Status, string? Code, string? Key, JsonElement Answer)> AskAsync(
        GitCredentialServer server, string? repository, string? bearer)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(server.SocketPath), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost/git-credential?host=github.com{(repository is null ? "" : $"&repo={repository}")}");
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await http.SendAsync(request);
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        string? Text(string name) => answer.TryGetProperty(name, out var value) ? value.GetString() : null;
        return (response.StatusCode, Text("code"), Text("password"), answer);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        done().Should().BeTrue();
    }

    [Fact]
    public async Task TwoJobsInOneRepository_HaveAKeyEach_AndTheEndOfOneTakesNothingFromTheOther()
    {
        await using var server = await StartAsync("acme/line");
        var (one, two) = (Job("job1", "acme/line"), Job("job2", "acme/line"));

        var first = await AskAsync(server, "acme/line", one);
        var second = await AskAsync(server, "acme/line.git", two);

        first.Key.Should().NotBe(second.Key);
        (await AskAsync(server, "ACME/line", one)).Key.Should().Be(first.Key, "a job keeps its key while it lasts");
        _github.Live.Should().BeEquivalentTo(first.Key, second.Key);

        server.End(one);

        await UntilAsync(() => _github.Live.Count == 1);
        _github.Live.Should().Equal(second.Key);
        (await AskAsync(server, "acme/line", one)).Code.Should().Be("job_not_running");
        (await AskAsync(server, "acme/line", two)).Key.Should().Be(second.Key);
    }

    [Fact]
    public async Task TheAnswer_SaysWhenTheKeyRunsOut_AndWhatItMay()
    {
        await using var server = await StartAsync("acme/line");

        var (_, _, _, answer) = await AskAsync(server, "acme/line", Job("job1", "acme/line"));

        answer.GetProperty("username").GetString().Should().Be("x-access-token");
        answer.GetProperty("password_expiry_utc").GetInt64().Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), 60);
        answer.GetProperty("access").GetString().Should().Be("write");
        answer.GetProperty("enforcedBy").GetString().Should().Be("github");
    }

    [Fact]
    public async Task AKeyThatIsBeingMade_WhenTheJobEnds_IsGivenBackAndNotHandedOut()
    {
        await using var server = await StartAsync("acme/line");
        var made = new TaskCompletionSource();
        _github.Slow = made.Task;
        var job = Job("job1", "acme/line");

        var asking = AskAsync(server, "acme/line", job);
        await UntilAsync(() => _github.Requests.ToArray().Any(r => r.Path.EndsWith("/access_tokens")));
        server.End(job);
        made.SetResult();

        (await asking).Code.Should().Be("job_not_running");
        await UntilAsync(() => _github.Requests.ToArray().Any(r => r.Path == "/installation/token"));
        await UntilAsync(() => _github.Live.Count == 0);
    }

    [Fact]
    public async Task AJobWithTwoRepositories_GetsAKeyForEach_AndNoneForAThird()
    {
        await using var server = await StartAsync("acme/line", "acme/docs", "acme/other");
        var job = Job("job1", "acme/line", "acme/docs");

        (await AskAsync(server, "acme/line", job)).Key.Should().StartWith("ghs_acme-line.");
        (await AskAsync(server, "acme/docs", job)).Key.Should().StartWith("ghs_acme-docs.");
        var third = await AskAsync(server, "acme/other", job);
        third.Status.Should().Be(HttpStatusCode.Forbidden);
        third.Code.Should().Be("not_on_the_list");
        (await AskAsync(server, null, job)).Code.Should().Be("not_on_the_list", "askpass cannot say which of the two it means");
        (await AskAsync(server, null, Job("job2", "acme/docs"))).Key.Should().StartWith("ghs_acme-docs.", "there is only one it can mean");
    }

    [Fact]
    public async Task NobodyElse_GetsAKey()
    {
        await using var server = await StartAsync("acme/line");

        foreach (var bearer in new[] { null, "nonsense", new JobTokenService().CreateToken("acme", "line", "main", "", "", "job1") })
        {
            var (status, code, _, _) = await AskAsync(server, "acme/line", bearer);
            status.Should().Be(HttpStatusCode.Forbidden);
            code.Should().Be("job_not_running");
        }
        // Its code is somewhere else, so its name proves nothing about GitHub.
        (await AskAsync(server, "acme/line", Job("job1"))).Code.Should().Be("not_on_the_list");
        _github.Live.Should().BeEmpty();
    }

    [Fact]
    public async Task AServerThatCannotTellWhoAsks_GivesNoKeys()
    {
        await using var server = await StartAsync(tokens: null, "acme/line");

        (await AskAsync(server, "acme/line", Job("job1", "acme/line"))).Code.Should().Be("job_not_running");
    }

    [Fact]
    public async Task ARepositoryTheAppWasNotGiven_AndAGitHubThatDoesNotAnswer_AreDifferentRefusals()
    {
        await using var server = await StartAsync();
        var job = Job("job1", "acme/line");

        var missing = await AskAsync(server, "acme/line", job);
        missing.Status.Should().Be(HttpStatusCode.Forbidden);
        missing.Code.Should().Be("not_selected_at_host");

        _github.Down = true;
        var down = await AskAsync(server, "acme/line", job);
        down.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        down.Code.Should().Be("cannot_ask");

        _github.Down = false;
        _github.Installed.Add("acme/line");
        (await AskAsync(server, "acme/line", job)).Key.Should().NotBeNull("a refusal is not remembered");
    }

    public static TheoryData<string, object?> WiderAnswers => new()
    {
        { "repositories", new[] { new { id = 1, full_name = "acme/line" }, new { id = 2, full_name = "acme/other" } } },
        { "repositories", new[] { new { id = 2, full_name = "acme/other" } } },
        { "repositories", null },
        { "permissions", new { contents = "write", pull_requests = "write", administration = "write" } },
        { "permissions", null },
    };

    [Theory]
    [MemberData(nameof(WiderAnswers))]
    public async Task AKeyToMoreThanWasAskedFor_IsGivenBackAndNotHandedOut(string field, object? value)
    {
        await using var server = await StartAsync("acme/line");
        _github.Answer = answer => answer[field] = value;

        var (_, code, key, _) = await AskAsync(server, "acme/line", Job("job1", "acme/line"));

        code.Should().Be("cannot_ask");
        key.Should().BeNull();
        _github.Live.Should().BeEmpty();
    }

    [Fact]
    public async Task TheLog_SaysWhoGotWhat_AndHoldsNoSecret()
    {
        var job = Job("job-42", "acme/line");
        string? key;
        await using (var server = await StartAsync("acme/line"))
        {
            key = (await AskAsync(server, "acme/line", job)).Key;
            await AskAsync(server, "acme/other", job);
            server.End(job);
        }

        _github.Live.Should().BeEmpty("the runner waits for the keys that are on their way back");
        _log.Should().Contain("GitHub key: job=job-42 project=acme/line repository=acme/line access=write token=ok outcome=given")
            .And.Contain("GitHub key: job=job-42 project=acme/line repository=acme/other access=write token=ok outcome=not_on_the_list");
        string.Join("\n", _log).Should().NotContain(job).And.NotContain(key);
        new InstallationToken(key!, DateTimeOffset.UtcNow).ToString().Should().NotContain(key);
    }
}
