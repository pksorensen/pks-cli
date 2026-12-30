using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>Threads in real containers, with a stand-in for vibecast and the agent. Needs docker;
/// without it the tests say so and pass, as they cannot be skipped in this version of xunit.</summary>
[SupportedOSPlatform("linux")]
[Trait("Category", "Docker")]
public sealed class ThreadContainerTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;
    private const string Bin = "/workspaces/.pks-thread/bin";

    private readonly string _threadId = "thr_" + string.Concat(Guid.NewGuid().ToString("N").Select(c => (char)('a' + c % 26)))[..20];
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "thread-containers", Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeThreadPlatform _platform = new() { HostReply = new() { ["source"] = "hosted", ["archived"] = new JsonArray() } };
    private readonly List<string> _log = [];
    private readonly Setup _setup = new();
    private ThreadLaneState? _state;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly string _token;

    /// <summary>A small container instead of a devcontainer. The agent's user is not root, as on a real one.</summary>
    private sealed class Setup : IThreadContainerSetup
    {
        public int Made, Equipped;
        public bool Broken;
        public string Folder => "/workspaces/one";
        /// <summary>A folder on this machine, mounted in the containers that are made from now on.</summary>
        public string? Credentials;
        public string? CredentialFolder(ThreadRepository repository) => Path.GetFileName(Credentials);

        public async Task<(string ContainerId, string? User)> CreateAsync(
            string threadId, ThreadRepository repository, Dictionary<string, string> labels, string? jobToken, Action<string> log)
        {
            Made++;
            if (Broken) throw new InvalidOperationException("the build failed");
            var arguments = labels.SelectMany(l => new[] { "--label", $"{l.Key}={l.Value}" });
            await Docker(["volume", "create", .. arguments, ThreadVolumes.NameFor(threadId)]);
            var id = (await Docker(["run", "-d", .. arguments, "-v", $"{ThreadVolumes.NameFor(threadId)}:/workspaces",
                .. Credentials is null ? [] : new[] { "-v", $"{Credentials}:/var/run/pks-creds" }, "alpine:3", "sh", "-c",
                """
                adduser -D agent; mkdir -p /workspaces/one; chown agent /workspaces/one
                for t in tmux git claude; do printf '#!/bin/sh\n' >/usr/local/bin/$t; chmod +x /usr/local/bin/$t; done
                touch /ready; trap 'exit 0' TERM; while :; do sleep 1; done
                """])).Trim();
            await ThreadLaneFixture.Until(() => Try("exec", id, "test", "-e", "/ready"), "the container being ready");
            return (id, null);
        }

        public string? Admit(string jobId, ThreadRepository repository) => "job-token";
        public void Dismiss(string jobId) { }
        public Task EquipAsync(string containerId, string user, string? jobToken)
        {
            user.Should().Be("agent");
            Equipped++;
            return Task.CompletedTask;
        }
        public Task<bool> IsSignedInAsync(CancellationToken ct) => Task.FromResult(true);
    }

    public ThreadContainerTests()
    {
        _platform.GrantSpec["workspaceKey"] = "project";
        _token = _platform.Register("poul/one");
    }

    private static bool Available => Try("image", "inspect", "alpine:3");

    private static bool Try(params string[] arguments)
    {
        try { Docker(arguments).GetAwaiter().GetResult(); return true; }
        catch (Exception) { return false; }
    }

    private static async Task<string> Docker(string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? output : throw new InvalidOperationException(await errors);
    }

    /// <summary>A runner that has just been started. The one before it is gone as after a crash.</summary>
    private ThreadLane Start()
    {
        _state?.Dispose();
        _state = ThreadLaneState.Open(_root);
        var stand_in = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(ThreadLaneFixture.Vibecast));
        var machine = new ThreadContainerWorkers(_state, _setup, Log, () => _now)
        {
            InstallScript = $$"""
                mkdir -p {{Bin}} && echo {{stand_in}} | base64 -d >{{Bin}}/vibecast && chmod +x {{Bin}}/vibecast
                echo '{"agents":[{"kind":"claude","version":"2","ready":true}]}' >{{Bin}}/probe.json
                echo {{Bin}}/vibecast
                """,
        };
        var registration = new AgenticsRunnerRegistration { Id = "r1", Name = "box", Owner = "poul", Project = "one", Server = _platform.Url, Token = _token };
        var policy = new ThreadLanePolicy
        {
            Projects = ["poul/one"],
            Agents = ["claude"],
            AnyPerson = true,
            FoldersElsewhere = true,
            Workspaces = new() { ["project"] = new() { Folder = _setup.Folder } },
        };
        return new ThreadLane(_state, new ThreadLanePlatform(new HttpClient()), "", null, null, _ => Task.FromResult<string?>(null), Log,
            () => _now, new ThreadRunner(registration, policy, machine, _ => null));
    }

    private void Log(string message) { lock (_log) _log.Add(message); }

    private void Queue(int generation) => _platform.QueueRaw($"job{generation}", "poul/one", new JsonObject
    {
        ["jobType"] = "thread_wake",
        ["payload"] = new JsonObject { ["threadId"] = _threadId, ["generation"] = generation, ["workspaceKey"] = "project" },
        ["repository"] = "https://git.example/poul/one/repo.git",
    }, "thread:v1", $"thread-host:{_state!.Host.HostId}", "agent:claude");

    private async Task<string> ContainerId() => (await Docker(["ps", "-aq", "--no-trunc", "--filter", $"label={ThreadVolumes.Label}={_threadId}"])).Trim();
    private async Task<string> Inside(string script) => (await Docker(["exec", "-u", "agent", await ContainerId(), "sh", "-c", script])).Trim();
    private Task Finish(int generation, int code) => Inside($"echo {code} >{Bin}/f && mv {Bin}/f {Bin}/finish.{_threadId}.{generation}");
    private Task Working(ThreadLane lane, int generation) => ThreadLaneFixture.Until(
        () => Try("exec", ContainerId().Result, "sh", "-c", $"ls {Bin}/worker.{_threadId}.{generation}.*"), $"worker {generation}: {string.Join("; ", _log)}", () => lane.PassAsync(None));
    private Task Ended(ThreadLane lane, int generation) => ThreadLaneFixture.Until(
        () => _platform.Find($"job{generation}").Result is not null, $"end of {generation}", () => lane.PassAsync(None));
    private string Outcome(int generation) => (string)_platform.Find($"job{generation}").Result!["completionReason"]!;

    [Fact]
    public async Task A_thread_sleeps_and_wakes_in_the_same_container_with_the_same_files()
    {
        if (!Available) return;
        var lane = Start();
        Queue(1);
        await Working(lane, 1);
        (await Inside($"cat {Bin}/mode.{_threadId}.1")).Should().Be("600");
        var environment = await Inside($"cat {Bin}/env.{_threadId}.1");
        environment.Should().Contain("HOME=/home/agent").And.Contain("CLAUDE_CONFIG_DIR=/opt/pks-claude").And.NotContain(FakeThreadPlatform.ThreadToken);
        await Inside("echo mine >/workspaces/one/unsaved");
        var first = await ContainerId();

        await Finish(1, 0);
        await Ended(lane, 1);
        Outcome(1).Should().Be("slept");
        (await Inside("ls /workspaces/.pks-thread/specs")).Should().BeEmpty("the specification holds a token");

        Queue(2);
        await Working(lane, 2);
        (await ContainerId()).Should().Be(first);
        (await Inside("cat /workspaces/one/unsaved")).Should().Be("mine");
        _setup.Made.Should().Be(1);
    }

    [Fact]
    public async Task A_new_runner_takes_over_the_worker_and_hears_how_it_ended()
    {
        if (!Available) return;
        var lane = Start();
        Queue(1);
        await Working(lane, 1);
        var equipped = _setup.Equipped;

        lane = Start();
        await lane.PassAsync(None);
        lane.Awake.Should().Be(1);
        _setup.Equipped.Should().Be(equipped + 1, "its git access died with the old runner");
        (await Inside($"ls {Bin} | grep -c '^worker'")).Should().Be("1");

        // It ends while no runner is there.
        await Finish(1, 11);
        var container = await ContainerId();
        await ThreadLaneFixture.Until(() => Try("exec", container, "sh", "-c", "ls /workspaces/.pks-thread/runs/*/exit"), "the exit code");
        await Ended(lane = Start(), 1);
        Outcome(1).Should().Be("login_required");
    }

    [Fact]
    public async Task A_restarted_container_ends_the_wake_and_the_next_one_works()
    {
        if (!Available) return;
        var lane = Start();
        Queue(1);
        await Working(lane, 1);

        await Docker(["restart", "-t", "0", await ContainerId()]);
        await Ended(lane, 1);
        Outcome(1).Should().Be("host_restarted");

        await Docker(["stop", "-t", "0", await ContainerId()]);
        Queue(2);
        await Working(lane, 2);
        _setup.Made.Should().Be(1, "a stopped container is started, not made again");
    }

    [Fact]
    public async Task A_killed_worker_is_started_again()
    {
        if (!Available) return;
        var lane = Start();
        Queue(1);
        await Working(lane, 1);
        // The shell around it goes too, so nothing writes down how it ended.
        await Inside($"kill -9 $(cut -d' ' -f1 /workspaces/.pks-thread/runs/{_threadId}.1.1/pid) $(ls {Bin}/worker.* | sed 's/.*\\.//')");
        for (var i = 0; await Inside($"ls {Bin} | grep -c '^worker'") != "2"; i++)
        {
            i.Should().BeLessThan(100, "the second attempt should start");
            await lane.PassAsync(None);
            await Task.Delay(200);
        }
        _platform.Find("job1").Result.Should().BeNull();
    }

    [Fact]
    public async Task A_thread_whose_git_access_changed_gets_a_new_container_with_the_same_files()
    {
        if (!Available) return;
        var folders = new[] { "a", "b" }.Select(n => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"pks-credentials-{_threadId[^8..]}{n}")).FullName).ToArray();
        try
        {
            _setup.Credentials = folders[0];
            var lane = Start();
            Queue(1);
            await Working(lane, 1);
            await Inside("echo mine >/workspaces/one/unsaved");
            var first = await ContainerId();
            await Finish(1, 0);
            await Ended(lane, 1);

            _setup.Credentials = folders[1];
            Queue(2);
            await Working(lane, 2);
            (await ContainerId()).Should().NotBe(first);
            (await Inside("cat /workspaces/one/unsaved")).Should().Be("mine");
            var second = await ContainerId();
            await Finish(2, 0);
            await Ended(lane, 2);

            Queue(3);
            await Working(lane, 3);
            (await ContainerId()).Should().Be(second);
        }
        finally
        {
            foreach (var folder in folders) Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task Files_survive_a_lost_container_and_archiving_removes_nothing()
    {
        if (!Available) return;
        var lane = Start();
        Queue(1);
        await Working(lane, 1);
        await Inside("echo mine >/workspaces/one/unsaved");
        await Docker(["rm", "-f", await ContainerId()]);
        await Ended(lane, 1);

        Queue(2);
        await Working(lane, 2);
        (await Inside("cat /workspaces/one/unsaved")).Should().Be("mine");

        await Finish(2, 0);
        await Ended(lane, 2);
        _platform.HostReply["archived"] = new JsonArray(_threadId);
        _now += TimeSpan.FromMinutes(1);
        await lane.PassAsync(None);
        (await Docker(["inspect", "-f", "{{.State.Running}}", await ContainerId()])).Trim().Should().Be("false");
        Try("volume", "inspect", ThreadVolumes.NameFor(_threadId)).Should().BeTrue();
    }

    [Fact]
    public async Task A_workspace_is_tried_again_and_then_given_up()
    {
        if (!Available) return;
        _setup.Broken = true;
        var lane = Start();
        Queue(1);
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await ThreadLaneFixture.Until(() => _setup.Made == attempt, $"attempt {attempt}", () => lane.PassAsync(None));
            for (var i = 0; i < 5; i++) { await lane.PassAsync(None); await Task.Delay(20); }
            _setup.Made.Should().Be(attempt, "it waits before trying again");
            if (attempt < 4) _platform.Claimed.Should().BeEmpty();
            _now += TimeSpan.FromMinutes(16);
        }
        await Ended(lane, 1);
        Outcome(1).Should().Be("workspace_not_ready");
    }

    public void Dispose()
    {
        _state?.Dispose();
        _platform.Dispose();
        if (Available)
        {
            if (ContainerId().Result is { Length: > 0 } id) Try("rm", "-f", id);
            Try("volume", "rm", ThreadVolumes.NameFor(_threadId));
        }
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
