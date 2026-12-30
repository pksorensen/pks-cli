using System.Net;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>The thread side of an ordinary runner, without containers: what it says to the platform and when it claims.</summary>
[SupportedOSPlatform("linux")]
[Trait("Category", "Integration")]
public sealed class ThreadRunnerTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private const string ThreadId = "thr_aaaaaaaaaaaaaaaaaaaa";

    private sealed class FakeMachine : IThreadMachine
    {
        public (ThreadPlace, string?) Next = (ThreadPlace.Ready, null);
        public List<ThreadWakeRecord> Launched = [];
        public List<QueuedWake> Prepared = [];
        public List<string> Released = [], Archived = [];
        public int Probes, Others;

        public string StateDir => "/inside/state";
        public Task<List<HostAgent>> ProbeAgentsAsync(string binary, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult(new List<HostAgent> { new("claude", "1.0", true, null) });
        }
        public Task<List<ListedWorker>> ListAsync(string binary, CancellationToken ct) => Task.FromResult(new List<ListedWorker>());
        public Task<string> BootAsync(ThreadWakeRecord wake) => Task.FromResult("boot");
        public Task LaunchAsync(ThreadWakeRecord wake) { Launched.Add(wake); return Task.CompletedTask; }
        public Task<(WorkerCondition, int?)> InspectAsync(ThreadWakeRecord wake, DateTimeOffset now) =>
            Task.FromResult<(WorkerCondition, int?)>((WorkerCondition.Running, null));
        public (ThreadPlace, string?) Prepare(QueuedWake wake) { Prepared.Add(wake); return Next; }
        public int Preparing(string exceptThreadId) => Others;
        public void Release(ThreadWakeRecord wake) => Released.Add(wake.JobId);
        public Task ArchivedAsync(IReadOnlyCollection<string> ids, IReadOnlyList<ThreadWakeRecord> awake, CancellationToken ct)
        {
            Archived.AddRange(ids);
            return Task.CompletedTask;
        }
    }

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "thread-runner", Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeThreadPlatform _platform = new() { HostReply = new() { ["source"] = "hosted", ["archived"] = new JsonArray() } };
    private readonly FakeMachine _machine = new();
    private readonly List<string> _log = [];
    private readonly ThreadLaneState _state;
    private readonly ThreadLane _lane;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public ThreadRunnerTests()
    {
        _platform.GrantSpec["workspaceKey"] = "project";
        _state = ThreadLaneState.Open(_root);
        var registration = new AgenticsRunnerRegistration
        {
            Id = "r1",
            Name = "box",
            Owner = "poul",
            Project = "one",
            Server = _platform.Url,
            Token = _platform.Register("poul/one"),
            ThreadGitHubAccess = PKS.Infrastructure.Services.Runner.ThreadGitHubAccess.OwnApp,
        };
        var policy = new ThreadLanePolicy
        {
            Projects = ["poul/one"],
            Agents = ["claude"],
            AwakeLimit = 2,
            AnyPerson = true,
            FoldersElsewhere = true,
            Workspaces = new() { ["project"] = new() { Folder = "/workspaces/one" } },
        };
        _lane = new ThreadLane(_state, new ThreadLanePlatform(new HttpClient()), "", null, null, _ => Task.FromResult<string?>(null),
            _log.Add, () => _now, new ThreadRunner(registration, policy, _machine, s => AgenticsRunnerRunCommand.RefuseThreadSource(s, false, registration)));
    }

    private void Queue(string id = "a") => _platform.QueueRaw(id, "poul/one", new JsonObject
    {
        ["jobType"] = "thread_wake",
        ["payload"] = new JsonObject { ["threadId"] = ThreadId, ["generation"] = 1, ["workspaceKey"] = "project" },
        ["repository"] = "https://x:secret-token@git.example/poul/one/repo.git",
        ["branch"] = "main",
        ["commitBackRepository"] = new JsonObject { ["url"] = "https://git.example/poul/one/repo.git", ["token"] = "secret-token" },
    }, "thread:v1", $"thread-host:{_state.Host.HostId}", "agent:claude");

    private JsonNode LastReport() => JsonNode.Parse(_platform.CallsTo("/threads/hosts")[^1].Body)!;

    [Fact]
    public async Task A_wake_starts_with_the_runners_own_registration_and_without_a_policy_file()
    {
        Queue();
        await _lane.PassAsync(None);
        await _lane.PassAsync(None);

        _platform.Claimed.Should().Equal("a");
        _platform.CallsTo("/runners").Should().NotContain(c => c.Path.EndsWith("/runners"), "it is registered already");
        var spec = JsonNode.Parse(File.ReadAllText(_state.SpecPath(_machine.Launched.Single())))!;
        ((string)spec["folder"]!).Should().Be("/workspaces/one");
        ((string)spec["stateDir"]!).Should().Be("/inside/state");
        spec["policyFile"].Should().BeNull();
        ((string)LastReport()["kind"]!).Should().Be("runner");
        var repository = _machine.Prepared[0].Repository!;
        repository.Token.Should().Be("secret-token");
        repository.Branch.Should().Be("main");
        string.Join("\n", _log).Should().NotContain("secret-token");
    }

    [Fact]
    public async Task A_wake_stays_in_the_queue_while_its_workspace_is_made()
    {
        Queue();
        _machine.Next = (ThreadPlace.Waiting, "its workspace is being prepared");
        for (var i = 0; i < 3; i++) await _lane.PassAsync(None);
        _platform.Claimed.Should().BeEmpty();

        _machine.Next = (ThreadPlace.Ready, null);
        await _lane.PassAsync(None);
        _platform.Claimed.Should().Equal("a");
    }

    [Fact]
    public async Task A_workspace_that_cannot_be_made_ends_the_wake_with_that_reason()
    {
        Queue();
        _machine.Next = (ThreadPlace.Failed, "no luck");
        for (var i = 0; i < 3; i++) await _lane.PassAsync(None);

        ((string)_platform.Find("a").Result!["completionReason"]!).Should().Be("workspace_not_ready");
        _machine.Launched.Should().BeEmpty();
        _platform.CallsTo("wake-grant").Should().BeEmpty();
        _machine.Released.Should().Equal("a");
    }

    [Fact]
    public async Task Threads_that_are_being_made_ready_count_against_the_limit()
    {
        Queue();
        _machine.Others = 2;
        for (var i = 0; i < 3; i++) await _lane.PassAsync(None);
        _machine.Prepared.Should().BeEmpty();
    }

    [Fact]
    public async Task A_project_without_threads_is_asked_quietly_every_few_minutes()
    {
        _platform.Intercept = c => c.Path.EndsWith("/threads/hosts") ? (int)HttpStatusCode.NotFound : null;
        for (var i = 0; i < 5; i++) await _lane.PassAsync(None);
        _platform.Calls.Should().ContainSingle();
        _machine.Probes.Should().Be(0);
        _log.Should().BeEmpty();

        _now += ThreadLane.OffInterval;
        _platform.Intercept = _ => null;
        for (var i = 0; i < 2; i++) await _lane.PassAsync(None);
        ((bool)LastReport()["agents"]![0]!["ready"]!).Should().BeTrue();
    }

    [Theory]
    [InlineData("external", "GitHub App")]
    [InlineData("none", "no repository")]
    public async Task A_project_whose_code_it_may_not_touch_gets_a_reason_and_no_threads(string source, string reason)
    {
        _platform.HostReply["source"] = source;
        Queue();
        for (var i = 0; i < 3; i++) await _lane.PassAsync(None);

        _platform.Claimed.Should().BeEmpty();
        var agent = LastReport()["agents"]![0]!;
        ((bool)agent["ready"]!).Should().BeFalse();
        ((string)agent["reason"]!).Should().Contain(reason);
    }

    [Fact]
    public async Task Archived_threads_are_passed_on_and_a_failed_report_archives_nothing()
    {
        _platform.HostReply["archived"] = new JsonArray(ThreadId, "../../etc");
        await _lane.PassAsync(None);
        _machine.Archived.Should().Equal(ThreadId);

        _platform.Intercept = c => c.Path.EndsWith("/threads/hosts") ? 500 : null;
        _now += TimeSpan.FromMinutes(1);
        await _lane.PassAsync(None);
        _machine.Archived.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, true, true, 4, null)]
    [InlineData("arvo", true, true, 4, "sponsored")]
    [InlineData(null, false, true, 4, "containers")]
    [InlineData(null, true, false, 4, "job tokens")]
    [InlineData(null, true, true, 0, "PKS_THREADS_MAX")]
    public void Only_a_runner_that_can_keep_threads_apart_has_them(string? sponsor, bool containers, bool tokens, int max, string? reason)
    {
        var refusal = AgenticsRunnerRunCommand.RefuseThreads(new() { Sponsor = sponsor }, containers, tokens, max);
        if (reason is null) refusal.Should().BeNull();
        else refusal.Should().Contain(reason);
    }

    public void Dispose()
    {
        _state.Dispose();
        _platform.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
