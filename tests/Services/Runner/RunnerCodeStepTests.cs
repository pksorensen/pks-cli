using PKS.CLI.Tests.Security;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.AgenticsProxy;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// code_step jobs (AgenticsRunnerRunCommand.CodeStep.cs): capability gating, the
/// <c>codeStepPayload</c> wire contract, the exit-code → conclusion/logs mapping, and the
/// AGENTICS_* export lines shared with start.sh.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class RunnerCodeStepTests : IDisposable
{
    private static AgenticsRunnerRunCommand CreateCommand(bool dockerAvailable, HttpMessageHandler? platform = null, int maxCodeSteps = 3,
        IDevcontainerSpawnerService? spawner = null, string? foundryResource = null, string? modelProjects = null)
    {
        var probe = new Mock<IRunnerExecutionCapabilityProbe>();
        probe.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunnerExecutionCapabilityStatus(dockerAvailable, dockerAvailable ? "ok" : "Docker is not available"));
        var githubAuth = new Mock<IGitHubAuthenticationService>();
        githubAuth.Setup(x => x.IsAuthenticatedAsync(It.IsAny<string?>())).ReturnsAsync(true);
        var foundryAuthService = new Mock<IAzureFoundryAuthService>();
        foundryAuthService.Setup(x => x.IsAuthenticatedAsync()).ReturnsAsync(foundryResource is not null);
        foundryAuthService.Setup(x => x.GetStoredCredentialsAsync())
            .ReturnsAsync(foundryResource is null ? null : new FoundryStoredCredentials { SelectedResourceName = foundryResource });
        var chatProviderFactory = new AgentChatProviderFactory(
            new Mock<IConfigurationService>().Object, new HttpClient(), FakeSecretResolver.Empty, foundryAuthService.Object);

        var http = new Mock<IHttpClientFactory>();
        http.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => platform is null ? new HttpClient() : new HttpClient(platform, disposeHandler: false));

        return new AgenticsRunnerRunCommand(
            new Mock<IAgenticsRunnerConfigurationService>().Object,
            spawner ?? new Mock<IDevcontainerSpawnerService>().Object,
            http.Object,
            githubAuth.Object,
            foundryAuthService.Object,
            new AzureFoundryAuthConfig(),
            chatProviderFactory,
            new Spectre.Console.Testing.TestConsole(),
            probe.Object)
        {
            CodeSteps = new ThreadTurnSlots(maxCodeSteps),
            CodeStepModelProjects = modelProjects,
            McpTaskDefaultConfigPathOverride = Path.Combine(Path.GetTempPath(), $"no-mcp-{Guid.NewGuid():N}.json"),
        };
    }

    private static Task<List<string>> Caps(AgenticsRunnerRunCommand command, bool inProcess, List<string>? profile = null, bool spawnEnabled = true)
        => command.ComputeCapabilitiesAsync(inProcess, "http://localhost:11434/v1", "gpt-5.5", CancellationToken.None,
            capabilityOverride: profile, spawnEnabled: spawnEnabled);

    // ── capability gating ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CodeStep_IsAdvertised_ExactlyWhenAlpOperatorIs_InSpawnMode(bool dockerAvailable, bool spawnEnabled)
    {
        var caps = await Caps(CreateCommand(dockerAvailable), inProcess: false, spawnEnabled: spawnEnabled);

        caps.Contains("code-step:v1").Should().Be(caps.Contains("alp_operator"));
        caps.Contains("code-step:v1").Should().Be(dockerAvailable && spawnEnabled);
    }

    [Fact]
    public async Task CodeStep_IsNotAdvertised_InProcess_EvenThoughAlpOperatorIs()
    {
        // --inprocess has no job container to run the step in.
        var caps = await Caps(CreateCommand(dockerAvailable: true), inProcess: true);

        caps.Should().Contain("alp_operator");
        caps.Should().NotContain("code-step:v1");
    }

    [Fact]
    public async Task CodeStep_SurvivesAProfileSavedBeforeItExisted_ThatListsAlpOperator()
    {
        var caps = await Caps(CreateCommand(dockerAvailable: true), inProcess: false,
            profile: new List<string> { "alp_operator", "git:push" });

        caps.Should().Contain("alp_operator").And.Contain("code-step:v1");
        caps.Should().NotContain("chat-session:v1");
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task ThreadTurns_IsAdvertised_OnlyWhereATaskHasItsOwnContainer(bool dockerAvailable, bool inProcess, bool expected)
    {
        var caps = await Caps(CreateCommand(dockerAvailable), inProcess, profile: new List<string> { "alp_operator" });

        caps.Contains("thread-turns:v1").Should().Be(expected);
    }

    [Fact]
    public async Task CodeStep_IsNarrowedAway_ByAProfileWithoutAlpOperatorOrCodeStep()
    {
        var caps = await Caps(CreateCommand(dockerAvailable: true), inProcess: false,
            profile: new List<string> { "chat-llm:v1" });

        caps.Should().NotContain("code-step:v1");
    }

    [Fact]
    public async Task CodeStep_ListedExplicitlyInProfile_IsKept()
    {
        var caps = await Caps(CreateCommand(dockerAvailable: true), inProcess: false,
            profile: new List<string> { "code-step:v1" });

        caps.Should().Equal("code-step:v1", "job-token:v1");
    }

    // ── wire contract ────────────────────────────────────────────────────────────────────

    [Fact]
    public void AgentDefinition_WithCodeStepPayload_Deserializes()
    {
        const string json = """
            {
              "jobType": "code_step",
              "repository": "https://github.com/acme/line.git",
              "branch": "main",
              "taskId": "t1", "assemblyLineId": "al1", "columnId": "c1",
              "needs": ["code-step:v1"],
              "codeStepPayload": { "command": "./watch.sh --once", "timeoutMs": 90000 }
            }
            """;

        var (jobType, payload) = AgenticsRunnerRunCommand.ParseCodeStepAgentDefinition(json);

        jobType.Should().Be("code_step");
        payload.Should().NotBeNull();
        payload!.Command.Should().Be("./watch.sh --once");
        payload.TimeoutMs.Should().Be(90000);
    }

    [Fact]
    public void AgentDefinition_WithoutTimeout_UsesTenMinuteDefault()
    {
        var (_, payload) = AgenticsRunnerRunCommand.ParseCodeStepAgentDefinition(
            """{"jobType":"code_step","codeStepPayload":{"command":"true"}}""");

        payload!.TimeoutMs.Should().BeNull();
        AgenticsRunnerRunCommand.CodeStepTimeoutSeconds(payload.TimeoutMs).Should().Be(600);
        AgenticsRunnerRunCommand.CodeStepTimeoutSeconds(1500).Should().Be(2);
        AgenticsRunnerRunCommand.CodeStepTimeoutSeconds(0).Should().Be(600);
    }

    // ── conclusion + logs ────────────────────────────────────────────────────────────────

    [Fact]
    public void ExitZero_IsSuccess_WithExitLineFirst()
    {
        var (conclusion, logs) = AgenticsRunnerRunCommand.FormatCodeStepCompletion(0, "checked 12 domains\n");

        conclusion.Should().Be("success");
        logs.Should().Be("exit 0\nchecked 12 domains");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(127)]
    public void NonZeroExit_IsFailure(int exitCode)
    {
        var (conclusion, logs) = AgenticsRunnerRunCommand.FormatCodeStepCompletion(exitCode, "boom");

        conclusion.Should().Be("failure");
        logs.Should().StartWith($"exit {exitCode}\n").And.EndWith("boom");
    }

    [Fact]
    public void Timeout_IsFailure_AndSaysSo()
    {
        var (conclusion, logs) = AgenticsRunnerRunCommand.FormatCodeStepCompletion(124, "partial", timedOut: true, timeoutSeconds: 600);

        conclusion.Should().Be("failure");
        logs.Should().Be("exit 124\ntimed out after 600s\npartial");
    }

    [Theory]
    [InlineData(124, 600, true)]
    [InlineData(137, 610, true)]
    [InlineData(137, 2, false)]   // OOM-killed early: a failure, not a timeout
    [InlineData(124, 5, false)]   // the script's own exit 124
    [InlineData(1, 600, false)]
    public void Timeout_IsOnlyReported_WhenTheLimitWasActuallyReached(int exitCode, int elapsedSeconds, bool expected)
    {
        AgenticsRunnerRunCommand.IsCodeStepTimeout(exitCode, TimeSpan.FromSeconds(elapsedSeconds), 600).Should().Be(expected);
    }

    [Fact]
    public void SpawnError_IsFailure_EvenWithoutAnExitCode()
    {
        var (conclusion, logs) = AgenticsRunnerRunCommand.FormatCodeStepCompletion(-1, null, error: "devcontainer spawn failed: no docker");

        conclusion.Should().Be("failure");
        logs.Should().Be("exit -1\ndevcontainer spawn failed: no docker");
    }

    [Fact]
    public void LongOutput_KeepsTheTail_AndTheExitLine_WithinTheCap()
    {
        var output = new string('a', 10_000) + "THE-END";

        var (_, logs) = AgenticsRunnerRunCommand.FormatCodeStepCompletion(3, output);

        logs.Length.Should().Be(AgenticsRunnerRunCommand.CodeStepLogsMaxChars);
        logs.Should().StartWith("exit 3\n").And.EndWith("THE-END");
    }

    // ── shared environment ───────────────────────────────────────────────────────────────

    private static AgenticsRunnerRegistration Registration() => new()
    {
        Id = "r1",
        Name = "runner",
        Token = "run'tok",
        Owner = "acme",
        Project = "line",
    };

    [Fact]
    public void JobAgenticsExportLines_PinTheStartShLines()
    {
        var lines = AgenticsRunnerRunCommand.BuildJobAgenticsExportLines(
            Registration(), "job-123", "jt", null, "172.17.0.1:3000", operatorServerUrl: null,
            new Uri("https://agentics.example:8443/"));

        lines.Should().Equal(
            "export AGENTICS_SERVER=172.17.0.1:3000",
            "export AGENTIC_SERVER=172.17.0.1:3000",
            "export AGENTICS_PROJECT=acme/line",
            "export AGENTICS_JOB_ID=job-123",
            "export PKS_TOKEN='jt'",
            "export AGENTICS_TOKEN='run'\\''tok'",
            "export AGENTICS_OWNER='acme'",
            "export AGENTICS_PROJECT_NAME='line'",
            "export AGENTICS_BASE_URL='https://agentics.example:8443'");
    }

    [Fact]
    public void JobAgenticsExportLines_OmitPksToken_WhenNoJobTokenWasMinted()
    {
        var lines = AgenticsRunnerRunCommand.BuildJobAgenticsExportLines(
            Registration(), "job-123", null, null, "h:1", null, new Uri("https://agentics.example/"));

        lines.Should().NotContain(l => l.StartsWith("export PKS_TOKEN"));
        lines.Should().Contain("export AGENTICS_BASE_URL='https://agentics.example'");
    }

    [Fact]
    public void CodeStepScript_ExportsEnv_CdsIntoCheckout_AndRunsCommandInLoginShell()
    {
        var script = AgenticsRunnerRunCommand.BuildCodeStepScript(
            new[] { "export AGENTICS_JOB_ID=j" }, "/workspaces/line", "echo 'hi' && ./watch.sh");

        script.Should().StartWith("#!/bin/bash\n");
        script.Should().NotContain("echo $$");
        script.Should().Contain("export AGENTICS_JOB_ID=j\n");
        script.Should().Contain("cd '/workspaces/line' || exit 1\n");
        script.Should().EndWith("exec bash -lc 'echo '\\''hi'\\'' && ./watch.sh'\n");
        script.IndexOf("export AGENTICS_JOB_ID").Should().BeLessThan(script.IndexOf("cd '/workspaces/line'"));
    }

    [Fact]
    public void CodeStepScript_RecordsItsPid_BeforeExec()
    {
        var script = AgenticsRunnerRunCommand.BuildCodeStepScript(
            Array.Empty<string>(), "/workspaces/line", "true", pidFile: "/home/node/.code-step-jobs/j/pid");

        script.Should().Contain("echo $$ > '/home/node/.code-step-jobs/j/pid'\n");
        script.IndexOf("echo $$").Should().BeLessThan(script.IndexOf("exec bash -lc"));
    }

    [Fact]
    public void LineFiles_ScriptsAreExecutable_SpecsAreNot_AndNothingClimbsOut()
    {
        var files = AgenticsRunnerRunCommand.LineFilesToMaterialize(new Dictionary<string, string>
        {
            [".agentics/scripts/watch.sh"] = "#!/usr/bin/env bash\n",
            ["/.agentics/specs/contract.md"] = "# c",
            [".agentics/../../etc/passwd"] = "x",
            ["..\\evil"] = "x",
            [""] = "x",
        });

        files.Should().BeEquivalentTo(new[]
        {
            (".agentics/scripts/watch.sh", "#!/usr/bin/env bash\n", 493),
            (".agentics/specs/contract.md", "# c", 420),
        });
    }

    [Fact]
    public void LineFiles_NullIsEmpty() =>
        AgenticsRunnerRunCommand.LineFilesToMaterialize(null).Should().BeEmpty();

    // ── models ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"command":"true","models":true}""", true)]
    [InlineData("""{"command":"true","models":false}""", false)]
    [InlineData("""{"command":"true"}""", null)]
    public void Payload_ReadsModels(string payloadJson, bool? expected)
    {
        var (_, payload) = AgenticsRunnerRunCommand.ParseCodeStepAgentDefinition(
            $$"""{"jobType":"code_step","codeStepPayload":{{payloadJson}}}""");

        payload!.Models.Should().Be(expected);
    }

    private static AgenticsProxyOptions ProxyOptions(params string[] hosts) => new()
    {
        JobId = "j",
        AllowedHosts = hosts.ToDictionary(h => h, _ => new HostPolicy(), StringComparer.OrdinalIgnoreCase),
    };

    private static Task<AgenticsProxy> StartProxyAsync(AgenticsProxyOptions options, string? login = null)
    {
        var auth = new Mock<IAzureFoundryAuthService>();
        auth.Setup(x => x.GetAccessTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(login);
        return AgenticsProxy.StartAsync(options, auth.Object);
    }

    [Fact]
    public async Task Models_ExportsATokenForTheResponsesPathOnly_AndNotTheBootstrapToken()
    {
        var options = ProxyOptions("res.cognitiveservices.azure.com", "res.services.ai.azure.com", "res.openai.azure.com");
        await using var proxy = await StartProxyAsync(options);

        var lines = AgenticsRunnerRunCommand.BuildCodeStepModelExportLines(proxy, options, "acme/quiz", "acme", "quiz");

        lines.Should().HaveCount(3);
        lines[0].Should().Be("export AGENTICS_PROXY_SOCKET=/var/run/pks-agentics/proxy.sock");
        lines[1].Should().MatchRegex("^export AGENTICS_MODEL_TOKEN='[0-9A-F]{64}'$");
        lines[2].Should().Be("export AGENTICS_MODEL_HOST='res.openai.azure.com'");
        string.Join("\n", lines).Should().NotContain(options.BootstrapToken);

        var token = lines[1].Split('\'')[1];
        // 502 is past the token and the path: it stopped at the login, which this proxy does not have.
        (await PostAsync(proxy, token, "/openai/v1/responses")).Should().Be(HttpStatusCode.BadGateway);
        (await PostAsync(proxy, token, "/openai/v1/files")).Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(proxy, token, "/openai/v1/responses/resp_1")).Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(proxy, token, "/api/token")).Should().Be(HttpStatusCode.Unauthorized);
        (await PostAsync(proxy, token, "/openai/v1/responses", HttpMethod.Get)).Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Models_TokenStopsAfterItsCalls()
    {
        var options = ProxyOptions("res.openai.azure.com");
        await using var proxy = await StartProxyAsync(options);
        var token = AgenticsRunnerRunCommand.BuildCodeStepModelExportLines(proxy, options, "*", "acme", "quiz")[1].Split('\'')[1];

        for (var i = 0; i < AgenticsRunnerRunCommand.MaxCodeStepModelCalls; i++)
            (await PostAsync(proxy, token, "/openai/v1/responses")).Should().Be(HttpStatusCode.BadGateway);
        (await PostAsync(proxy, token, "/openai/v1/responses")).Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("acme/other", false)]
    [InlineData("acme", false)]
    [InlineData("acme/quiz-2", false)]
    [InlineData("other/x, Acme/Quiz", true)]
    [InlineData("*", true)]
    public async Task Models_AreOnlyForTheProjectsTheRunnersOwnerNamed(string? projects, bool allowed)
    {
        var options = ProxyOptions("res.openai.azure.com");
        await using var proxy = await StartProxyAsync(options);

        var act = () => AgenticsRunnerRunCommand.BuildCodeStepModelExportLines(proxy, options, projects, "acme", "quiz");

        if (allowed) act.Should().NotThrow();
        else act.Should().Throw<InvalidOperationException>().WithMessage("*does not allow it for acme/quiz*PKS_CODE_STEP_MODELS=acme/quiz*");
    }

    private static async Task<HttpStatusCode> PostAsync(AgenticsProxy proxy, string token, string path, HttpMethod? method = null)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, $"http://localhost:{proxy.Port}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Models_WithoutAFoundryLogin_FailsWithAReason()
    {
        var options = ProxyOptions();
        await using var proxy = await StartProxyAsync(options);

        var act = () => AgenticsRunnerRunCommand.BuildCodeStepModelExportLines(proxy, options, "*", "acme", "quiz");

        act.Should().Throw<InvalidOperationException>().WithMessage("*asks for models*no Foundry login*");
    }

    // ── identity ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Identity_ExportsTaskAndLine_AndLeavesOutWhatTheJobDoesNotHave()
    {
        AgenticsRunnerRunCommand.BuildCodeStepIdentityExportLines("task_1-a.b", "al1").Should().Equal(
            "export AGENTICS_TASK_ID='task_1-a.b'",
            "export AGENTICS_ASSEMBLY_LINE_ID='al1'");
        AgenticsRunnerRunCommand.BuildCodeStepIdentityExportLines(null, "").Should().BeEmpty();
    }

    [Theory]
    [InlineData("a'; id; '")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\n")]
    [InlineData("$(id)")]
    public void Identity_RefusesWhatIsNotAnId(string id)
    {
        var act = () => AgenticsRunnerRunCommand.BuildCodeStepIdentityExportLines(id, "al1");

        act.Should().Throw<InvalidOperationException>().WithMessage("AGENTICS_TASK_ID*").Which.Message.Should().NotContain(id);
    }

    // ── side by side ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 1)]
    [InlineData("x", 1)]
    [InlineData("0", 1)]
    [InlineData("-1", 1)]
    [InlineData("1", 1)]
    [InlineData("5", 5)]
    [InlineData("500", 8)]
    public void MaxCodeSteps_IsBounded(string? value, int expected) =>
        AgenticsRunnerRunCommand.MaxCodeSteps(value).Should().Be(expected);

    /// <summary>A platform with a fixed queue that holds every claim until the test answers it. The claim is
    /// then refused, so a step ends there and no container is made.</summary>
    private sealed class HeldClaims(string jobsJson) : HttpMessageHandler
    {
        private readonly SemaphoreSlim _claimed = new(0);
        private readonly ConcurrentQueue<string> _jobs = new();
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string> Claims => [.. _jobs];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/runners/jobs"))
                return new(HttpStatusCode.OK) { Content = new StringContent(jobsJson, Encoding.UTF8, "application/json") };
            if (!request.RequestUri.AbsolutePath.EndsWith("/runners/generate-jitconfig"))
                return new(HttpStatusCode.InternalServerError);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            _jobs.Enqueue(body.RootElement.GetProperty("jobId").GetString()!);
            _claimed.Release();
            await Answer.Task.WaitAsync(ct);
            return new(HttpStatusCode.Conflict);
        }

        public async Task WaitForClaimsAsync(int count)
        {
            for (var i = 0; i < count; i++)
                (await _claimed.WaitAsync(TimeSpan.FromSeconds(20))).Should().BeTrue($"claim {i + 1} of {count} should arrive");
        }
    }

    private static string Step(string id, string? task) =>
        JsonSerializer.Serialize(new { id, runId = "r", needs = new[] { "code-step:v1" }, agentDefinition = new { jobType = "code_step", taskId = task } });

    private static string Agent(string id, string? task) =>
        JsonSerializer.Serialize(new { id, runId = "r", agentDefinition = new { taskId = task } });

    private static (AgenticsRunnerRunCommand Command, HeldClaims Platform, Func<Task<int>> Poll) Runner(int limit, params string[] jobs)
    {
        var platform = new HeldClaims($$"""{"jobs":[{{string.Join(",", jobs)}}]}""");
        var command = CreateCommand(dockerAvailable: true, platform, limit);
        var registration = Registration();
        registration.Server = "https://agentics.test";
        // Never started: the claims are refused before anything asks it.
        var credentials = new GitCredentialServer(new Mock<IGitHubAuthenticationService>().Object, Guid.NewGuid().ToString("n")[..8]);
        return (command, platform, () => command.PollAndDispatchOnceAsync(
            registration, new AgenticsRunnerRunCommand.Settings(), credentials, null, null, "m", false, CancellationToken.None));
    }

    private readonly List<string> _tasks = [];

    private string NewTask()
    {
        _tasks.Add($"test-{Guid.NewGuid():N}");
        return _tasks[^1];
    }

    /// <summary>A task's socket folders outlive its jobs, so they are not left on the machine that runs the tests.</summary>
    public void Dispose()
    {
        foreach (var task in _tasks)
            foreach (var kind in new[] { "agentics", "otlp" })
            {
                var folder = Path.Combine(Path.GetTempPath(), $"pks-{kind}-task-{task}");
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
    }

    private static async Task WaitUntilFreeAsync(AgenticsRunnerRunCommand command, params string[] jobs)
    {
        for (var i = 0; i < 200 && jobs.Any(command.IsRunningBesideTheLoop); i++) await Task.Delay(50);
        jobs.Any(command.IsRunningBesideTheLoop).Should().BeFalse();
    }

    [Fact]
    public async Task CodeSteps_RunSideBySide_UpToTheLimit_AndAreNotTakenTwice()
    {
        var (command, platform, poll) = Runner(3,
            Step("a", NewTask()), Step("b", NewTask()), Step("c", NewTask()), Step("d", NewTask()));

        (await poll()).Should().Be(3);
        await platform.WaitForClaimsAsync(3);
        (await poll()).Should().Be(0, "the platform still lists the jobs, and all three places are taken");

        platform.Claims.Should().BeEquivalentTo("a", "b", "c");
        // What ReportJobsLeftBehindAsync asks: without a yes, every step would be cancelled on the next poll.
        new[] { "a", "b", "c" }.Should().OnlyContain(id => command.IsRunningBesideTheLoop(id));
        command.IsRunningBesideTheLoop("d").Should().BeFalse();

        platform.Answer.SetResult();
        await WaitUntilFreeAsync(command, "a", "b", "c");
    }

    [Fact]
    public async Task CodeSteps_OfOneTask_NeverRunTogether()
    {
        var task = NewTask();
        var (command, platform, poll) = Runner(3, Step("a", task), Step("b", task));

        (await poll()).Should().Be(1);
        await platform.WaitForClaimsAsync(1);
        (await poll()).Should().Be(0);
        platform.Claims.Should().Equal("a");

        platform.Answer.SetResult();
        await WaitUntilFreeAsync(command, "a");
    }

    [Fact]
    public async Task CodeSteps_WithoutATask_ShareTheProjectsContainer_AndRunOneAtATime()
    {
        var (command, platform, poll) = Runner(3, Step("a", null), Step("b", null));

        (await poll()).Should().Be(1);
        await platform.WaitForClaimsAsync(1);
        platform.Claims.Should().Equal("a");

        platform.Answer.SetResult();
        await WaitUntilFreeAsync(command, "a");
    }

    [Fact]
    public async Task AgentJob_WaitsForTheCodeStepOfItsOwnTask()
    {
        var task = NewTask();
        var (command, platform, poll) = Runner(3, Step("a", task), Agent("agent", task));

        (await poll()).Should().Be(1);
        await platform.WaitForClaimsAsync(1);
        await poll();
        platform.Claims.Should().Equal("a");

        platform.Answer.SetResult();
        await WaitUntilFreeAsync(command, "a");
    }

    [Fact]
    public async Task AgentJob_OfAnotherTask_IsTakenBesideACodeStep()
    {
        var (command, platform, poll) = Runner(3, Step("a", NewTask()), Agent("agent", NewTask()));

        var polling = poll();
        await platform.WaitForClaimsAsync(2);
        platform.Claims.Should().BeEquivalentTo("a", "agent");

        platform.Answer.SetResult();
        await polling;
        await WaitUntilFreeAsync(command, "a");
    }

    [Fact]
    public async Task ALimitOfOne_HoldsTheLoop_AsBefore()
    {
        var (command, platform, poll) = Runner(1, Step("a", NewTask()), Step("b", NewTask()), Agent("agent", NewTask()));

        var polling = poll();
        await platform.WaitForClaimsAsync(1);
        await Task.Delay(200);
        polling.IsCompleted.Should().BeFalse();

        platform.Answer.SetResult();
        (await polling).Should().Be(1);
        platform.Claims.Should().Equal("a");
        command.IsRunningBesideTheLoop("a").Should().BeFalse();
    }

    // ── the whole step, with the container played by a mock ──────────────────────────────

    private sealed class StepPlatform(string definitionJson, string? jobToken, string? alsoNeeds = null) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Patches { get; } = new();
        public ConcurrentQueue<string> Claims { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<string?> Bearers { get; } = new();

        /// <summary>Everything the job posted, in order: <c>logs:&lt;chunk&gt;</c>, <c>progress:&lt;json&gt;</c>, <c>patch:&lt;json&gt;</c>.</summary>
        public ConcurrentQueue<string> Posts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bearers.Enqueue(request.Headers.Authorization?.Parameter);
            if (request.RequestUri!.AbsolutePath.EndsWith("/generate-jitconfig")) Claims.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            if (request.Method == HttpMethod.Patch)
            {
                var patch = await request.Content!.ReadAsStringAsync(ct);
                Patches.Enqueue(patch);
                Posts.Enqueue("patch:" + patch);
            }
            else if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/logs"))
            {
                var chunk = await request.Content!.ReadAsStringAsync(ct);
                Logs.Enqueue(chunk);
                Posts.Enqueue("logs:" + chunk);
            }
            else if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/progress"))
                Posts.Enqueue("progress:" + await request.Content!.ReadAsStringAsync(ct));
            // The queue names the job only; what it runs comes with the claim.
            var json = request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/runners/jobs") => $$"""{"jobs":[{"id":"job-0123456789","runId":"r1","needs":["code-step:v1","{{alsoNeeds}}"]}]}""",
                var p when p.EndsWith("/generate-jitconfig") => "{\"runId\":\"r1\"," + (jobToken is null ? "" : $"\"jobToken\":\"{jobToken}\",") + "\"job\":{\"agentDefinition\":" + definitionJson + "}}",
                _ => "{}",
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static async Task<(string? Script, string Completion)> RunStepAsync(string definitionJson, string? foundryResource, string? modelProjects = "*")
    {
        var (script, completion, _) = await RunStepOnAsync(new StepPlatform(definitionJson, jobToken: null), foundryResource, modelProjects);
        return (script, completion);
    }

    /// <summary>The step's own exec (the one wrapped in <c>timeout</c>) writes <paramref name="stepOutput"/> and exits <paramref name="stepExit"/>.</summary>
    private static async Task<(string? Script, string Completion, string[] Posts)> RunStepWithPostsAsync(
        string definitionJson, string? foundryResource, string? modelProjects = "*", string[]? stepOutput = null, int stepExit = 0)
    {
        var platform = new StepPlatform(definitionJson, jobToken: null);
        var (script, completion, _) = await RunStepOnAsync(platform, foundryResource, modelProjects, stepOutput: stepOutput, stepExit: stepExit);
        return (script, completion, [.. platform.Posts]);
    }

    private static async Task<(string? Script, string Completion, AgenticsRunnerRunCommand Command)> RunStepOnAsync(
        StepPlatform platform, string? foundryResource = null, string? modelProjects = "*", DevcontainerSpawnResult? spawned = null,
        string[]? stepOutput = null, int stepExit = 0)
    {
        string? script = null;
        var spawner = new Mock<IDevcontainerSpawnerService>();
        spawner.Setup(x => x.SpawnLocalAsync(It.Is<DevcontainerSpawnOptions>(o => o.RefuseHostAccess), It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spawned ?? new DevcontainerSpawnResult { Success = true, ContainerId = "0123456789abcdef", RemoteUser = "node" });
        spawner.Setup(x => x.ExecInContainerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<Action<string>?>(), It.IsAny<string?>()))
            .Returns((string _, string cmd, string? _, int _, Action<string>? onOutput, string? _) =>
            {
                if (!cmd.Contains("timeout -k")) return Task.FromResult((true, "/home/node", "", 0));
                foreach (var chunk in stepOutput ?? []) onOutput?.Invoke(chunk);
                return Task.FromResult((stepExit == 0, string.Concat(stepOutput ?? []), "", stepExit));
            });
        spawner.Setup(x => x.CopyFileToContainerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string path, byte[] content, int _, CancellationToken _) => { if (path.EndsWith("/run.sh")) script = Encoding.UTF8.GetString(content); })
            .Returns(Task.CompletedTask);

        var command = CreateCommand(dockerAvailable: true, platform, maxCodeSteps: 1, spawner.Object, foundryResource, modelProjects);
        var registration = Registration();
        registration.Server = "https://agentics.test";
        // No project of that name exists, so no warm container is found on the machine that runs the tests.
        registration.Project = $"test-{Guid.NewGuid():N}";
        await command.PollAndDispatchOnceAsync(registration, new AgenticsRunnerRunCommand.Settings(),
            new GitCredentialServer(new Mock<IGitHubAuthenticationService>().Object, Guid.NewGuid().ToString("n")[..8]),
            null, null, "m", false, CancellationToken.None);

        return (script, platform.Patches.Single(p => p.Contains("\"completionReason\"")), command);
    }

    [Fact]
    public async Task Step_StreamsItsOutputToTheBuildLog_BetweenAStartAndAnEndProgressEntry()
    {
        var (_, completion, posts) = await RunStepWithPostsAsync(
            """{"jobType":"code_step","taskId":"t1","codeStepPayload":{"command":"tools/finish.sh"}}""", null,
            stepOutput: ["venter: checks 1/3\n", "venter: checks 3/3\n"], stepExit: 3);

        completion.Should().Contain("\"failure\"").And.Contain("exit 3");
        var started = Array.FindIndex(posts, p => p.StartsWith("progress:") && p.Contains("\"code_step\"") && p.Contains("running: tools/finish.sh"));
        var logs = Array.FindIndex(posts, p => p.StartsWith("logs:"));
        var ended = Array.FindIndex(posts, p => p.StartsWith("progress:") && p.Contains("\"code_step\"") && p.Contains("exit 3"));
        var concluded = Array.FindIndex(posts, p => p.StartsWith("patch:") && p.Contains("\"completionReason\""));
        started.Should().BeGreaterThanOrEqualTo(0);
        logs.Should().BeGreaterThan(started);
        ended.Should().BeGreaterThan(logs);
        concluded.Should().BeGreaterThan(ended);
        string.Concat(posts.Where(p => p.StartsWith("logs:")).Select(p => p["logs:".Length..]))
            .Should().Be("venter: checks 1/3\nventer: checks 3/3\n");
        posts.Should().NotContain(p => p.Contains("AGENTICS_"));
    }

    [Fact]
    public async Task Step_ThatNeverRan_PostsNoCodeStepProgress()
    {
        var (_, _, posts) = await RunStepWithPostsAsync(
            """{"jobType":"code_step","taskId":"t1","codeStepPayload":{"command":"./lav.sh","models":true}}""", null);

        posts.Should().NotContain(p => p.Contains("\"code_step\"")).And.NotContain(p => p.StartsWith("logs:"));
    }

    [Theory]
    [InlineData("tools/finish.sh", "running: tools/finish.sh")]
    [InlineData("  a\nb  ", "running: a b")]
    public void StartedMessage_IsTheCommandOnOneLine(string command, string expected) =>
        AgenticsRunnerRunCommand.CodeStepStartedMessage(command).Should().Be(expected);

    [Fact]
    public void StartedMessage_CutsTheCommandAt120Chars() =>
        AgenticsRunnerRunCommand.CodeStepStartedMessage(new string('x', 300))
            .Should().Be("running: " + new string('x', 120) + "…");

    [Fact]
    public void FinishedMessage_IsTheExitLine_WithTheTimeoutWhenThereIsOne()
    {
        AgenticsRunnerRunCommand.CodeStepFinishedMessage(
            AgenticsRunnerRunCommand.FormatCodeStepCompletion(0, "ok").Logs).Should().Be("exit 0");
        AgenticsRunnerRunCommand.CodeStepFinishedMessage(
            AgenticsRunnerRunCommand.FormatCodeStepCompletion(124, "x", timedOut: true, timeoutSeconds: 60).Logs)
            .Should().Be("exit 124 (timed out after 60s)");
    }

    private const string PlainStep = """{"jobType":"code_step","taskId":"t1","codeStepPayload":{"command":"./watch.sh"}}""";

    [Fact]
    [Trait("Category", "Core")]
    public async Task Step_GetsTheJobsToken_AndTheRunnerKeepsItsOwnForItsOwnCalls()
    {
        var platform = new StepPlatform(PlainStep, "rnt_job_j1_ab");
        var (script, completion, _) = await RunStepOnAsync(platform);

        completion.Should().Contain("\"success\"");
        script.Should().Contain("export AGENTICS_TOKEN='rnt_job_j1_ab'\n").And.NotContain("tok'");
        platform.Claims.Should().ContainSingle().Which.Should().Contain("\"jobToken\":true");
        platform.Bearers.Where(b => b is not null).Should().NotBeEmpty().And.OnlyContain(b => b == Registration().Token);
        platform.Patches.Concat(platform.Logs).Should().NotContain(t => t.Contains("rnt_job_"));
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task Step_OnAPlatformWithoutJobTokens_RunsWithTheRunnersToken_AsBefore()
    {
        var (script, completion, _) = await RunStepOnAsync(new StepPlatform(PlainStep, jobToken: null));

        completion.Should().Contain("\"success\"");
        script.Should().Contain("export AGENTICS_TOKEN='run'\\''tok'\n");
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task AJobThatAnswersAChat_DoesNotAskForAToken_AndKeepsTheRunners()
    {
        var platform = new StepPlatform(PlainStep, "rnt_job_j1_ab", alsoNeeds: "chat-session:v1");
        var (script, _, _) = await RunStepOnAsync(platform);

        platform.Claims.Should().ContainSingle().Which.Should().Contain("\"jobToken\":false");
        script.Should().Contain("export AGENTICS_TOKEN='run'\\''tok'\n");
    }

    [Fact]
    [Trait("Category", "Core")]
    public async Task Step_WhoseDevcontainerIsRefused_EndsWithTheReason()
    {
        var reason = DevcontainerHostAccess.Explain(["docker's socket on the host"]);
        var (script, completion, _) = await RunStepOnAsync(new StepPlatform(PlainStep, "rnt_job_j1_ab"),
            spawned: new DevcontainerSpawnResult { Success = false, Message = reason });

        script.Should().BeNull();
        completion.Should().Contain("\"failure\"").And.Contain("may not get access to the runner").And.Contain("socket on the host");
    }

    [Fact]
    public async Task Step_WithModels_GetsTheModelEnvironment_FromTheClaimedDefinition()
    {
        var (script, completion) = await RunStepAsync(
            """{"jobType":"code_step","taskId":"t1","assemblyLineId":"al1","codeStepPayload":{"command":"./lav.sh","models":true}}""", "res");

        completion.Should().Contain("\"success\"");
        script.Should().Contain("export AGENTICS_TASK_ID='t1'\n")
            .And.Contain("export AGENTICS_ASSEMBLY_LINE_ID='al1'\n")
            .And.Contain("export AGENTICS_MODEL_HOST='res.openai.azure.com'\n")
            .And.MatchRegex("export AGENTICS_MODEL_TOKEN='[0-9A-F]{64}'\n")
            .And.NotContain("AGENTICS_PROXY_TOKEN");
    }

    [Fact]
    public async Task Step_WithoutModels_GetsNoModelToken_EvenWhenTheRunnerHasALogin()
    {
        var (script, _) = await RunStepAsync(
            """{"jobType":"code_step","taskId":"t1","assemblyLineId":"al1","codeStepPayload":{"command":"./watch.sh"}}""", "res");

        script.Should().Contain("export AGENTICS_TASK_ID='t1'\n").And.NotContain("AGENTICS_MODEL_").And.NotContain("AGENTICS_PROXY_");
    }

    [Fact]
    public async Task Step_WithModels_FailsAndNeverRuns_UntilTheRunnersOwnerHasNamedTheProject()
    {
        var (script, completion) = await RunStepAsync(
            """{"jobType":"code_step","taskId":"t1","codeStepPayload":{"command":"./lav.sh","models":true}}""", "res", modelProjects: null);

        script.Should().BeNull();
        completion.Should().Contain("\"failure\"").And.Contain("PKS_CODE_STEP_MODELS");
    }

    [Fact]
    public async Task Step_WithModels_OnARunnerWithoutALogin_FailsAndNeverRuns()
    {
        var (script, completion) = await RunStepAsync(
            """{"jobType":"code_step","taskId":"t1","codeStepPayload":{"command":"./lav.sh","models":true}}""", null);

        script.Should().BeNull();
        completion.Should().Contain("\"failure\"").And.Contain("no Foundry login");
    }
}
