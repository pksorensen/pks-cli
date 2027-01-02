using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.CLI.Tests.Infrastructure;
using PKS.CLI.Tests.Security;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Runner.Threads;
using PKS.Infrastructure.Services.Security;
using Spectre.Console.Cli;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>Which GitHub access a thread gets: the login of the runner's jobs, or an App and never that login.</summary>
[Trait("Category", "Core")]
[SupportedOSPlatform("linux")]
public sealed class ThreadGitHubAccessTests : TestBase
{
    private const string Login = "ghu_the-runners-login";
    private const string GitHubRepository = "https://github.com/acme/line";
    private const string HostedRepository = "https://x-access-token:hosted-token@git.example.test/acme/line/repo.git";

    private readonly Mock<IGitHubAuthenticationService> _github = new();
    private readonly Mock<IDevcontainerSpawnerService> _spawner = new();
    private readonly JobTokenService _tokens = new();
    private readonly AgenticsRunnerRegistration _registration = new()
    {
        Id = "r1",
        Name = "box",
        Token = "tok",
        Owner = "acme",
        Project = $"test-{Guid.NewGuid():N}",
        Server = "https://agentics.test",
    };

    public ThreadGitHubAccessTests()
    {
        _github.Setup(x => x.GetStoredTokenAsync(It.IsAny<string?>()))
            .ReturnsAsync(new GitHubStoredToken { AccessToken = SecretValue.From(Login), IsValid = true });
    }

