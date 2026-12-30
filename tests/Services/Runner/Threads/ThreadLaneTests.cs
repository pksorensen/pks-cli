using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;
using static PKS.CLI.Tests.Services.Runner.Threads.ThreadLaneFixture;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>The rules of the thread lane, against a platform over HTTP and real detached processes.</summary>
[SupportedOSPlatform("linux")]
[Trait("Category", "Integration")]
public class ThreadLaneTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static string HostSecret(ThreadLaneFixture f) =>
        (string)JsonNode.Parse(File.ReadAllText(Path.Combine(f.StateDir, "lane", "host.json")))!["secret"]!;

    [Fact]
    public async Task The_models_of_an_agent_reach_the_platform_unchanged()
    {
        using var f = new ThreadLaneFixture();
        async Task<JsonObject> Report(string models)
        {
            File.WriteAllText(Path.Combine(f.Root, "probe.json"), $$"""{"agents":[{"kind":"fake","version":"1.0","ready":true{{models}}}]}""");
            f.Now += ThreadLane.ProbeInterval;
            await f.Start().PassAsync(None);
            return JsonNode.Parse(f.Platform.CallsTo("threads/hosts")[^1].Body)!["agents"]![0]!.AsObject();
        }

        const string list = """[{"id":"a","label":"A","efforts":["low","high"],"defaultEffort":"low"},{"id":"b","efforts":[]},{"id":"c"}]""";
        (await Report($",\"models\":{list}"))["models"]!.ToJsonString().Should().Be(list);
        (await Report(""","models":[]"""))["models"]!.ToJsonString().Should().Be("[]");

        foreach (var none in new[] { "", ""","models":"all" """ })
        {
            var agent = await Report(none);
            agent.ContainsKey("models").Should().BeFalse("unknown is not the same as none");
            ((bool)agent["ready"]!).Should().BeTrue();
        }

        f.WritePolicy(remote: false);
        (await Report($",\"models\":{list}"))["models"]!.ToJsonString().Should().Be(list, "an agent that may not be used now still has them");
    }

    [Fact]
    public async Task One_limit_holds_across_projects_and_the_next_wake_follows_when_a_slot_is_free()
    {
        using var f = new ThreadLaneFixture(awakeLimit: 1);
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        f.Platform.Queue("b", "poul/two", f.HostId, Thread(2));

        (await lane.PassAsync(None)).Should().BeTrue();
        await lane.PassAsync(None);
        f.Platform.Claimed.Should().Equal("a");

        f.Finish(1, 0);
        await Until(() => f.Platform.Claimed.Count == 2, "the second claim", () => lane.PassAsync(None));

        Outcome(f, "a").Should().Be("success/slept");
        lane.Awake.Should().Be(1);
    }

    [Fact]
    public async Task A_refused_wake_does_not_block_the_next_one()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1), workspaceKey: "elsewhere");
        f.Platform.Queue("b", "poul/one", f.HostId, Thread(2), workspaceKey: "main");

        await lane.PassAsync(None);
        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("b");
        f.Log.Where(l => l.Contains("elsewhere")).Should().ContainSingle("a reason is told once, not every round");
    }

    [Fact]
    public async Task Only_thread_wakes_for_this_host_are_claimed()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        var wake = new JsonObject { ["threadId"] = Thread(9), ["generation"] = 1 };
        // A job without needs is offered to every runner, so the platform's filter does not stop these.
        f.Platform.QueueRaw("station", "poul/one", new JsonObject { ["taskId"] = "t", ["prompt"] = "build it" });
        f.Platform.QueueRaw("push", "poul/one", new JsonObject { ["jobType"] = "git_push" });
        f.Platform.QueueRaw("disguised", "poul/one", new JsonObject { ["jobType"] = "alp_operator", ["payload"] = wake.DeepClone() },
            "thread:v1", $"thread-host:{f.HostId}", "agent:fake");
        f.Platform.QueueRaw("unpinned", "poul/one", new JsonObject { ["jobType"] = "thread_wake", ["payload"] = wake.DeepClone() });
        f.Platform.QueueRaw("bad-id", "poul/one",
            new JsonObject { ["jobType"] = "thread_wake", ["payload"] = new JsonObject { ["threadId"] = "../../etc", ["generation"] = 1 } },
            "thread:v1", $"thread-host:{f.HostId}", "agent:fake");
        f.Platform.Queue("mine", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);
        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("mine");
    }

    [Theory]
    [InlineData("""{ "remote": false }""")]
    [InlineData("""{ "remot": false, "projects": ["poul/one"], "agents": ["fake"] }""")]
    [InlineData("""{ "remote": true, "remote": false }""")]
    [InlineData("not json")]
    [InlineData(null)]
    public async Task A_policy_that_says_no_or_cannot_be_read_refuses_everything(string? policy)
    {
        using var f = new ThreadLaneFixture();
        if (policy is null) File.Delete(f.PolicyFile);
        else File.WriteAllText(f.PolicyFile, policy);
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);

        f.Platform.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Remote_false_takes_effect_without_a_restart_and_leaves_running_workers_alone()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");

        f.WritePolicy(remote: false);
        f.Platform.Queue("b", "poul/one", f.HostId, Thread(2));
        var polls = f.Platform.CallsTo("runners/jobs").Count;
        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("a");
        f.Platform.CallsTo("runners/jobs").Should().HaveCount(polls);
        f.LivingWorkers(1).Should().HaveCount(1);
        JsonNode.Parse(f.Platform.CallsTo("threads/hosts")[^1].Body)!["agents"]![0]!["ready"]!.GetValue<bool>().Should().BeFalse();

        f.Finish(1, 0);
        await Until(() => f.Platform.Find("a").Result is not null, "the result, which is not remote input", () => lane.PassAsync(None));
    }

    [Fact]
    public async Task An_agent_that_is_not_signed_in_is_neither_offered_nor_claimed()
    {
        using var f = new ThreadLaneFixture();
        f.WriteProbe(ready: false, reason: "no login in /home/poul/.secret/auth.json");
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);

        f.Platform.Claimed.Should().BeEmpty();
        f.Platform.CallsTo("runners/jobs")[0].Body.Should().NotContain("agent:");
        var report = f.Platform.CallsTo("threads/hosts")[0].Body;
        report.Should().Contain("no login in").And.NotContain("poul/.secret");
    }

    [Fact]
    public async Task Agents_are_remembered_when_the_machine_is_too_busy_to_look()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        await lane.PassAsync(None);
        File.WriteAllText(Path.Combine(f.Root, "probe-slow"), "");
        lane.CommandTimeout = TimeSpan.FromSeconds(3);
        f.Now += TimeSpan.FromMinutes(2);
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);

        f.Platform.Claimed.Should().ContainSingle();
        f.Log.Should().Contain(l => l.Contains("as last seen"));
    }

    [Fact]
    public async Task Agents_that_never_answered_are_not_used()
    {
        using var f = new ThreadLaneFixture();
        File.WriteAllText(Path.Combine(f.Root, "probe-slow"), "");
        var lane = f.Start();
        lane.CommandTimeout = TimeSpan.FromSeconds(1);
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);

        f.Platform.Claimed.Should().BeEmpty();
    }

    [Fact]
    public async Task The_specification_is_private_and_nothing_secret_leaves_it()
    {
        using var f = new ThreadLaneFixture();
        f.Platform.GrantSpec = new JsonObject
        {
            ["workspaceKey"] = "main",
            ["permissionPolicy"] = "auto",
            ["agentSessionId"] = "s-1",
            ["model"] = "m",
            ["effort"] = "low",
            // Nothing the platform adds here may reach the worker.
            ["folder"] = "/etc",
            ["stateDir"] = "/etc",
            ["binary"] = "/bin/evil",
        };
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1), generation: 7);
        await lane.PassAsync(None);
        await Until(() => f.Workers(1, 7).Count == 1, "the worker");

        f.Read("mode", 1, 7).Trim().Should().Be("600");
        var spec = JsonDocument.Parse(f.Read("spec", 1, 7)).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString());
        spec.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["server"] = f.Platform.Url,
            ["token"] = FakeThreadPlatform.ThreadToken,
            ["threadId"] = Thread(1),
            ["generation"] = "7",
            ["folder"] = f.Workspace,
            ["agentKind"] = "fake",
            ["agentSessionId"] = "s-1",
            ["model"] = "m",
            ["effort"] = "low",
            ["permissionPolicy"] = "auto",
            ["stateDir"] = f.StateDir,
            ["policyFile"] = f.PolicyFile,
        });

        f.Read("cmdline", 1, 7).Should().NotContain(FakeThreadPlatform.ThreadToken);
        f.Read("env", 1, 7).Should().NotContain(FakeThreadPlatform.ThreadToken).And.NotContain("runner-token");
        f.Log.Should().NotContain(l => l.Contains("token-"));
        var secret = HostSecret(f);
        f.Read("spec", 1, 7).Should().NotContain(secret);
        f.Read("env", 1, 7).Should().NotContain(secret);
        f.Log.Should().NotContain(l => l.Contains(secret));
        f.Platform.Calls.Should().NotContain(c => c.Body.Contains(Path.GetFileName(f.Workspace)), "folder paths are never sent");

        f.Finish(1, 0, 7);
        await Until(() => f.Platform.Find("a").Result is not null, "the result", () => lane.PassAsync(None));
        Directory.EnumerateFiles(f.StateDir, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(p) != "lock")
            .Should().NotContain(p => File.ReadAllText(p).Contains(FakeThreadPlatform.ThreadToken));
    }

    [Theory]
    [InlineData(0, "success", "slept")]
    [InlineData(1, "failure", "worker_failed")]
    [InlineData(10, "failure", "agent_crashed")]
    [InlineData(11, "failure", "login_required")]
    [InlineData(12, "failure", "session_not_found")]
    [InlineData(13, "failure", "session_in_use")]
    [InlineData(14, "cancelled", "generation_replaced")]
    [InlineData(127, "failure", "worker_not_started")]
    public void Exit_codes_become_a_conclusion(int code, string conclusion, string reason) =>
        ThreadLane.MapExitCode(code).Should().Be((conclusion, reason));

    [Fact]
    public async Task A_result_is_kept_until_the_platform_takes_it_even_across_runners()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        f.Platform.Intercept = c => c.Method == "PATCH" ? 503 : null;
        f.Finish(1, 10);
        await Until(() => f.Log.Any(l => l.Contains("the result is kept")), "a failed report", () => lane.PassAsync(None));
        lane.Awake.Should().Be(0, "a finished worker does not hold a slot while its result waits");

        f.Platform.Intercept = _ => null;
        await f.Start().PassAsync(None);

        Outcome(f, "a").Should().Be("failure/agent_crashed");
        Directory.EnumerateFiles(Path.Combine(f.StateDir, "lane", "wakes")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_killed_worker_is_started_again_with_the_same_generation_and_given_up_after_three()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1), generation: 3);
        await lane.PassAsync(None);
        var killed = new List<int>();

        for (var attempt = 1; attempt <= ThreadLane.MaxAttempts; attempt++)
        {
            await Until(() => f.Workers(1, 3).Except(killed).Any(), $"worker {attempt}", () => lane.PassAsync(None));
            f.Platform.Find("a").Result.Should().BeNull();
            killed.Add(f.Workers(1, 3).Except(killed).Single());
            Kill(killed[^1]);
        }

        await Until(() => f.Platform.Find("a").Result is not null, "giving up", () => lane.PassAsync(None));
        Outcome(f, "a").Should().Be("failure/worker_lost");
        f.Workers(1, 3).Should().HaveCount(3);
        f.Platform.CallsTo("wake-grant").Should().ContainSingle("the generation and its token are the same");
    }

    [Fact]
    public async Task A_worker_whose_shell_was_killed_is_found_through_the_list_and_not_doubled()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");
        Kill(f.Shell(1));

        File.WriteAllText(Path.Combine(f.Root, "list-broken"), "");
        for (var i = 0; i < 3; i++) await lane.PassAsync(None);
        f.Workers(1).Should().HaveCount(1, "not knowing is no reason to start a second one");

        File.Delete(Path.Combine(f.Root, "list-broken"));
        for (var i = 0; i < 3; i++) await lane.PassAsync(None);
        f.Workers(1).Should().HaveCount(1);
        lane.Awake.Should().Be(1);
        f.Platform.Find("a").Result.Should().BeNull();
    }

    [Fact]
    public async Task Living_workers_without_a_record_take_up_a_slot_and_their_thread_is_left_alone()
    {
        using var f = new ThreadLaneFixture(awakeLimit: 2);
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");
        foreach (var record in Directory.EnumerateFiles(Path.Combine(f.StateDir, "lane", "wakes")))
            File.WriteAllText(record, "{ torn");

        lane = f.Start();
        f.Platform.Queue("b", "poul/one", f.HostId, Thread(1), generation: 2);
        f.Platform.Queue("c", "poul/one", f.HostId, Thread(2));
        f.Platform.Queue("d", "poul/two", f.HostId, Thread(3));
        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("a", "c");
        lane.Awake.Should().Be(2);
    }

    [Fact]
    public async Task The_lane_offers_job_tokens_and_works_whether_or_not_it_gets_one()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.JobToken = "rnt_job_a_1";
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");

        f.Platform.CallsTo("runners/jobs").Should().OnlyContain(c => c.Body.Contains("job-token:v1"));
        f.Platform.CallsTo("generate-jitconfig").Should().ContainSingle().Which.Body.Should().Contain("\"jobToken\":true");
        f.Platform.Calls.Should().NotContain(c => c.Bearer.Contains("rnt_job_"));
    }

    [Fact]
    public async Task A_crash_between_claim_and_start_is_picked_up_by_the_next_runner()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Intercept = c => c.Path.EndsWith("/wake-grant") ? 503 : null;
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        f.Workers(1).Should().BeEmpty();

        f.Platform.Intercept = _ => null;
        lane = f.Start();
        lane.Awake.Should().Be(1);
        await lane.PassAsync(None);

        await Until(() => f.Workers(1).Count == 1, "the worker");
        f.Platform.CallsTo("generate-jitconfig").Should().HaveCount(1);
    }

    [Fact]
    public async Task A_launch_that_never_happened_is_repeated_and_can_no_longer_happen_late()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.LivingWorkers(1).Count == 1, "the worker");
        // Turn the clock back to just before the launch: the record is there, the process is not.
        Kill(f.Shell(1));
        Kill(f.LivingWorkers(1)[0]);
        var run = Path.Combine(f.StateDir, "lane", "runs", $"{Thread(1)}.1.1");
        Directory.Delete(run, recursive: true);
        Directory.CreateDirectory(run);

        lane = f.Start();
        await lane.PassAsync(None);
        f.Workers(1).Should().HaveCount(1, "the launch may still be on its way");

        f.Now += 2 * ThreadWorkers.LaunchGrace;
        await Until(() => f.Workers(1).Count == 2, "the second launch", () => lane.PassAsync(None));
        Directory.Exists(Path.Combine(run, "lock")).Should().BeTrue();
    }

    [Theory]
    [InlineData("elsewhere", "ask")]
    [InlineData("main", "skip")]
    public async Task A_grant_outside_the_policy_ends_the_wake_and_frees_the_slot(string workspace, string permissions)
    {
        using var f = new ThreadLaneFixture(awakeLimit: 1);
        f.Platform.GrantSpec = new JsonObject { ["workspaceKey"] = workspace, ["permissionPolicy"] = permissions };
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);
        await lane.PassAsync(None);

        Outcome(f, "a").Should().Be("failure/refused_by_policy");
        lane.Awake.Should().Be(0);
        f.Workers(1).Should().BeEmpty();
    }

    [Theory]
    [InlineData("user-2")]
    [InlineData("USER-1")]
    [InlineData(null)]
    public async Task A_thread_of_somebody_who_is_not_listed_never_reaches_a_worker(string? creator)
    {
        using var f = new ThreadLaneFixture();
        f.Platform.CreatedBy = creator;
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);
        await lane.PassAsync(None);

        Outcome(f, "a").Should().Be("failure/refused_by_policy");
        f.Workers(1).Should().BeEmpty();
        Directory.EnumerateFiles(Path.Combine(f.StateDir, "lane", "specs")).Should().BeEmpty();
        f.Log.Should().Contain(l => l.Contains(creator ?? "did not say whose"));
    }

    [Fact]
    public async Task A_policy_without_people_lets_nobody_in()
    {
        using var f = new ThreadLaneFixture();
        var policy = JsonNode.Parse(File.ReadAllText(f.PolicyFile))!.AsObject();
        policy.Remove("people");
        File.WriteAllText(f.PolicyFile, policy.ToJsonString());
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));

        await lane.PassAsync(None);
        await lane.PassAsync(None);

        Outcome(f, "a").Should().Be("failure/refused_by_policy");
        f.Log.Should().ContainSingle(l => l.Contains("\"people\" in the policy file is empty"));
    }

    [Fact]
    public async Task A_person_taken_off_the_list_gets_no_new_worker()
    {
        using var f = new ThreadLaneFixture();
        var lane = f.Start();
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");

        f.WritePolicy(people: ["user-2"]);
        lane = f.Start();
        Kill(f.Workers(1)[0]);
        await Until(() => f.Platform.Find("a").Result is not null, "the end", () => lane.PassAsync(None));

        Outcome(f, "a").Should().Be("failure/refused_by_policy");
        f.Workers(1).Should().HaveCount(1);
    }

    [Fact]
    public async Task The_machine_keeps_one_secret_and_shows_it_with_every_report_and_grant()
    {
        using var f = new ThreadLaneFixture();
        // As an earlier lane left it, before there was a secret.
        var file = Path.Combine(f.StateDir, "lane", "host.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "hostId": "host_old", "runnerName": "old" }""");
        await f.Start().PassAsync(None);
        var secret = HostSecret(f);
        secret.Should().HaveLength(64);

        f.Now += ThreadLane.HostReportInterval;
        var lane = f.Start();
        f.HostId.Should().Be("host_old");
        f.Platform.Queue("a", "poul/one", f.HostId, Thread(1));
        await lane.PassAsync(None);
        await Until(() => f.Workers(1).Count == 1, "the worker");

        HostSecret(f).Should().Be(secret);
        File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        f.Platform.CallsTo("threads/hosts").Should().HaveCountGreaterThan(2).And.OnlyContain(c => c.Body.Contains(secret));
        f.Platform.CallsTo("wake-grant").Should().ContainSingle(c => c.Body.Contains(secret));
        f.Platform.Calls.Where(c => !c.Path.Contains("threads/")).Should().NotContain(c => c.Body.Contains(secret));
    }

    [Fact]
    public async Task The_lane_registers_under_a_name_of_its_own_and_keeps_it()
    {
        using var f = new ThreadLaneFixture();
        await f.Start().PassAsync(None);
        var host = f.HostId;
        var names = RegisteredNames(f);
        names.Should().HaveCount(2).And.OnlyContain(n => n == names[0]);
        names[0].Should().NotBe(System.Net.Dns.GetHostName(), "the platform replaces the token of a runner with the same name");

        // The platform forgets the token: register again, same name, so the runner id and its jobs stay ours.
        var lane = f.Start();
        f.HostId.Should().Be(host);
        f.Platform.Intercept = c => c.Path.Contains("/one/runners/jobs") && c.Bearer == "runner-token-1" ? 401 : null;
        await lane.PassAsync(None);
        await lane.PassAsync(None);

        RegisteredNames(f).Should().HaveCount(3).And.OnlyContain(n => n == names[0]);
        File.GetUnixFileMode(Path.Combine(f.StateDir, "lane", "registrations.json"))
            .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task One_project_in_trouble_does_not_stop_the_other()
    {
        using var f = new ThreadLaneFixture();
        f.Platform.Intercept = c => c.Path.Contains("/one/") ? 500 : null;
        var lane = f.Start();
        f.Platform.Queue("b", "poul/two", f.HostId, Thread(2));

        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("b");
    }

    [Fact]
    public async Task A_sign_in_that_fails_for_one_project_does_not_stop_the_other()
    {
        using var f = new ThreadLaneFixture();
        f.UserToken = audience => audience.EndsWith("/one")
            ? Task.FromException<string?>(new TaskCanceledException("the sign-in server is slow"))
            : Task.FromResult<string?>("user-token");
        var lane = f.Start();
        f.Platform.Queue("b", "poul/two", f.HostId, Thread(2));

        await lane.PassAsync(None);

        f.Platform.Claimed.Should().Equal("b");
    }

    [Theory]
    [InlineData("""[{"threadId":"thr_00000000000000000001","generation":1,"pid":SELF,"startTime":1,"bootId":"BOOT"}]""", 0)]
    [InlineData("""[{"threadId":"thr_00000000000000000001","generation":1,"pid":SELF,"startTime":1,"bootId":"BOOT","alive":true}]""", 1)]
    [InlineData("""[{"threadId":"thr_00000000000000000001","generation":1,"pid":SELF,"bootId":"BOOT","alive":false}]""", 0)]
    [InlineData("""[{"threadId":"thr_00000000000000000001","generation":1,"pid":SELF,"bootId":"an earlier boot"}]""", 0)]
    [InlineData("""[{"threadId":"thr_00000000000000000001","generation":1,"process":{"pid":SELF}}]""", null)]
    [InlineData("""{"somethingElse":[]}""", null)]
    public async Task A_listed_worker_counts_when_it_lives_and_an_unknown_format_is_an_error(string json, int? living)
    {
        using var f = new ThreadLaneFixture();
        f.Start();
        File.WriteAllText(Path.Combine(f.Root, "list.json"),
            json.Replace("SELF", Environment.ProcessId.ToString()).Replace("BOOT", ThreadLaneMachine.BootId()));
        File.WriteAllText(f.Binary, "#!/bin/sh\ncat \"$(dirname \"$0\")/list.json\"\n");

        var list = () => f.ListAsync();

        if (living is null) await list.Should().ThrowAsync<InvalidDataException>();
        else (await list()).Should().HaveCount(living.Value);
    }

    [Fact]
    public void Two_lanes_cannot_share_a_state_folder()
    {
        using var f = new ThreadLaneFixture();
        f.Start();

        var second = () => ThreadLaneState.Open(f.StateDir);

        second.Should().Throw<InvalidOperationException>().WithMessage("*already using*");
    }

    private static string Outcome(ThreadLaneFixture f, string job)
    {
        var result = f.Platform.Find(job).Result!;
        return $"{result["conclusion"]}/{result["completionReason"]}";
    }

    private static List<string> RegisteredNames(ThreadLaneFixture f) =>
        f.Platform.Calls.Where(c => c.Path.EndsWith("/runners")).Select(c => (string)JsonNode.Parse(c.Body)!["name"]!).ToList();
}
