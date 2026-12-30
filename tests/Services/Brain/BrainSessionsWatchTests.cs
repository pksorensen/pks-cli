#pragma warning disable CA1416 // File modes and the inbox lock: these tests do not run on Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PKS.Commands.Brain;
using PKS.Infrastructure.Services.Brain;
using PKS.Infrastructure.Services.Brain.Sessions;
using PKS.Infrastructure.Services.Brain.Sessions.Inbox;
using PKS.Infrastructure.Services.Discovery;
using Xunit;

namespace PKS.CLI.Tests.Services.Brain;

/// `pks brain sessions watch` (agentic-live-www docs/specs/sessions/inbox.md §0.2, §0.3):
/// tick, live push and inbox in one process, and none of them in another's way.
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public sealed class BrainSessionsWatchTests : IDisposable
{
    private const string A = "0f3c2a1e-6b7d-4c1a-9e55-2b8d7f1a4c90";
    private const string B = "7d1e9b20-3c4a-4f5e-8a6b-1c2d3e4f5a6b";
    private const string Machine = "mikkel-laptop-3f9a";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wch-" + Guid.NewGuid().ToString("N")[..8]);
    private string Home => Path.Combine(_dir, "h");
    private string ProcRoot => Path.Combine(_dir, "p");
    private string Work => Path.Combine(_dir, "w", "havnen-app");

    /// Where the sessions say they run. Not under the temp dir: a `/tmp` cwd is a machine-made session.
    private const string SessionCwd = "/home/mikkel/work/havnen-app";

    private SessionsStore Store => new(Path.Combine(_dir, "st"));
    private InboxStore Inbox => new(Path.Combine(_dir, "st"));
    private DateTimeOffset _now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    public BrainSessionsWatchTests()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".claude", "sessions"));
        Directory.CreateDirectory(ProcRoot);
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Store.Root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── live push ───────────────────────────────────────────────────────────

    private sealed class LiveApi : ISessionsLiveApi
    {
        public readonly List<SessionsLive> Puts = [];
        public Func<bool> Answer = () => true;

        public Task<bool> PutLiveAsync(SessionsLive live, CancellationToken ct)
        {
            Puts.Add(live);
            return Task.FromResult(Answer());
        }
    }

    private readonly LiveApi _api = new();
    private readonly List<string> _log = [];
    private int _early;

    private SessionsLivePush Push() => new(Store, Home, _api, () => _early++, () => _now, _log.Add,
        new SessionsLivePushOptions { ConfirmClosedAfter = TimeSpan.Zero }, ProcRoot);

    private string Transcript(string id) =>
        Path.Combine(Home, ".claude", "projects", Regex.Replace(SessionCwd, "[^A-Za-z0-9]", "-"), id + ".jsonl");

    private void Open(int pid, string id, DateTimeOffset? lastWrite = null, string? cwd = null)
    {
        Directory.CreateDirectory(Path.Combine(ProcRoot, pid.ToString()));
        File.WriteAllText(Path.Combine(ProcRoot, pid.ToString(), "stat"),
            $"{pid} (claude) {string.Join(' ', Enumerable.Range(3, 20).Select(i => i == 22 ? "77" : "0"))}");
        File.WriteAllText(SessionFile(pid), JsonSerializer.Serialize(new { pid, sessionId = id, cwd = cwd ?? SessionCwd, procStart = "77", kind = "interactive" }));
        if (lastWrite is { } t) Touch(id, t);
    }

    private string SessionFile(int pid) => Path.Combine(Home, ".claude", "sessions", $"{pid}.json");
    private void Close(int pid) => File.Delete(SessionFile(pid));

    private void Touch(string id, DateTimeOffset t)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Transcript(id))!);
        if (!File.Exists(Transcript(id))) File.WriteAllText(Transcript(id), "{}\n");
        File.SetLastWriteTimeUtc(Transcript(id), t.UtcDateTime);
    }

    /// What a tick leaves behind: the slice the server holds and the live state sent with it.
    private void Ticked(string[] slice, string[] open, long last = 1000)
    {
        var live = new SessionsLive();
        live.Open.AddRange(open);
        foreach (var id in open) live.Last[id] = last;
        Store.SaveServerState(new SessionsServerState { Slice = slice.ToDictionary(i => i, _ => last), Live = live });
        File.SetLastWriteTimeUtc(Store.ServerStatePath, DateTime.UtcNow.AddSeconds(++_ticks));
    }

    private int _ticks;

    [Fact]
    public async Task Opening_and_closing_a_session_is_sent_at_once_as_the_full_state()
    {
        Ticked([A, B], [A], _now.ToUnixTimeMilliseconds());
        Open(1, A, _now.AddMinutes(-1));
        var push = Push();
        (await push.RoundAsync(default)).Should().Be(LiveRound.Nothing);

        Open(2, B, _now);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
        _api.Puts.Single().Open.Should().BeEquivalentTo(A, B);

        _now += TimeSpan.FromSeconds(5);
        Close(1);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
        _api.Puts[^1].Open.Should().Equal(B);

        _now += TimeSpan.FromSeconds(5);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Nothing);
        _api.Puts.Should().HaveCount(2);
        _early.Should().Be(0);
    }

    [Fact]
    public async Task A_newer_last_alone_is_sent_at_most_every_15_seconds()
    {
        Ticked([A], [A]);
        Open(1, A, _now);
        var push = Push();
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
        _api.Puts[0].Last[A].Should().Be(_now.ToUnixTimeMilliseconds(), "last is the transcript's mtime");

        for (var i = 0; i < 2; i++)
        {
            _now += TimeSpan.FromSeconds(5);
            Touch(A, _now);
            (await push.RoundAsync(default)).Should().Be(LiveRound.Nothing);
        }

        _now += TimeSpan.FromSeconds(5);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
    }

    [Fact]
    public async Task Last_does_not_move_back_after_a_tick_or_when_the_session_closes()
    {
        Ticked([A], [A]);
        Open(1, A, _now);
        var push = Push();
        await push.RoundAsync(default);
        var at = _now.ToUnixTimeMilliseconds();

        Ticked([A], [A]); // the tick's own live state only knows the last prompt
        _now += TimeSpan.FromSeconds(20);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
        _api.Puts[^1].Last[A].Should().Be(at);

        Close(1);
        await push.RoundAsync(default);
        _api.Puts[^1].Open.Should().BeEmpty();
        _api.Puts[^1].Last[A].Should().Be(at);
    }

    [Fact]
    public async Task A_session_outside_the_slice_asks_for_an_early_tick_at_most_once_a_minute()
    {
        Ticked([A], [A], _now.ToUnixTimeMilliseconds());
        Open(1, A, _now);
        Open(2, B, _now);
        var push = Push();
        (await push.RoundAsync(default)).Should().Be(LiveRound.EarlyTick);
        for (var i = 0; i < 11; i++)
        {
            _now += TimeSpan.FromSeconds(5);
            (await push.RoundAsync(default)).Should().Be(LiveRound.Nothing);
        }

        _now += TimeSpan.FromSeconds(5);
        (await push.RoundAsync(default)).Should().Be(LiveRound.EarlyTick);
        _api.Puts.Should().BeEmpty("an id outside the slice is not sent");
    }

    [Fact]
    public async Task A_session_that_never_enters_the_slice_stops_costing_early_ticks_however_active_it_is()
    {
        Ticked([], []);
        Open(2, B, _now);
        var push = Push();
        for (var i = 0; i < 10; i++, _now += TimeSpan.FromSeconds(61))
        {
            Touch(B, _now);
            await push.RoundAsync(default);
        }

        _early.Should().Be(3);

        Open(1, A, _now);
        await push.RoundAsync(default);
        _early.Should().Be(4, "another session still gets its own");
    }

    [Fact]
    public async Task Runner_jobs_and_sessions_without_a_transcript_ask_for_nothing()
    {
        Ticked([], []);
        Open(1, A); // no transcript yet
        var job = "/home/mikkel/pks-runner/havnen-app";
        Open(2, B, cwd: job);
        var path = Path.Combine(Home, ".claude", "projects", Regex.Replace(job, "[^A-Za-z0-9]", "-"), B + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}\n");
        (await Push().RoundAsync(default)).Should().Be(LiveRound.Nothing);
        _early.Should().Be(0);
    }

    [Fact]
    public async Task Waits_for_a_tick_that_uploads_but_not_for_one_that_runs()
    {
        Ticked([A], []);
        Open(1, A, _now);
        var push = Push();

        using var tick = Store.TryLock();
        using (Store.TryUploadLock())
            (await push.RoundAsync(default)).Should().Be(LiveRound.Busy);
        _api.Puts.Should().BeEmpty();

        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent, "the next round tries again, in the middle of the tick");
        Store.LoadServerState()!.Live.Should().BeEquivalentTo(_api.Puts.Single(), "the next tick starts from it");
        using var free = Store.TryUploadLock();
        free.Should().NotBeNull("the push lets go of the upload lock");
    }

    [Fact]
    public async Task A_refused_or_failing_push_is_logged_once_and_backs_off()
    {
        Ticked([A], []);
        Open(1, A, _now);
        _api.Answer = () => throw new SessionsCredentialException("refused");
        var push = Push();
        (await push.RoundAsync(default)).Should().HaveFlag(LiveRound.Failed);
        for (var i = 0; i < 24; i++, _now += TimeSpan.FromSeconds(5)) await push.RoundAsync(default);
        _api.Puts.Count.Should().BeInRange(2, 5);
        _log.Should().ContainSingle();

        _api.Answer = () => true;
        _now += TimeSpan.FromMinutes(6);
        (await push.RoundAsync(default)).Should().Be(LiveRound.Sent);
    }

    [Fact]
    public async Task When_the_server_lost_the_slice_a_tick_sends_it_again()
    {
        Ticked([A], []);
        Open(1, A, _now);
        _api.Answer = () => false;
        var res = await Push().RoundAsync(default);
        res.Should().HaveFlag(LiveRound.EarlyTick);
        Store.LoadBundle().Should().BeNull();
        Store.LoadServerState().Should().BeNull();
    }

    [Fact]
    public async Task Before_the_first_tick_nothing_is_sent()
    {
        Open(1, A, _now);
        (await Push().RoundAsync(default)).Should().Be(LiveRound.Nothing);
    }

    [Fact]
    public async Task Transcripts_are_never_opened()
    {
        if (UnixFs.Instance.CurrentUid() == 0) return; // root reads anything
        Ticked([A], []);
        Open(1, A, _now);
        File.SetUnixFileMode(Transcript(A), UnixFileMode.None);
        (await Push().RoundAsync(default)).Should().Be(LiveRound.Sent);
        _api.Puts[0].Last[A].Should().Be(_now.ToUnixTimeMilliseconds());
    }

    // ── the three parts together ────────────────────────────────────────────

    private static SessionsWatchOptions Fast(double intervalMs = 60_000) => new()
    {
        Interval = TimeSpan.FromMilliseconds(intervalMs),
        PushEvery = TimeSpan.FromMilliseconds(10),
        RestartAfter = TimeSpan.FromMilliseconds(10),
    };

    private static async Task Until(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(5);
        done().Should().BeTrue("it should happen within 10 s");
    }

    [Fact]
    public async Task A_part_that_throws_or_hangs_never_stops_the_others()
    {
        int ticks = 0, pushes = 0, inbox = 0;
        var watch = new SessionsWatch(Fast(20))
        {
            Tick = (_, _) => { ticks++; throw new IOException("disk"); },
            Push = _ => { pushes++; throw new InvalidOperationException("401"); },
            Inbox = async ct => { if (++inbox < 3) throw new HttpRequestException("down"); await Task.Delay(Timeout.Infinite, ct); },
        };
        using var cts = new CancellationTokenSource();
        var run = watch.RunAsync(cts.Token);
        await Until(() => ticks > 3 && pushes > 3 && inbox == 3);
        run.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
        (await run).Should().Be(0);
    }

    [Fact]
    public async Task Parts_that_fail_while_stopping_do_not_fail_watch()
    {
        static async Task Fail(CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new IOException("closing"); }
        }

        var watch = new SessionsWatch(Fast()) { Tick = async (_, ct) => { await Fail(ct); return 0; }, Push = Fail, Inbox = Fail };
        using var cts = new CancellationTokenSource(50);
        (await watch.RunAsync(cts.Token)).Should().Be(0);
    }

    [Fact]
    public async Task A_slow_tick_delays_neither_the_inbox_nor_the_live_push()
    {
        var inbox = new TaskCompletionSource();
        var pushes = 0;
        var watch = new SessionsWatch(Fast())
        {
            Tick = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return 0; },
            Push = _ => { pushes++; return Task.CompletedTask; },
            Inbox = ct => { inbox.TrySetResult(); return Task.Delay(Timeout.Infinite, ct); },
        };
        using var cts = new CancellationTokenSource();
        var run = watch.RunAsync(cts.Token);
        await Until(() => pushes > 3);
        await inbox.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        (await run).Should().Be(0);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Exit_code_2_or_3_from_the_tick_ends_watch_after_the_inbox_has_closed(int code)
    {
        var started = new TaskCompletionSource();
        var closed = false;
        var watch = new SessionsWatch(Fast())
        {
            Tick = async (_, _) => { await started.Task; return code; },
            Inbox = async ct =>
            {
                started.SetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { await Task.Delay(50, CancellationToken.None); closed = true; }
            },
        };
        (await watch.RunAsync(default).WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(code);
        closed.Should().BeTrue("the listener unregisters before watch returns");
    }

    [Fact]
    public async Task An_early_tick_runs_before_the_next_full_one_and_never_beside_another_tick()
    {
        var kinds = new List<bool>();
        int running = 0, overlaps = 0;
        var watch = new SessionsWatch(Fast())
        {
            Tick = async (early, _) =>
            {
                if (Interlocked.Increment(ref running) > 1) overlaps++;
                await Task.Delay(30);
                Interlocked.Decrement(ref running);
                lock (kinds) kinds.Add(early);
                return 0;
            },
        };
        using var cts = new CancellationTokenSource();
        var run = watch.RunAsync(cts.Token);
        await Until(() => { lock (kinds) return kinds.Count == 1; });
        watch.RequestEarlyTick();
        watch.RequestEarlyTick();
        await Until(() => { lock (kinds) return kinds.Count >= 2; });
        await cts.CancelAsync();
        await run;
        kinds.Take(2).Should().Equal(false, true);
        overlaps.Should().Be(0);
    }

    [Fact]
    public void An_early_tick_spends_no_model_call_and_no_image()
    {
        var e = BrainSessionsWatchCommand.EarlyTick(new BrainSessionsPushSettings { Images = true, MaxModelCalls = 40, Recluster = true, Token = "t", Server = "https://platform.test", NoLogin = true });
        e.MaxModelCalls.Should().Be(0);
        e.NoImages.Should().BeTrue();
        e.Images.Should().BeFalse();
        e.Recluster.Should().BeFalse();
        (e.Token, e.Server, e.NoLogin).Should().Be(("t", "https://platform.test", true));
    }

    [Fact]
    public void The_start_line_says_what_runs_and_how_to_turn_messages_on()
    {
        var five = TimeSpan.FromMinutes(5);
        var on = new InboxPolicy(true, [new InboxAllowEntry("/a", null), new InboxAllowEntry("/b", null)]);
        SessionsWatch.StartLine(five, true, true, on).Should().Contain("Overview: on").And.EndWith("Messages: on for 2 folders.");
        SessionsWatch.StartLine(five, true, true, on with { Remote = false }).Should().Contain("Messages: off").And.Contain("inbox enable --cwd");
        SessionsWatch.StartLine(five, true, false, on).Should().Contain("Messages: off").And.Contain("Tråde page");
        SessionsWatch.StartLine(five, false, true, on).Should().Contain("Linux and macOS only");
    }

    // ── inbox part ──────────────────────────────────────────────────────────

    private static InboxTarget Target(string token) => new(token, Machine, "https://platform.test");

    private sealed class Listening
    {
        public readonly List<string> Tokens = [];
        public Func<InboxTarget, CancellationToken, Task<InboxListenEnd>> End = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return InboxListenEnd.Stopped;
        };

        public Task<InboxListenEnd> RunAsync(InboxTarget t, CancellationToken ct)
        {
            lock (Tokens) Tokens.Add(t.Token);
            return End(t, ct);
        }

        public int Count { get { lock (Tokens) return Tokens.Count; } }
    }

    private async Task Supervise(Func<InboxTarget?> target, Listening l, Func<Task> body, List<string>? said = null)
    {
        said ??= [];
        void Say(string s) { lock (said) said.Add(s); }
        var sup = new InboxSupervisor(target, Inbox, l.RunAsync, Say, Say, new InboxSupervisorOptions
        {
            CredentialEvery = TimeSpan.FromMilliseconds(10),
            LockRetry = TimeSpan.FromMilliseconds(10),
            MaxBackoff = TimeSpan.FromMilliseconds(20),
        });
        using var cts = new CancellationTokenSource();
        var run = sup.RunAsync(cts.Token);
        try { await body(); }
        finally
        {
            await cts.CancelAsync();
            try { await run.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
        }

        Inbox.IsLocked().Should().BeFalse();
        File.Exists(Inbox.HolderPath).Should().BeFalse();
    }

    [Fact]
    public async Task Without_a_credential_the_inbox_is_silent_and_starts_when_one_appears()
    {
        InboxTarget? t = null;
        var l = new Listening();
        var said = new List<string>();
        await Supervise(() => t, l, async () =>
        {
            await Task.Delay(60);
            l.Count.Should().Be(0);
            said.Should().BeEmpty();
            Inbox.IsLocked().Should().BeFalse("`inbox connect` must be able to get in");
            t = Target("one");
            await Until(() => l.Count == 1);
            Inbox.Holder()!.Program.Should().Be("watch");
        }, said);
    }

    [Theory]
    [InlineData(InboxListenEnd.Refused)]
    [InlineData(InboxListenEnd.Replaced)]
    public async Task Refused_or_replaced_is_said_once_and_waits_for_another_credential(InboxListenEnd end)
    {
        var t = Target("old");
        var l = new Listening { End = (_, _) => Task.FromResult(end) };
        var said = new List<string>();
        await Supervise(() => t, l, async () =>
        {
            await Until(() => said.Count == 1);
            await Task.Delay(80);
            l.Count.Should().Be(1, "it must not take turns with another listener or hammer the server");
            said.Should().ContainSingle();
            Inbox.IsLocked().Should().BeFalse("`inbox connect` must be able to get in");
            t = Target("new");
            await Until(() => l.Count == 2);
            l.Tokens.Should().Equal("old", "new");
        }, said);
    }

    [Fact]
    public async Task A_running_listener_is_stopped_when_the_credential_changes_or_goes_away()
    {
        InboxTarget? t = Target("one");
        var l = new Listening();
        await Supervise(() => t, l, async () =>
        {
            await Until(() => l.Count == 1);
            t = Target("two");
            await Until(() => l.Count == 2);
            t = null;
            await Until(() => !Inbox.IsLocked());
        });
    }

    [Fact]
    public async Task A_lock_held_elsewhere_is_said_once_and_tried_again()
    {
        var l = new Listening();
        var said = new List<string>();
        var other = Inbox.TryLock();
        await Supervise(() => Target("one"), l, async () =>
        {
            await Until(() => { lock (said) return said.Count == 1; });
            await Task.Delay(80);
            l.Count.Should().Be(0);
            said.Should().ContainSingle();
            other!.Dispose();
            await Until(() => l.Count == 1);
        }, said);
    }

    [Fact]
    public async Task A_listener_that_throws_is_started_again()
    {
        var n = 0;
        var l = new Listening { End = (_, ct) => ++n < 3 ? throw new IOException("journal") : Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => InboxListenEnd.Stopped) };
        await Supervise(() => Target("one"), l, () => Until(() => l.Count == 3));
    }

    [Fact]
    public void Status_names_a_holder_only_while_the_lock_is_held()
    {
        Inbox.WriteHolder("watch"); // left behind by a crash
        Inbox.Holder().Should().BeNull();
        using var lk = Inbox.TryLock();
        Inbox.Holder()!.Program.Should().Be("watch");
        Inbox.ClearHolder();
        Inbox.Holder()!.Program.Should().BeEmpty();
    }

    // ── inbox connect --cwd ─────────────────────────────────────────────────

    private sealed class Http(HttpStatusCode code) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.RequestUri!.Host.Should().Be("platform.test");
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("{\"v\":1,\"pollWait\":25}") });
        }
    }

    private async Task<int> Connect(Http http, string token, params string[] cwd)
    {
        Store.SaveConfig(new SessionsConfig { Machine = Machine, Server = "https://platform.test" });
        var paths = new Mock<IBrainPathResolver>();
        paths.SetupGet(p => p.GlobalRoot).Returns(_dir);
        var discovery = new Mock<IAgenticPlatformDiscovery>();
        discovery.Setup(d => d.BrainAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("none"));
        var runner = new InboxRunner(new SessionsRunner(paths.Object, [], null!, null!, null!, null!, discovery.Object), http)
        {
            ReadLine = () => token,
            LockWait = TimeSpan.FromMilliseconds(100),
        };
        return await new BrainSessionsInboxConnectCommand(runner).ExecuteAsync(null!,
            new BrainSessionsInboxConnectSettings { Machine = Machine, StateDir = Store.Root, Cwd = cwd });
    }

    [Fact]
    public async Task Connect_with_cwd_stores_the_token_and_allows_the_folder()
    {
        (await Connect(new Http(HttpStatusCode.OK), "bkt_one", Path.Combine(Work, "..", "havnen-app"))).Should().Be(0);
        Inbox.LoadToken().Should().Be("bkt_one");
        var p = Inbox.Policy().Load(out _)!;
        p.Remote.Should().BeTrue();
        p.Allow.Single().Cwd.Should().Be(Work);
    }

    [Fact]
    public async Task Connect_without_cwd_leaves_the_policy_alone()
    {
        (await Connect(new Http(HttpStatusCode.OK), "bkt_one")).Should().Be(0);
        Inbox.LoadToken().Should().Be("bkt_one");
        File.Exists(Inbox.PolicyPath).Should().BeFalse();
    }

    [Fact]
    public async Task Connect_with_a_missing_folder_or_a_refused_token_changes_nothing()
    {
        var http = new Http(HttpStatusCode.OK);
        (await Connect(http, "bkt_one", Path.Combine(_dir, "nope"))).Should().Be(1);
        http.Calls.Should().Be(0);
        (await Connect(new Http(HttpStatusCode.Unauthorized), "bkt_one", Work)).Should().Be(3);
        Inbox.LoadToken().Should().BeNull();
        File.Exists(Inbox.PolicyPath).Should().BeFalse();
    }

    [Fact]
    public async Task Connect_refuses_while_another_program_receives_but_can_add_a_folder_to_a_token_in_use()
    {
        await Connect(new Http(HttpStatusCode.OK), "bkt_one", Work);
        using var watch = Inbox.TryLock();
        (await Connect(new Http(HttpStatusCode.OK), "bkt_two", Work)).Should().Be(1);
        Inbox.LoadToken().Should().Be("bkt_one");

        var more = Directory.CreateDirectory(Path.Combine(_dir, "w", "tangkraft")).FullName;
        (await Connect(new Http(HttpStatusCode.OK), "bkt_one", more)).Should().Be(0);
        Inbox.Policy().Load(out _)!.Allow.Select(a => a.Cwd).Should().BeEquivalentTo(Work, more);
    }

    // ── policy edits ────────────────────────────────────────────────────────

    private int Edit(bool add, params string[] cwd) => InboxPolicyEdit.Apply(Inbox, cwd, [], remote: add ? true : null, add);
    private IEnumerable<string?> Allowed() => Inbox.Policy().Load(out _)!.Allow.Select(a => a.Cwd);

    [Fact]
    public void A_folder_can_be_allowed_and_disallowed_through_a_symlink()
    {
        var link = Path.Combine(_dir, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(_dir, "w"));
        var linked = Path.Combine(link, "havnen-app");

        Edit(true, Work).Should().Be(0);
        Edit(true, linked).Should().Be(0);
        Allowed().Should().ContainSingle("it is one folder");
        Edit(false, Work).Should().Be(0);
        Allowed().Should().BeEmpty();
        Edit(true, Work).Should().Be(0);
        Edit(false, linked).Should().Be(0);
        Allowed().Should().BeEmpty();
    }

    [Fact]
    public void Disallow_says_when_nothing_matched_and_can_remove_a_folder_that_is_gone()
    {
        var gone = Directory.CreateDirectory(Path.Combine(_dir, "w", "tangkraft")).FullName;
        Edit(true, Work, gone).Should().Be(0);
        Edit(false, Path.Combine(_dir, "w")).Should().Be(1);
        Allowed().Should().BeEquivalentTo(Work, gone);

        Directory.Delete(gone);
        Edit(false, gone).Should().Be(0);
        Allowed().Should().Equal(Work);
    }
}