    private AgenticsRunnerRunCommand Command(HttpMessageHandler? platform = null, MachineGitHubApps? apps = null)
    {
        var probe = new Mock<IRunnerExecutionCapabilityProbe>();
        probe.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new RunnerExecutionCapabilityStatus(true, "ok"));
        var foundry = new Mock<IAzureFoundryAuthService>();
        var http = new Mock<IHttpClientFactory>();
        http.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => platform is null ? new HttpClient() : new HttpClient(platform, disposeHandler: false));
        return new AgenticsRunnerRunCommand(
            Mock.Of<IAgenticsRunnerConfigurationService>(), _spawner.Object, http.Object, _github.Object, foundry.Object, new AzureFoundryAuthConfig(),
            new AgentChatProviderFactory(Mock.Of<IConfigurationService>(), new HttpClient(), FakeSecretResolver.Empty, foundry.Object),
            new TestConsole(), probe.Object, jobTokens: _tokens, machineApps: apps)
        {
            McpTaskDefaultConfigPathOverride = Path.Combine(Path.GetTempPath(), $"no-mcp-{Guid.NewGuid():N}.json"),
        };
    }

    private GitCredentialServer Server(IGitHubAppTokenService? app = null) =>
        new(_github.Object, Guid.NewGuid().ToString("n")[..8], tokenService: _tokens, appTokens: app);

    private static async Task<(HttpStatusCode Status, string Body)> AskAsync(GitCredentialServer server, string query, string? bearer)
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
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost/git-credential?{query}");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private const string AskGitHub = "host=github.com&repo=acme/line";

    // ── threads that sleep and wake ─────────────────────────────────────────

    private static ThreadRepository Repository(string url) => new() { Url = url, Branch = "main" };

    [Fact]
    public async Task Shared_ClonesWithTheRunnersLogin_AndServesItAgainForLaterFetchesAndPushes()
    {
        DevcontainerSpawnOptions? asked = null;
        _spawner.Setup(x => x.SpawnLocalAsync(It.IsAny<DevcontainerSpawnOptions>(), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()))
            .Callback((DevcontainerSpawnOptions o, Action<string>? _, CancellationToken _) => asked = o)
            .ReturnsAsync(new DevcontainerSpawnResult { Success = true, ContainerId = "c1", RemoteUser = "node" });
        await using var server = Server();
        await server.StartAsync();
        var setup = Command().ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), server);

        var token = setup.Admit("job1", Repository(GitHubRepository));
        await setup.CreateAsync("thr_a", Repository(GitHubRepository), [], token, _ => { });

        asked!.GitUrl.Reveal().Should().Contain(Login);
        (await AskAsync(server, AskGitHub, token)).Body.Should().Contain(Login);
        // The runner was restarted while the thread was awake, or its token ran out.
        (await AskAsync(server, AskGitHub, setup.Admit("job1", Repository(GitHubRepository)))).Body.Should().Contain(Login);
    }

    [Fact]
    public async Task Shared_WithoutALogin_SaysSo()
    {
        _github.Setup(x => x.GetStoredTokenAsync(It.IsAny<string?>())).ReturnsAsync((GitHubStoredToken?)null);
        await using var server = Server();
        var setup = Command().ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), server);

        var create = () => setup.CreateAsync("thr_a", Repository(GitHubRepository), [], null, _ => { });

        (await create.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not signed in to GitHub*");
        _spawner.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task OwnApp_GivesAThreadThatIsStillAwakeNothing_WhateverTokenItShows()
    {
        await using var server = Server();
        await server.StartAsync();
        var before = Command().ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), server).Admit("job1", Repository(GitHubRepository));
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;
        var setup = Command().ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), server);

        setup.Invoking(s => s.Admit("job1", Repository(GitHubRepository))).Should().Throw<InvalidOperationException>().WithMessage("*own GitHub App*");

        foreach (var bearer in new[] { before, null, "of-an-earlier-runner" })
        {
            var (status, body) = await AskAsync(server, AskGitHub, bearer);
            status.Should().Be(HttpStatusCode.Forbidden);
            body.Should().NotContain(Login);
        }
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shared")]
    [InlineData("own-app")]
    public async Task AHostedRepository_IsTheOnlyThingItsThreadReaches_WhateverTheChoice(string? choice)
    {
        _registration.ThreadGitHubAccess = choice;
        await using var server = Server();
        await server.StartAsync();
        var token = Command().ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), server).Admit("job1", Repository(HostedRepository));

        (await AskAsync(server, "host=git.example.test&repo=acme/line/repo", token)).Body.Should().Contain("hosted-token");
        (await AskAsync(server, AskGitHub, token)).Status.Should().Be(HttpStatusCode.Forbidden);
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData("shared", GitHubRepository)]
    [InlineData("shared", HostedRepository)]
    [InlineData("own-app", HostedRepository)]
    public async Task AHostedThread_GetsNoLogin_AsleepOrAfterARestart(string choice, string project)
    {
        _registration.ThreadGitHubAccess = choice;
        _registration.Id = Guid.NewGuid().ToString("n")[..8];
        DevcontainerSpawnOptions? asked = null;
        _spawner.Setup(x => x.SpawnLocalAsync(It.IsAny<DevcontainerSpawnOptions>(), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()))
            .Callback((DevcontainerSpawnOptions o, Action<string>? _, CancellationToken _) => asked = o)
            .ReturnsAsync(new DevcontainerSpawnResult { Success = true, ContainerId = "c1" });
        const string own = "host=git.example.test&repo=acme/line/repo";
        var repository = Repository(HostedRepository);

        async Task RefusedAsync(GitCredentialServer server, params string?[] shown)
        {
            foreach (var bearer in shown)
            {
                var (status, body) = await AskAsync(server, AskGitHub, bearer);
                status.Should().Be(HttpStatusCode.Forbidden);
                body.Should().NotContain(Login);
            }
        }

        string token, folder;
        await using (var jobs = Server())
        {
            await jobs.StartAsync();
            var command = Command();
            await command.UseThreadGitHubChoiceAsync(_registration, jobs, project == GitHubRepository, project, false, CancellationToken.None);
            await using var hosted = command._hostedThreads!;
            await using var app = command._threadGitHub;
            var setup = command.ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), jobs);

            token = setup.Admit("job1", repository)!;
            await setup.CreateAsync("thr_a", repository, [], token, _ => { });
            asked!.CredentialSocketPath.Should().Be(hosted.SocketPath);
            folder = setup.CredentialFolder(repository)!;
            Path.GetDirectoryName(asked.CredentialSocketPath).Should().EndWith(folder);
            (await AskAsync(hosted, own, token)).Body.Should().Contain("hosted-token");
            await RefusedAsync(hosted, token, null);

            setup.Dismiss("job1");
            await RefusedAsync(hosted, token, null);
            (await AskAsync(hosted, own, token)).Body.Should().NotContain("hosted-token");
            // Asleep in a container from before, which is connected to the jobs' server.
            await RefusedAsync(jobs, token, null);
        }

        // Another runner, with the same containers. It has never heard of the thread.
        await using (var jobs = new GitCredentialServer(_github.Object, Guid.NewGuid().ToString("n")[..8], tokenService: new JobTokenService()))
        {
            await jobs.StartAsync();
            var command = Command();
            await command.UseThreadGitHubChoiceAsync(_registration, jobs, project == GitHubRepository, project, false, CancellationToken.None);
            await using var hosted = command._hostedThreads!;
            await using var app = command._threadGitHub;

            command.ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), jobs).CredentialFolder(repository).Should().Be(folder);
            await RefusedAsync(hosted, token, null, "of-an-earlier-runner");
            if (project == HostedRepository) await RefusedAsync(jobs, null, "of-an-earlier-runner");
        }
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    // ── threads that run as tasks ───────────────────────────────────────────

    private sealed class TurnPlatform(string repository, string needs) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Patches { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Patch) Patches.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            var json = request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/runners/jobs") =>
                    $$$"""{"jobs":[{"id":"job-0123456789","runId":"r1","needs":["{{{needs}}}"],"agentDefinition":{"taskId":"t{{{Guid.NewGuid():N}}}","repository":"{{{repository}}}","branch":"main"}}]}""",
                var p when p.EndsWith("/generate-jitconfig") => """{"runId":"r1"}""",
                _ => "{}",
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private (HttpStatusCode Status, string Body) _onJobsServer;
    private Dictionary<string, string>? _labels;
    private (HttpStatusCode Status, string Body)[] _afterwards = [];

    /// <summary>Runs one job up to the point where its container would be made.</summary>
    private async Task<(string? CloneUrl, string Ended, (HttpStatusCode Status, string Body) GitHub, string Hosted)> RunJobAsync(
        string repository, string needs = "thread-turns:v1", IGitHubAppTokenService? app = null, MachineGitHubApps? own = null)
    {
        string? url = null;
        (HttpStatusCode, string) github = default;
        var hosted = "";
        GitCredentialServer? connected = null;
        string? shown = null;
        _onJobsServer = default;
        _labels = null;
        GitCredentialServer?[] connectable = [];
        await using var server = Server(app);
        await server.StartAsync();
        _spawner.Setup(x => x.SpawnLocalAsync(It.IsAny<DevcontainerSpawnOptions>(), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (DevcontainerSpawnOptions o, Action<string>? _, CancellationToken _) =>
            {
                url = o.GitUrl.Reveal();
                shown = o.JobToken;
                connected = connectable.Single(s => s?.SocketPath == o.CredentialSocketPath);
                github = await AskAsync(connected!, AskGitHub, o.JobToken);
                _onJobsServer = await AskAsync(server, AskGitHub, o.JobToken);
                _labels = o.IdLabels;
                hosted = (await AskAsync(connected!, "host=git.example.test&repo=acme/line/repo", o.JobToken)).Body;
                return new DevcontainerSpawnResult { Success = false, Message = "as far as this test goes" };
            });
        var platform = new TurnPlatform(repository, needs);
        var command = Command(platform, own);
        await command.UseThreadGitHubChoiceAsync(_registration, server, true, GitHubRepository, false, CancellationToken.None);
        await using var threads = command._threadGitHub;
        await using var hostedThreads = command._hostedThreads;
        connectable = [server, threads, hostedThreads];
        await command.PollAndDispatchOnceAsync(
            _registration, new AgenticsRunnerRunCommand.Settings(), server, null, null, "m", false, CancellationToken.None);
        // The job is over. Its container stays, and what runs in it can still ask.
        _afterwards = connected is null ? [] : [await AskAsync(connected, AskGitHub, shown), await AskAsync(connected, AskGitHub, null)];
        return (url, string.Concat(platform.Patches), github, hosted);
    }

    [Fact]
    public async Task ATurn_Shared_UsesTheRunnersLogin()
    {
        var (url, ended, github, _) = await RunJobAsync(GitHubRepository);

        ended.Should().Contain("as far as this test goes");
        url.Should().Contain(Login);
        github.Body.Should().Contain(Login);
        _labels![AgenticsRunnerRunCommand.GitAccessLabel].Should().Be("shared", "threads and jobs share containers when they share the login");
        _afterwards[0].Body.Should().Contain(Login, "a thread goes on between its turns");
        _afterwards[1].Status.Should().Be(HttpStatusCode.Forbidden, "it shows no token");
    }

    [Fact]
    public async Task ATurn_OwnAppWithoutAnApp_EndsWithTheReason_AndNeverAsksForTheLogin()
    {
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;

        var (url, ended, _, _) = await RunJobAsync(GitHubRepository);

        url.Should().BeNull();
        ended.Should().Contain("failure").And.Contain("own GitHub App").And.Contain("github-access");
        _spawner.Verify(x => x.SpawnLocalAsync(It.IsAny<DevcontainerSpawnOptions>(), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AnOrdinaryJob_KeepsTheLogin_WhenThreadsUseAnAppOfTheirOwn()
    {
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;

        (await RunJobAsync(GitHubRepository, needs: "alp_operator")).CloneUrl.Should().Contain(Login);
    }

    [Fact]
    public async Task AnOrdinaryJobsToken_StopsWorkingWhenTheJobEnds_AndTheNextAttemptHasItsOwn()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await RunJobAsync(GitHubRepository, needs: "alp_operator")).GitHub.Body.Should().Contain(Login);
            _afterwards.Should().HaveCount(2).And.OnlyContain(a => a.Status == HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [InlineData(HostedRepository)]
    [InlineData("https://git.example.test/acme/line.git")]
    public async Task AnOrdinaryJob_WhoseCodeIsElsewhere_IsNotGivenTheGitHubLogin(string repository)
    {
        var (url, _, github, hosted) = await RunJobAsync(repository, needs: "alp_operator");

        url.Should().NotContain(Login);
        if (repository == HostedRepository)
        {
            url.Should().Contain("hosted-token");
            hosted.Should().Contain("hosted-token");
        }
        github.Status.Should().Be(HttpStatusCode.Forbidden);
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AnOrdinaryJob_WithoutARepository_IsLeftAsItWas() =>
        (await RunJobAsync("", needs: "alp_operator")).GitHub.Body.Should().Contain(Login);

    [Theory]
    [InlineData(null, 24)]
    [InlineData(60, 24)]
    [InlineData(2880, 49)]
    public void AJobsToken_LastsAtLeastAsLongAsTheJobMay(int? timeoutMinutes, int hours) =>
        AgenticsRunnerRunCommand.JobTokenLifetime(timeoutMinutes).Should().Be(TimeSpan.FromHours(hours));

    [Fact]
    public async Task ATurn_OnAHostedRepository_GetsThatRepositorysToken_AndNoGitHub()
    {
        var (url, _, github, hosted) = await RunJobAsync(HostedRepository);

        url.Should().Contain("hosted-token");
        hosted.Should().Contain("hosted-token");
        github.Status.Should().Be(HttpStatusCode.Forbidden);
        _afterwards.Should().HaveCount(2).And.OnlyContain(a => a.Status == HttpStatusCode.Forbidden);
        _onJobsServer.Status.Should().Be(HttpStatusCode.Forbidden);
        _labels![AgenticsRunnerRunCommand.GitAccessLabel].Should().Be("hosted", "an ordinary job's container can reach the login");
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    // ── an App of the owner's own ───────────────────────────────────────────

    [Fact]
    public async Task ATurn_WithTheMachinesApp_GetsItsTokenForThatRepository_AndAnOrdinaryJobKeepsTheLogin()
    {
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;
        using var github = new FakeGitHub();
        var apps = await github.WithAppAsync("acme", CreateTempDirectory());
        github.Installed.Add("acme/line");

        var turn = await RunJobAsync(GitHubRepository, own: apps);

        turn.CloneUrl.Should().Contain("ghs_acme-line").And.NotContain(Login);
        turn.GitHub.Body.Should().Contain("ghs_acme-line");
        github.Live.Should().HaveCount(2, "the runner has one to see that the App works, and the thread keeps the one it was cloned with between its turns");
        _onJobsServer.Status.Should().Be(HttpStatusCode.Forbidden, "a turn never gets the login, wherever it asks");
        _labels![AgenticsRunnerRunCommand.GitAccessLabel].Should().Be("own-app");
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);

        var job = await RunJobAsync(GitHubRepository, needs: "alp_operator", own: apps);
        job.CloneUrl.Should().Contain(Login);
        job.GitHub.Body.Should().Contain(Login);
        _labels![AgenticsRunnerRunCommand.GitAccessLabel].Should().Be("shared", "a turn of the same task must not reuse its container");
    }

    [Fact]
    public async Task ATurn_WhoseAppLacksTheRepository_EndsWithWhatToRun()
    {
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;
        using var github = new FakeGitHub();

        var (url, ended, _, _) = await RunJobAsync(GitHubRepository, own: await github.WithAppAsync("acme", CreateTempDirectory()));

        url.Should().BeNull();
        ended.Should().Contain("pks github app acme/line").And.Contain("--use shared");
        _github.Verify(x => x.GetStoredTokenAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ASleepingThread_WithTheMachinesApp_ReachesItsRepositoryAndNoOther_OnAServerOfItsOwn()
    {
        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;
        _registration.Id = Guid.NewGuid().ToString("n")[..8];
        using var github = new FakeGitHub();
        github.Installed.UnionWith(["acme/line", "acme/other"]);
        DevcontainerSpawnOptions? asked = null;
        _spawner.Setup(x => x.SpawnLocalAsync(It.IsAny<DevcontainerSpawnOptions>(), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()))
            .Callback((DevcontainerSpawnOptions o, Action<string>? _, CancellationToken _) => asked = o)
            .ReturnsAsync(new DevcontainerSpawnResult { Success = true, ContainerId = "c1" });
        await using var shared = Server();
        await shared.StartAsync();
        var command = Command(apps: await github.WithAppAsync("acme", CreateTempDirectory()));
        await command.UseThreadGitHubChoiceAsync(_registration, shared, true, GitHubRepository, false, CancellationToken.None);
        await using var own = command._threadGitHub!;
        var setup = command.ThreadSetup(_registration, new AgenticsRunnerRunCommand.Settings(), shared);

        var token = setup.Admit("job1", Repository(GitHubRepository));
        await setup.CreateAsync("thr_a", Repository(GitHubRepository), [], token, _ => { });

        asked!.GitUrl.Reveal().Should().Contain("ghs_acme-line");
        asked.CredentialSocketPath.Should().Be(own.SocketPath).And.NotBe(shared.SocketPath);
        (await AskAsync(own, AskGitHub, token)).Body.Should().Contain("ghs_acme-line");
        (await AskAsync(own, "host=github.com&repo=acme/other", token)).Status.Should().Be(HttpStatusCode.Forbidden);
        (await AskAsync(own, AskGitHub, null)).Status.Should().Be(HttpStatusCode.Forbidden);
        // A container from when threads shared the login is still connected to the other one.
        foreach (var bearer in new[] { token, null })
            (await AskAsync(shared, AskGitHub, bearer)).Status.Should().Be(HttpStatusCode.Forbidden);

        ThreadContainerWorkers.IsConnectedElsewhere($"/var/lib/x\n{Path.GetDirectoryName(shared.SocketPath)}\n", setup.CredentialFolder(Repository(GitHubRepository))!).Should().BeTrue();
        ThreadContainerWorkers.IsConnectedElsewhere($"/var/lib/x\n{Path.GetDirectoryName(own.SocketPath)}\n", setup.CredentialFolder(Repository(GitHubRepository))!).Should().BeFalse();
        ThreadContainerWorkers.IsConnectedElsewhere($"{Path.GetDirectoryName(shared.SocketPath)}", setup.CredentialFolder(Repository(HostedRepository))!).Should().BeTrue("a hosted thread has a server of its own too");
        ThreadContainerWorkers.IsConnectedElsewhere("/var/lib/x", "pks-credentials-r1").Should().BeFalse();
    }

    // ── the choice itself ───────────────────────────────────────────────────

    [Theory]
    [InlineData(null, false)]
    [InlineData("shared", false)]
    [InlineData("own-app", true)]
    [InlineData("something-from-an-edited-file", true)]
    public void NoChoiceIsShared_AndAnUnknownOneIsTheNarrowOne(string? saved, bool ownApp)
    {
        _registration.ThreadGitHubAccess = saved;

        ThreadGitHubAccess.IsOwnApp(_registration).Should().Be(ownApp);
        AgenticsRunnerRunCommand.DescribeThreadGitHubAccess(false, _registration).Should().Contain(ownApp ? "No threads" : "same GitHub login");
        AgenticsRunnerRunCommand.DescribeThreadGitHubAccess(true, _registration).Should().Contain("act as this runner's GitHub App");
    }

    private sealed class PollRecorder : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.AbsolutePath.Should().EndWith("/runners/jobs");
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"jobs":[]}""", Encoding.UTF8, "application/json") };
        }
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("shared", false, false)]
    [InlineData("own-app", false, true)]
    [InlineData("something-from-an-edited-file", false, true)]
    [InlineData(null, true, true)]
    [InlineData("shared", true, true)]
    public async Task ThePlatformIsTold_WhenThreadsUseAnApp_EvenIfTheSavedProfileIsOlder(string? saved, bool runnerIsAnApp, bool told)
    {
        _registration.ThreadGitHubAccess = saved;
        _registration.Profile = new RunnerProfile { Capabilities = ["alp_operator"] };
        await using var server = Server(runnerIsAnApp ? Mock.Of<IGitHubAppTokenService>() : null);
        var platform = new PollRecorder();

        await Command(platform).PollAndDispatchOnceAsync(
            _registration, new AgenticsRunnerRunCommand.Settings(), server, null, null, "m", false, CancellationToken.None);

        platform.Body.Contains("\"threads-github-app:v1\"").Should().Be(told);
        platform.Body.Should().Contain("thread-turns:v1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePollForSleepingThreads_SaysTheSame(bool usesApp)
    {
        var platform = new PollRecorder();

        await new ThreadLanePlatform(new HttpClient(platform)) { UsesGitHubApp = usesApp }.PollAsync(_registration, "h1", ["claude"], CancellationToken.None);

        platform.Body.Contains("\"threads-github-app:v1\"").Should().Be(usesApp);
    }

    [Fact]
    public async Task ARequestWithoutAJobToken_GetsNoLogin_WhenTheServerRefusesThem_AndAJobStillDoes()
    {
        await using var server = new GitCredentialServer(_github.Object, Guid.NewGuid().ToString("n")[..8], tokenService: _tokens) { RefuseGitHubWithoutJobToken = true };
        await server.StartAsync();

        foreach (var bearer in new[] { null, "of-an-earlier-runner" })
        {
            var (status, body) = await AskAsync(server, AskGitHub, bearer);
            status.Should().Be(HttpStatusCode.Forbidden);
            body.Should().NotContain(Login);
        }

        _registration.ThreadGitHubAccess = ThreadGitHubAccess.OwnApp;
        (await RunJobAsync(GitHubRepository, needs: "alp_operator")).GitHub.Body.Should().Contain(Login);
    }

    private AgenticsRunnerConfigurationService NewStore() =>
        new(NullLogger<AgenticsRunnerConfigurationService>.Instance, Path.Combine(CreateTempDirectory(), "agentics-runners.json"));

    [Theory]
    [InlineData(null)]
    [InlineData("shared")]
    public async Task WritingARegistrationBack_NeverUndoesTheChoice(string? stale)
    {
        IAgenticsRunnerConfigurationService store = NewStore();
        await store.AddRegistrationAsync(_registration);
        await store.SetThreadGitHubAccessAsync("ACME", _registration.Project, ThreadGitHubAccess.OwnApp);

        await store.AddRegistrationAsync(new AgenticsRunnerRegistration
        {
            Id = "r2",
            Owner = "acme",
            Project = _registration.Project,
            Server = "https://agentics.test",
            ThreadGitHubAccess = stale,
        });

        var saved = (await store.ListRegistrationsAsync()).Should().ContainSingle().Which;
        saved.Id.Should().Be("r2");
        saved.ThreadGitHubAccess.Should().Be(ThreadGitHubAccess.OwnApp);
    }

    [Fact]
    public async Task HandingAProjectToAnSshTargetAgain_KeepsTheChoiceMadeThere()
    {
        var shipped = "";
        var ssh = new Mock<ISshCommandRunner>();
        ssh.Setup(x => x.RunAsync(It.IsAny<RemoteHostConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteHostConfig _, string command, CancellationToken _) => new SshCommandResult
            {
                // Everything after the file is in place fails, which ends the handoff.
                ExitCode = shipped.Length > 0 ? 1 : 0,
                StdOut = command.StartsWith("cat ", StringComparison.Ordinal)
                    ? """{"registrations":[{"id":"old","owner":"acme","project":"line","server":"https://agentics.test","threadGitHubAccess":"own-app"}]}""" : "",
            });
        ssh.Setup(x => x.ScpAsync(It.IsAny<RemoteHostConfig>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteHostConfig _, string file, string _, bool _, CancellationToken _) =>
            {
                shipped = File.ReadAllText(file);
                return new SshCommandResult { ExitCode = 0 };
            });
        var http = new Mock<IHttpClientFactory>();
        http.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new ServerWithNoRunners()));
        var handoff = new AgenticsRunnerSshHandoffService(ssh.Object, Mock.Of<ISshKeyStore>(), http.Object, FakeSecretResolver.Empty, Mock.Of<ISecretStore>());

        await handoff.HandoffAsync(new SshTarget { Host = "box.example.test", Username = "runner", Port = 22, KeyPath = "/nowhere/key" },
            "acme", "line", "https://agentics.test", "box");

        shipped.Should().Contain("\"new\"").And.NotContain("\"old\"").And.Contain("\"own-app\"");
    }

    private sealed class ServerWithNoRunners : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get ? "[]" : """{"id":"new","name":"box","token":"t"}""", Encoding.UTF8, "application/json"),
        });
    }

    private static (int Exit, string Output) RunCommand(IAgenticsRunnerConfigurationService store, params string[] args)
    {
        var console = new TestConsole();
        console.Profile.Width = 400;
        var resolver = new Mock<ITypeResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<Type>())).Returns((Type? type) =>
            type == typeof(AgenticsRunnerGitHubAccessCommand) ? new AgenticsRunnerGitHubAccessCommand(store, console)
            : type is { IsClass: true, IsAbstract: false } && type.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(type) : null);
        var registrar = new Mock<ITypeRegistrar>();
        registrar.Setup(r => r.Build()).Returns(resolver.Object);
        var app = new CommandApp<AgenticsRunnerGitHubAccessCommand>(registrar.Object);
        app.Configure(c => c.ConfigureConsole(console));
        return (app.Run(args), console.Output);
    }

    [Fact]
    public async Task TheCommand_ShowsTheChoice_ChangesIt_AndRefusesWhatItDoesNotKnow()
    {
        var store = NewStore();
        await store.AddRegistrationAsync(_registration);
        var name = $"acme/{_registration.Project}";
        async Task<string?> SavedAsync() => (await store.ListRegistrationsAsync())[0].ThreadGitHubAccess;

        RunCommand(store).Output.Should().Contain(name).And.Contain("shared").And.NotContain("restart");
        (await SavedAsync()).Should().BeNull();

        var (exit, output) = RunCommand(store, name, "--use", "Own-App");
        exit.Should().Be(0);
        output.Should().Contain("own-app").And.Contain("--restart");
        (await SavedAsync()).Should().Be("own-app");

        RunCommand(store, name, "--use", "mine").Exit.Should().Be(1);
        RunCommand(store, "--use", "shared").Exit.Should().Be(1);
        RunCommand(store, "acme/another", "--use", "shared").Exit.Should().Be(1);
        (await SavedAsync()).Should().Be("own-app");
    }
}
