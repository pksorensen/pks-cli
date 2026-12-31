using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Moq;
using PKS.CLI.Tests.Security;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Runner.ChangeRequests;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class ChangeRequestMonitorTests
{
    private const string Url = "https://github.com/Acme/Widgets/pull/17";
    private const string Token = "ghu_do-not-print-me";

    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<(HttpMethod Method, Uri Url, string? Bearer, string Body)> Requests = [];
        public volatile bool HasPosted;
        public HttpStatusCode PostStatus = HttpStatusCode.OK;
        public string Due = $$"""{"changeRequests":[{"url":"{{Url}}"}]}""";
        public HttpStatusCode PlatformStatus = HttpStatusCode.OK;
        public Queue<string> GitHub = new();
        public Func<HttpResponseMessage>? GitHubResponse;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.Parameter, body));
            if (request.RequestUri!.Host == "api.github.com")
                return GitHubResponse?.Invoke() ?? Json(GitHub.Dequeue());
            if (request.Method == HttpMethod.Get) return Json(Due, PlatformStatus);
            HasPosted = true;
            return Json("{}", PostStatus);
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        public IEnumerable<string> ToGitHub => Requests.Where(r => r.Url.Host == "api.github.com").Select(r => r.Body);
        public JsonNode Posted => JsonNode.Parse(Requests.Last(r => r.Method == HttpMethod.Post && r.Url.Host == "agentics.test").Body)!;
    }

    private readonly FakeHttp _http = new();
    private readonly List<string> _log = [];
    private readonly Mock<IGitHubAuthenticationService> _auth = new();

    private static AgenticsRunnerRegistration Registration(params string[] profile) => new()
    {
        Id = "runner-1",
        Name = "test",
        Token = "rnt_tok",
        Owner = "acme",
        Project = "widgets",
        Server = "https://agentics.test",
        Profile = profile.Length == 0 ? null : new RunnerProfile { Capabilities = [.. profile] },
    };

    private void SignIn(DateTime? expiresAt = null, string refresh = "") => _auth.Setup(a => a.GetStoredTokenAsync(It.IsAny<string?>()))
        .ReturnsAsync(new GitHubStoredToken
        {
            AccessToken = SecretValue.From(Token),
            RefreshToken = SecretValue.From(refresh),
            IsValid = true,
            ExpiresAt = expiresAt,
        });

    private GitHubChangeRequestReader Reader(IRepositoryTokens? app = null) => new(_http, new GitHubReadCredential(_auth.Object, app));

    private ChangeRequestMonitor Monitor(string? repository = "https://github.com/acme/widgets.git", IRepositoryTokens? app = null) =>
        new([Reader(app)], _http, Registration(), repository, () => Task.FromResult<string?>(null), _log.Add);

    private Task<ChangeRequestAnswer> ReadAsync(IRepositoryTokens? app = null) =>
        Reader(app).ReadAsync(ChangeRequestAddress.Parse(Url)!, CancellationToken.None);

    private static string PullRequest(string checks = "", string fields = "", string rollup = "", string? next = null)
    {
        var node = JsonNode.Parse("""
            {"state":"OPEN","isDraft":false,"mergeable":"MERGEABLE","mergeStateStatus":"CLEAN","reviewDecision":null,
             "headRefOid":"abc123","headRefName":"fix","baseRefName":"main","mergedAt":null,"mergedBy":null,
             "changedFiles":3,"additions":10,"deletions":4}
            """)!.AsObject();
        if (fields != "")
            foreach (var (key, value) in JsonNode.Parse(fields)!.AsObject()) node[key] = value?.DeepClone();
        if (rollup == "")
            rollup = $$$"""{"contexts":{"pageInfo":{"hasNextPage":{{{(next == null ? "false" : "true")}}},"endCursor":"{{{next}}}"},"nodes":[{{{checks}}}]}}""";
        node["commits"] = JsonNode.Parse("""{"totalCount":2,"nodes":[{"commit":{"statusCheckRollup":ROLLUP}}]}""".Replace("ROLLUP", rollup));
        return new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["pullRequest"] = node } } }.ToJsonString();
    }

    private static string Run(string name, string status, string? conclusion = null, string? started = null, bool required = false,
        string? workflow = "CI", string app = "github-actions") =>
        JsonSerializer.Serialize(new
        {
            __typename = "CheckRun",
            name,
            status,
            conclusion,
            startedAt = started,
            completedAt = (string?)null,
            isRequired = required,
            checkSuite = new { workflowRun = workflow == null ? null : new { workflow = new { name = workflow } }, app = new { slug = app } },
        });

    private static string Status(string context, string state, string created) =>
        JsonSerializer.Serialize(new { __typename = "StatusContext", context, state, createdAt = created, isRequired = false });

    // ── The reader ──

    [Fact]
    public async Task Reader_GivesTheWholeReport()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(
            Run("build", "COMPLETED", "SUCCESS", "2026-12-31T10:00:00Z", required: true),
            """{"state":"MERGED","mergedBy":{"login":"someone"},"mergedAt":"2026-12-31T11:00:00Z","reviewDecision":"REVIEW_REQUIRED"}"""));

        var report = (await ReadAsync()).Report!;

        report.Should().BeEquivalentTo(new ChangeRequestReport(
            Url, "merged", false, "abc123", "fix", "main", "someone", DateTimeOffset.Parse("2026-12-31T11:00:00Z"), "clean", "none", true,
            [new("build", "passed", true, DateTimeOffset.Parse("2026-12-31T10:00:00Z"))], new(3, 10, 4, 2)));
        _http.Requests.Single().Bearer.Should().Be(Token);
    }

    [Theory]
    [InlineData("MERGEABLE", "CLEAN", "clean")]
    [InlineData("MERGEABLE", "UNSTABLE", "clean")]
    [InlineData("MERGEABLE", "BEHIND", "behind")]
    [InlineData("MERGEABLE", "BLOCKED", "blocked")]
    [InlineData("MERGEABLE", "UNKNOWN", "unknown")]
    [InlineData("MERGEABLE", "DIRTY", "unknown")]
    [InlineData("CONFLICTING", "DIRTY", "conflicts")]
    [InlineData("UNKNOWN", "UNKNOWN", "unknown")]
    [InlineData("UNKNOWN", "DIRTY", "unknown")]
    public async Task Reader_SaysConflictsOnlyWhenGitHubIsSure(string mergeable, string state, string expected)
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(fields: $$"""{"mergeable":"{{mergeable}}","mergeStateStatus":"{{state}}"}"""));
        (await ReadAsync()).Report!.Merge.Should().Be(expected);
    }

    [Theory]
    [InlineData("COMPLETED", "NEUTRAL", "passed")]
    [InlineData("COMPLETED", "SKIPPED", "skipped")]
    [InlineData("COMPLETED", "CANCELLED", "failed")]
    [InlineData("COMPLETED", "TIMED_OUT", "failed")]
    [InlineData("COMPLETED", "ACTION_REQUIRED", "failed")]
    [InlineData("COMPLETED", "STARTUP_FAILURE", "failed")]
    [InlineData("IN_PROGRESS", null, "running")]
    [InlineData("QUEUED", null, "waiting")]
    public async Task Reader_MapsCheckRuns(string status, string? conclusion, string expected)
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(Run("build", status, conclusion)));
        (await ReadAsync()).Report!.Checks.Single().Result.Should().Be(expected);
    }

    [Fact]
    public async Task Reader_CountsTheNewestOfTheSameName()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(string.Join(",",
            Run("build", "COMPLETED", "SUCCESS", "2026-12-31T12:00:00Z"),
            Run("build", "COMPLETED", "FAILURE", "2026-12-31T10:00:00Z", required: true),
            Run("deploy", "QUEUED"),
            Run("deploy", "COMPLETED", "FAILURE", "2026-12-31T10:00:00Z"),
            Run("lint", "COMPLETED", "SUCCESS", "2026-12-31T10:00:00Z"),
            Status("lint", "ERROR", "2026-12-31T11:00:00Z"),
            Status("lint", "EXPECTED", "2026-12-31T12:00:00Z"))));

        (await ReadAsync()).Report!.Checks.Select(c => (c.Name, c.Result, c.Required)).Should()
            .Equal(("build", "passed", true), ("deploy", "waiting", false), ("lint", "failed", false));
    }

    [Fact]
    public async Task Reader_KeepsTheSameNameFromTwoWorkflowsApart()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(string.Join(",",
            Run("build", "COMPLETED", "FAILURE", "2026-12-31T10:00:00Z", required: true),
            Run("build", "COMPLETED", "SUCCESS", "2026-12-31T12:00:00Z", workflow: "Docs"),
            Run("build", "COMPLETED", "SUCCESS", "2026-12-31T12:00:00Z", workflow: null, app: "other-ci"),
            Status("build", "PENDING", "2026-12-31T13:00:00Z"),
            Run("lint", "COMPLETED", "SUCCESS", "2026-12-31T10:00:00Z", workflow: "Docs"))));

        (await ReadAsync()).Report!.Checks.Select(c => (c.Name, c.Result, c.Required)).Should().Equal(
            ("CI / build", "failed", true), ("Docs / build", "passed", false), ("other-ci / build", "passed", false),
            ("build", "running", false), ("lint", "passed", false));
        _http.ToGitHub.Single().Should().Contain("workflow { name }").And.Contain("app { slug }");
    }

    [Fact]
    public async Task Reader_CountsTheNewestRunOfEachWorkflow()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(string.Join(",",
            Run("build", "COMPLETED", "FAILURE", "2026-12-31T10:00:00Z"),
            Run("build", "COMPLETED", "FAILURE", "2026-12-31T10:00:00Z", workflow: "Docs"),
            Run("build", "COMPLETED", "SUCCESS", "2026-12-31T11:00:00Z"),
            Run("build", "QUEUED", workflow: "Docs"))));

        (await ReadAsync()).Report!.Checks.Select(c => (c.Name, c.Result)).Should()
            .Equal(("CI / build", "passed"), ("Docs / build", "waiting"));
    }

    [Fact]
    public async Task Reader_ReadsEveryPage_AndGivesNoReportWhenItCannot()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(Run("a", "COMPLETED", "SUCCESS"), next: "c1"));
        _http.GitHub.Enqueue(PullRequest(Run("b", "COMPLETED", "FAILURE")));
        (await ReadAsync()).Report!.Checks.Select(c => c.Result).Should().Equal("passed", "failed");
        _http.ToGitHub.Last().Should().Contain("\"after\":\"c1\"");

        for (var i = 0; i < 3; i++) _http.GitHub.Enqueue(PullRequest(next: "more"));
        (await ReadAsync()).Should().Be(ChangeRequestAnswer.Failed("error"));
    }

    [Theory]
    [InlineData("""[{"type":"FORBIDDEN","path":["repository","pullRequest","commits"]}]""", "no-access")]
    [InlineData("""[{"type":"NOT_FOUND","path":["repository"]}]""", "no-access")]
    [InlineData("""[{"type":"NOT_FOUND","path":["repository","pullRequest"]}]""", "not-found")]
    [InlineData("""[{"type":"RATE_LIMITED"}]""", "error")]
    public async Task Reader_NeverReportsAroundAnError(string errors, string expected)
    {
        SignIn();
        var answer = JsonNode.Parse(PullRequest(rollup: "null"))!;
        answer["errors"] = JsonNode.Parse(errors);
        _http.GitHub.Enqueue(answer.ToJsonString());
        (await ReadAsync()).Should().Be(ChangeRequestAnswer.Failed(expected));
    }

    [Fact]
    public async Task Reader_ARepositoryWithoutChecksIsNotAnError()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(rollup: "null"));
        (await ReadAsync()).Report!.Checks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, "no-access")]
    [InlineData(HttpStatusCode.Forbidden, false, "no-access")]
    [InlineData(HttpStatusCode.Forbidden, true, "error")]
    [InlineData(HttpStatusCode.BadGateway, false, "error")]
    public async Task Reader_TellsNoAccessFromTrouble(HttpStatusCode status, bool rateLimited, string expected)
    {
        SignIn();
        _http.GitHubResponse = () =>
        {
            var response = FakeHttp.Json("{}", status);
            if (rateLimited) response.Headers.Add("x-ratelimit-remaining", "0");
            return response;
        };
        (await ReadAsync()).Should().Be(ChangeRequestAnswer.Failed(expected));
    }

    // ── The credential ──

    [Fact]
    public async Task Credential_IsRefreshedOnce_AndNeverAnExpiredOne()
    {
        SignIn(DateTime.UtcNow.AddMinutes(-1), refresh: "ghr_x");
        _auth.Setup(a => a.RefreshTokenAsync(It.IsAny<string?>())).ReturnsAsync((GitHubStoredToken?)null);
        (await Monitor().CanReadAsync()).Should().BeTrue();
        (await ReadAsync()).Should().Be(ChangeRequestAnswer.Failed("no-access"));
        _http.Requests.Should().BeEmpty();

        SignIn(DateTime.UtcNow.AddMinutes(-1));
        (await Monitor().CanReadAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Credential_OfAnAppIsUsedInsteadOfTheOperators()
    {
        SignIn();
        var app = new Mock<IRepositoryTokens>();
        app.Setup(a => a.GetInstallationTokenAsync("Acme", "Widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InstallationToken("ghs_app", DateTimeOffset.UtcNow.AddHours(1)));
        _http.GitHub.Enqueue(PullRequest());
        (await ReadAsync(app.Object)).Report.Should().NotBeNull();
        _http.Requests.Single().Bearer.Should().Be("ghs_app");

        app.Setup(a => a.GetInstallationTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GitHubAppNotInstalledException("Acme", "Widgets", "https://github.com/apps/x"));
        (await ReadAsync(app.Object)).Should().Be(ChangeRequestAnswer.Failed("no-access"));
    }

    // ── The loop ──

    [Fact]
    public async Task Round_AsksReadsAndReports()
    {
        SignIn();
        _http.GitHub.Enqueue(PullRequest(Run("build", "IN_PROGRESS", started: "2026-12-31T10:00:00Z")));

        (await Monitor().RunOnceAsync(CancellationToken.None)).Should().BeTrue();

        _http.Requests[0].Url.ToString().Should().Be("https://agentics.test/api/owners/acme/projects/widgets/runners/change-requests");
        _http.Requests[0].Bearer.Should().Be("rnt_tok");
        var report = _http.Posted["reports"]![0]!;
        report["url"]!.GetValue<string>().Should().Be(Url);
        report["checks"]![0]!["result"]!.GetValue<string>().Should().Be("running");
        report.AsObject().ContainsKey("mergedBy").Should().BeFalse();
        _http.Requests.Last().Bearer.Should().Be("rnt_tok");
    }

    [Theory]
    [InlineData("https://evil.test/acme/widgets/pull/17")]
    [InlineData("https://github.com/acme/other/pull/17")]
    [InlineData("https://github.com@evil.test/acme/widgets/pull/17")]
    [InlineData("http://github.com/acme/widgets/pull/17")]
    public async Task Round_NeverReadsOutsideTheProjectsRepository(string url)
    {
        SignIn();
        _http.Due = $$"""{"changeRequests":[{"url":"{{url}}"}]}""";
        await Monitor().RunOnceAsync(CancellationToken.None);
        _http.ToGitHub.Should().BeEmpty();
        _http.Posted["failures"]![0]!["reason"]!.GetValue<string>().Should().Be("error");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://git.example.test/acme/widgets.git")]
    public async Task Round_IsSilentWhenNoReaderCoversTheProject(string? repository)
    {
        SignIn();
        (await Monitor(repository).RunOnceAsync(CancellationToken.None)).Should().BeTrue();
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Round_AnOlderPlatformIsNotAnError()
    {
        SignIn();
        _http.PlatformStatus = HttpStatusCode.NotFound;
        (await Monitor().RunOnceAsync(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Round_ARefusedReportDoesNotStopTheOthers()
    {
        SignIn();
        _http.Due = $$"""{"changeRequests":[{"url":"{{Url}}"},{"url":"{{Url}}8"}]}""";
        _http.PostStatus = HttpStatusCode.Forbidden;
        var monitor = Monitor();
        for (var i = 0; i < 4; i++) _http.GitHub.Enqueue(PullRequest());
        await monitor.RunOnceAsync(CancellationToken.None);
        await monitor.RunOnceAsync(CancellationToken.None);
        _http.ToGitHub.Should().HaveCount(4);
        _log.Should().HaveCount(2);

        _http.GitHub.Enqueue(PullRequest());
        _http.PostStatus = HttpStatusCode.BadGateway;
        await monitor.Invoking(m => m.RunOnceAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Loop_SurvivesErrors_StopsWhenAsked_AndNeverPrintsTheToken()
    {
        SignIn();
        _http.GitHubResponse = () => throw new HttpRequestException($"refused {Token}");
        _http.PlatformStatus = HttpStatusCode.OK;
        using var stop = new CancellationTokenSource();
        var loop = Monitor().RunAsync(stop.Token);
        for (var i = 0; i < 100 && _log.Count == 0; i++) await Task.Delay(50);
        SpinWait.SpinUntil(() => _http.HasPosted, TimeSpan.FromSeconds(5)).Should().BeTrue();
        _http.Posted["failures"]![0]!["reason"]!.GetValue<string>().Should().Be("error");
        loop.IsCompleted.Should().BeFalse();
        stop.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        _log.Should().ContainSingle().Which.Should().NotContain(Token);

        _http.PlatformStatus = HttpStatusCode.InternalServerError;
        await Monitor().Invoking(m => m.RunOnceAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("https://github.com/Acme/Widgets")]
    [InlineData("https://x:y@github.com/acme/widgets.git/")]
    [InlineData("git@github.com:acme/widgets.git")]
    [InlineData("ssh://git@github.com:22/acme/widgets")]
    [InlineData("acme/widgets")]
    public void Repository_IsReadFromEveryWayToWriteIt(string address) =>
        RepositoryAddress.Parse(address)!.IsSameAs(new("github.com", "acme", "widgets")).Should().BeTrue();

    // ── The capability ──

    [Fact]
    public async Task Monitor_IsOffWhenTheProfileLeavesOutGitPush()
    {
        SignIn();
        const string repository = "https://github.com/acme/widgets";
        Command().CreateChangeRequestMonitor(Registration("alp_operator"), repository).Should().BeNull();
        foreach (var registration in new[] { Registration(), Registration("alp_operator", "git:push") })
            (await Command().CreateChangeRequestMonitor(registration, repository)!.CanReadAsync()).Should().BeTrue();
        _auth.Reset();
        (await Command().CreateChangeRequestMonitor(Registration(), repository)!.CanReadAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Capability_IsAnnouncedWithACredential_AlsoForAnOlderProfile()
    {
        SignIn();
        var command = Command();
        (await CapabilitiesAsync(command)).Should().NotContain("pr-monitor:v1");
        command.ChangeRequests = Monitor();
        (await CapabilitiesAsync(command)).Should().Contain("pr-monitor:v1");
        _auth.Reset();
        (await CapabilitiesAsync(command)).Should().NotContain("pr-monitor:v1");
    }

    private static Task<List<string>> CapabilitiesAsync(AgenticsRunnerRunCommand command) =>
        command.ComputeCapabilitiesAsync(true, "http://localhost:1/v1", "gpt-5.5", CancellationToken.None, ["alp_operator", "git:push"]);

    private AgenticsRunnerRunCommand Command()
    {
        var foundry = new Mock<IAzureFoundryAuthService>().Object;
        return new AgenticsRunnerRunCommand(
            new Mock<IAgenticsRunnerConfigurationService>().Object, new Mock<IDevcontainerSpawnerService>().Object, _http,
            _auth.Object, foundry, new AzureFoundryAuthConfig(),
            new AgentChatProviderFactory(new Mock<IConfigurationService>().Object, new HttpClient(), FakeSecretResolver.Empty, foundry),
            new Spectre.Console.Testing.TestConsole(), new Mock<IRunnerExecutionCapabilityProbe>().Object);
    }
}
