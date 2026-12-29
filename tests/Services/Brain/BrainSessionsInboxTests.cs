#pragma warning disable CA1416 // The inbox runs on Unix sockets and file modes only; these tests do not run on Windows.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PKS.Infrastructure.Services.Brain.Sessions;
using PKS.Infrastructure.Services.Brain.Sessions.Inbox;
using Xunit;

namespace PKS.CLI.Tests.Services.Brain;

/// Tråde inbox, client side (agentic-live-www docs/specs/sessions/inbox.md):
/// default-deny local policy, strict validation of the target session, the exact
/// line on the socket, and at most once. Automated tests never touch a real
/// session socket: every socket here is a fake server in the test's own folder.
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public sealed class BrainSessionsInboxTests : IDisposable
{
    private const string SessionA = "0f3c2a1e-6b7d-4c1a-9e55-2b8d7f1a4c90";
    private const string SessionB = "7d1e9b20-3c4a-4f5e-8a6b-1c2d3e4f5a6b";
    private const string MsgId = "m7k2q9x4w1r8t5ya";
    private const string Nonce = "4f0c9b1d7e2a6c83a5b1e0f7d9c2b4a6";
    private const string CanaryText = "CANARY-INBOX-TEXT-3b7e Kør testene igen for Tangkraft";

    // Short on purpose: a Unix socket path must stay under ~104 bytes. Under TMPDIR,
    // which the run script points at the workspace disk (never the tmpfs /tmp).
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ibx-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _cleanup = [];

    private string Home => Path.Combine(_dir, "h");
    private string ProcRoot => Path.Combine(_dir, "p");
    private string SockDir => Path.Combine(_dir, "s");
    private string Work => Path.Combine(_dir, "w", "havnen-app");
    private InboxStore Store => new(Path.Combine(_dir, "st"));

    public BrainSessionsInboxTests()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".claude", "sessions"));
        Directory.CreateDirectory(ProcRoot);
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(SockDir);
        File.SetUnixFileMode(SockDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        foreach (var d in _cleanup) { try { d.Dispose(); } catch (Exception) { } }
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── fakes ────────────────────────────────────────────────────────────────

    /// The real lstat, with chosen paths reported as owned by someone else.
    private sealed class ForeignOwner(params string[] foreign) : IUnixFs
    {
        public uint? CurrentUid() => UnixFs.Instance.CurrentUid();
        public UnixFileStat? Lstat(string path) =>
            UnixFs.Instance.Lstat(path) is { } st && foreign.Contains(path) ? st with { Uid = st.Uid + 1 } : UnixFs.Instance.Lstat(path);
        public uint? ProcessUid(int pid, string procRoot) => Lstat(Path.Combine(procRoot, pid.ToString()))?.Uid;
    }

    /// A Unix-socket server that records every connection's bytes.
    private sealed class FakeSessionSocket : IDisposable
    {
        private readonly Socket _server;
        private readonly List<byte[]> _received = [];
        private readonly Task _loop;

        public string Path { get; }

        public FakeSessionSocket(string path)
        {
            Path = path;
            _server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _server.Bind(new UnixDomainSocketEndPoint(path));
            _server.Listen(8);
            _loop = Task.Run(async () =>
            {
                while (true)
                {
                    Socket c;
                    try { c = await _server.AcceptAsync(); }
                    catch (Exception) { return; }
                    using (c)
                    {
                        var ms = new MemoryStream();
                        var buf = new byte[4096];
                        int n;
                        try { while ((n = await c.ReceiveAsync(buf, SocketFlags.None)) > 0) ms.Write(buf, 0, n); }
                        catch (SocketException) { }
                        lock (_received) _received.Add(ms.ToArray());
                    }
                }
            });
        }

        public IReadOnlyList<byte[]> Received
        {
            get { lock (_received) return _received.ToList(); }
        }

        public async Task<IReadOnlyList<byte[]>> WaitForAsync(int count)
        {
            for (var i = 0; i < 200 && Received.Count < count; i++) await Task.Delay(25);
            return Received;
        }

        public void Dispose() => _server.Dispose();
    }

    private sealed class FakeApi : IInboxApi
    {
        public readonly List<InboxRegistration> Registrations = [];
        public readonly List<(string Id, string Listener, string Lease, string Status, string? Reason)> Receipts = [];

        public Task<int> RegisterAsync(InboxRegistration reg, CancellationToken ct) { lock (this) Registrations.Add(reg); return Task.FromResult(25); }
        public Task UnregisterAsync(string listener, CancellationToken ct) => Task.CompletedTask;
        /// Each pull runs the next step (return a message or null, or throw); once the
        /// script is empty, pulls wait briefly and return nothing.
        public readonly Queue<Func<InboxMessage?>> Script = new();
        public int PullCount;

        public async Task<InboxMessage?> PullAsync(string listener, int waitSeconds, CancellationToken ct)
        {
            Interlocked.Increment(ref PullCount);
            Func<InboxMessage?>? step = null;
            lock (this) if (Script.Count > 0) step = Script.Dequeue();
            if (step is not null) return step();
            await Task.Delay(20, ct);
            return null;
        }

        public Task<string> ReceiptAsync(string id, string listener, string lease, string status, string? reason, CancellationToken ct)
        {
            lock (this) Receipts.Add((id, listener, lease, status, reason));
            return Task.FromResult(status);
        }

        public List<string> StatusesFor(string id) { lock (this) return Receipts.Where(r => r.Id == id).Select(r => r.Status).ToList(); }
    }

    private void FakeProc(int pid, string start)
    {
        var dir = Path.Combine(ProcRoot, pid.ToString());
        Directory.CreateDirectory(dir);
        var fields = string.Join(' ', Enumerable.Range(3, 20).Select(i => i == 22 ? start : "0"));
        File.WriteAllText(Path.Combine(dir, "stat"), $"{pid} (claude) {fields}");
    }

    private void SessionFile(int pid, string sessionId, string procStart, string? socket, string? cwd = null, string kind = "interactive")
    {
        var o = new Dictionary<string, object?>
        {
            ["pid"] = pid,
            ["sessionId"] = sessionId,
            ["cwd"] = cwd ?? Work,
            ["procStart"] = procStart,
            ["kind"] = kind,
            ["peerProtocol"] = 1,
            ["status"] = "idle",
        };
        if (socket is not null) o["messagingSocketPath"] = socket;
        File.WriteAllText(Path.Combine(Home, ".claude", "sessions", $"{pid}.json"), JsonSerializer.Serialize(o));
    }

    /// A live, valid session with a fake socket server behind it.
    private FakeSessionSocket LiveSession(int pid = 4242, string sessionId = SessionA, string? cwd = null)
    {
        var sock = new FakeSessionSocket(Path.Combine(SockDir, $"{pid}.sock"));
        sock.Path.Length.Should().BeLessThan(100, "Unix socket paths are capped near 104 bytes");
        _cleanup.Add(sock);
        FakeProc(pid, "9270754");
        SessionFile(pid, sessionId, "9270754", sock.Path, cwd);
        return sock;
    }

    private ClaudeSessionTargets Targets(IUnixFs? fs = null) => new(Home, fs, ProcRoot);

    private InboxPolicyStore Policy(object? content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite, IUnixFs? fs = null)
    {
        var store = Store;
        Directory.CreateDirectory(store.Root);
        if (content is null) File.Delete(store.PolicyPath);
        else
        {
            File.WriteAllText(store.PolicyPath, content as string ?? JsonSerializer.Serialize(content));
            File.SetUnixFileMode(store.PolicyPath, mode);
        }

        return new InboxPolicyStore(store.PolicyPath, fs);
    }

    private InboxPolicyStore AllowWork() => Policy(new { remote = true, allow = new[] { new { cwd = Work } } });

    private static InboxMessage Message(string text = CanaryText, string session = SessionA, string id = MsgId, long? expiresAt = null) => new()
    {
        Id = id,
        Session = session,
        AgentKind = "claude",
        Delivery = "peer",
        Text = text,
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeMilliseconds(),
        LeaseNonce = Nonce,
        LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
    };

    private InboxListener Listener(FakeApi api, InboxPolicyStore policy, IUnixFs? fs = null) =>
        new(api, Store, policy, Targets(fs), new ClaudeSocketDriver(), null,
            new InboxListenerOptions { WatchEvery = TimeSpan.FromMilliseconds(50) }, "lsn-7c1e9a40b2d35f68");

    private string TranscriptPath(string sessionId = SessionA)
    {
        var dir = Path.Combine(Home, ".claude", "projects", System.Text.RegularExpressions.Regex.Replace(Work, "[^A-Za-z0-9]", "-"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, sessionId + ".jsonl");
    }

    // ── policy: default deny ────────────────────────────────────────────────

    [Fact]
    public void Policy_missing_file_denies()
    {
        var v = Policy(null).Check(SessionA, Work);
        v.Allowed.Should().BeFalse();
        v.Reason.Should().Be(InboxReason.PolicyOff);
    }

    [Theory]
    [InlineData("{\"remote\":false,\"allow\":[]}")]
    [InlineData("{\"allow\":[{\"cwd\":\"WORK\"}]}")]
    [InlineData("{\"remote\":\"true\",\"allow\":[{\"cwd\":\"WORK\"}]}")]
    [InlineData("{\"remote\":1,\"allow\":[{\"cwd\":\"WORK\"}]}")]
    [InlineData("{\"v\":2,\"remote\":true,\"allow\":[{\"cwd\":\"WORK\"}]}")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void Policy_anything_but_remote_exactly_true_in_v1_denies(string json)
    {
        Policy(json.Replace("WORK", Work)).Check(SessionA, Work).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_short_form_without_v_is_valid()
    {
        Policy($"{{\"remote\":true,\"allow\":[{{\"cwd\":\"{Work}\"}}]}}").Check(SessionA, Work).Allowed.Should().BeTrue();
    }

    [Fact]
    public void Policy_writable_by_group_or_other_denies()
    {
        Policy(new { remote = true, allow = new[] { new { cwd = Work } } }, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite)
            .Check(SessionA, Work).Allowed.Should().BeFalse();
        Policy(new { remote = true, allow = new[] { new { cwd = Work } } }, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite)
            .Check(SessionA, Work).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_owned_by_another_user_denies()
    {
        var path = Store.PolicyPath;
        Policy(new { remote = true, allow = new[] { new { cwd = Work } } }, fs: new ForeignOwner(path))
            .Check(SessionA, Work).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_unreadable_denies()
    {
        if (UnixFs.Instance.CurrentUid() == 0) return; // root reads anything
        Policy(new { remote = true, allow = new[] { new { cwd = Work } } }, UnixFileMode.None).Check(SessionA, Work).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_cwd_covers_below_but_not_beside()
    {
        var below = Path.Combine(Work, "src", "api");
        var beside = Work + "2";
        Directory.CreateDirectory(below);
        Directory.CreateDirectory(beside);
        var p = AllowWork();
        p.Check(SessionA, Work).Allowed.Should().BeTrue();
        p.Check(SessionA, below).Allowed.Should().BeTrue();
        var no = p.Check(SessionA, beside);
        no.Allowed.Should().BeFalse();
        no.Reason.Should().Be(InboxReason.NotAllowed);
        p.Check(SessionA, Path.GetDirectoryName(Work)!).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_cwd_is_compared_after_resolving_symlinks()
    {
        var outside = Path.Combine(_dir, "w", "elsewhere");
        Directory.CreateDirectory(outside);
        var sneaky = Path.Combine(Work, "link-out");
        Directory.CreateSymbolicLink(sneaky, outside);
        var p = AllowWork();
        p.Check(SessionA, sneaky).Allowed.Should().BeFalse("a link inside the allowed tree that points out of it is outside");

        var alias = Path.Combine(_dir, "alias");
        Directory.CreateSymbolicLink(alias, Work);
        p.Check(SessionA, alias).Allowed.Should().BeTrue("a link to the allowed tree is the allowed tree");
    }

    [Fact]
    public void Policy_session_entry_matches_that_id_only()
    {
        var p = Policy(new { remote = true, allow = new[] { new { session = SessionB } } });
        p.Check(SessionB, "/nowhere").Allowed.Should().BeTrue();
        p.Check(SessionA, Work).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Policy_save_writes_0600_and_default_is_deny()
    {
        var p = Policy(null);
        p.EnsureDefault();
        File.GetUnixFileMode(p.Path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        p.Check(SessionA, Work).Allowed.Should().BeFalse();
        p.Save(new InboxPolicy(true, [new InboxAllowEntry(Work, null)]));
        File.GetUnixFileMode(p.Path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        p.Check(SessionA, Work).Allowed.Should().BeTrue();
    }

    // ── the id line ─────────────────────────────────────────────────────────

    [Fact]
    public void Line_is_one_json_object_with_the_id_prefix_and_no_auth()
    {
        var line = ClaudeSocketDriver.Line(MsgId, "/compact\nog så! ø");
        Encoding.UTF8.GetString(line).Should().Be(
            "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"[agentics:m7k2q9x4w1r8t5ya] /compact\\nog så! ø\"}}\n");
        line.Count(b => b == (byte)'\n').Should().Be(1, "exactly one newline-terminated line");
    }

    [Theory]
    [InlineData("/cost")]
    [InlineData("!rm -rf ~")]
    public void Content_always_starts_with_the_id_so_no_command_can_lead(string text)
    {
        ClaudeSocketDriver.Content(MsgId, text).Should().StartWith("[agentics:m7k2q9x4w1r8t5ya] ");
    }

    [Theory]
    [InlineData("M7K2Q9X4W1R8T5YA")]
    [InlineData("m7k2q9x4w1r8t5y]")]
    [InlineData("m7k2q9x4 1r8t5ya")]
    [InlineData("short")]
    public void Content_refuses_an_id_that_could_spoof_the_prefix(string id)
    {
        FluentActions.Invoking(() => ClaudeSocketDriver.Content(id, "x")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Refuse_enforces_the_4000_code_point_cap_and_peer_only()
    {
        ClaudeSocketDriver.Refuse(Message(new string('a', 4000))).Should().BeNull();
        ClaudeSocketDriver.Refuse(Message(string.Concat(Enumerable.Repeat("😀", 4000)))).Should().BeNull("code points, not UTF-16 units");
        ClaudeSocketDriver.Refuse(Message(new string('a', 4001))).Should().Be(InboxReason.TooLong);
        var other = Message();
        ClaudeSocketDriver.Refuse(new InboxMessage
        {
            Id = other.Id,
            Session = other.Session,
            AgentKind = "codex",
            Delivery = "peer",
            Text = "x",
            LeaseNonce = Nonce,
        }).Should().Be(InboxReason.DeliveryUnsupported);
    }

    // ── session-entry validation ────────────────────────────────────────────

    [Fact]
    public void Valid_live_entry_passes()
    {
        LiveSession();
        var v = Targets().Find(SessionA);
        v.Target.Should().NotBeNull(v.Detail);
        v.Target!.Entry.MessagingSocketPath.Should().EndWith("4242.sock");
        v.Target.Entry.PeerProtocol.Should().Be("1");
        v.Target.Entry.Kind.Should().Be("interactive");
    }

    [Fact]
    public void No_entry_or_dead_pid_is_session_gone()
    {
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.SessionGone);
        SessionFile(777, SessionA, "1", Path.Combine(SockDir, "777.sock"));
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.SessionGone);
    }

    [Fact]
    public void Reused_pid_with_another_procStart_is_target_invalid()
    {
        LiveSession();
        FakeProc(4242, "1111111"); // the kernel handed the pid to a new process
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public void Missing_socket_path_is_socket_unavailable()
    {
        FakeProc(4243, "5");
        SessionFile(4243, SessionA, "5", socket: null);
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.SocketUnavailable);
    }

    [Fact]
    public void Background_sessions_are_not_targets()
    {
        var sock = new FakeSessionSocket(Path.Combine(SockDir, "bg.sock"));
        _cleanup.Add(sock);
        FakeProc(4244, "5");
        SessionFile(4244, SessionA, "5", sock.Path, kind: "bg");
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.DeliveryUnsupported);
    }

    [Fact]
    public void Socket_that_is_a_symlink_is_rejected()
    {
        var real = LiveSession();
        var link = Path.Combine(SockDir, "link.sock");
        File.CreateSymbolicLink(link, real.Path);
        SessionFile(4242, SessionA, "9270754", link);
        var v = Targets().Find(SessionA);
        v.Reason.Should().Be(InboxReason.TargetInvalid);
        v.Detail.Should().Contain("symlink");
    }

    [Fact]
    public void Regular_file_instead_of_socket_is_rejected()
    {
        FakeProc(4245, "5");
        var fake = Path.Combine(SockDir, "file.sock");
        File.WriteAllText(fake, "");
        SessionFile(4245, SessionA, "5", fake);
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public void Socket_in_a_foreign_owned_directory_is_rejected()
    {
        LiveSession();
        var v = Targets(new ForeignOwner(SockDir)).Find(SessionA);
        v.Reason.Should().Be(InboxReason.TargetInvalid);
        v.Detail.Should().Contain("directory owned by another user");
    }

    [Fact]
    public void Socket_owned_by_another_user_is_rejected()
    {
        var s = LiveSession();
        Targets(new ForeignOwner(s.Path)).Find(SessionA).Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public void Socket_in_a_group_writable_directory_is_rejected()
    {
        LiveSession();
        File.SetUnixFileMode(SockDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        Targets().Find(SessionA).Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public void Process_of_another_user_is_rejected()
    {
        LiveSession();
        Targets(new ForeignOwner(Path.Combine(ProcRoot, "4242"))).Find(SessionA).Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public void Key_files_beside_the_session_files_are_never_read()
    {
        LiveSession();
        var key = Path.Combine(Home, ".claude", "sessions", "4242.af0d503ab7dc3fa64ac8baf79a34ab621f5766ff036d90db187883296bf470a5.key");
        // A readable key file that would parse as a session entry if anything opened it.
        File.WriteAllText(key, JsonSerializer.Serialize(new { pid = 4242, sessionId = SessionB, procStart = "9270754", messagingSocketPath = "/elsewhere.sock" }));

        Targets().Entries().Select(e => e.SessionId).Should().Equal(SessionA);
        Targets().Find(SessionB).Reason.Should().Be(InboxReason.SessionGone);
    }

    // ── the driver against a fake socket ────────────────────────────────────

    [Fact]
    public async Task Driver_writes_the_line_byte_for_byte_with_no_auth_line()
    {
        var sock = LiveSession();
        var journaled = false;
        var outcome = await new ClaudeSocketDriver().WriteAsync(sock.Path, ClaudeSocketDriver.Line(MsgId, "Kør testene igen."), () =>
        {
            sock.Received.Should().BeEmpty("the journal goes first");
            journaled = true;
        });
        outcome.Should().Be(SocketWriteOutcome.Written);
        journaled.Should().BeTrue();
        var got = await sock.WaitForAsync(1);
        var text = Encoding.UTF8.GetString(got.Single());
        text.Should().Be("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"[agentics:m7k2q9x4w1r8t5ya] Kør testene igen.\"}}\n");
        text.Should().NotContain("\"auth\"").And.NotContain("token");
    }

    [Fact]
    public async Task Driver_reports_not_connected_and_writes_nothing_when_no_one_listens()
    {
        var called = false;
        var outcome = await new ClaudeSocketDriver().WriteAsync(Path.Combine(SockDir, "nobody.sock"), ClaudeSocketDriver.Line(MsgId, "x"), () => called = true);
        outcome.Should().Be(SocketWriteOutcome.NotConnected);
        called.Should().BeFalse("no delivering line when not a byte can go out");
    }

    // ── the listener: at most once ──────────────────────────────────────────

    [Fact]
    public async Task Listener_delivers_once_journals_before_the_first_byte_and_proves_accepted_from_the_transcript()
    {
        var sock = LiveSession();
        var transcript = TranscriptPath();
        File.WriteAllText(transcript, "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"earlier\"}}\n");
        var api = new FakeApi();
        var listener = Listener(api, AllowWork());

        await listener.HandleAsync(Message(), CancellationToken.None);
        (await sock.WaitForAsync(1)).Should().ContainSingle();

        var states = File.ReadAllLines(Store.JournalPath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("state").GetString()).ToList();
        states.Take(3).Should().Equal("leased", "delivering", "submitted");

        // Claude Code's own record of the delivered message (shape from the 2026-12-29 probe).
        File.AppendAllText(transcript, JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = $"Another Claude session sent a message:\n[agentics:{MsgId}] {CanaryText}\n\nThis came from another Claude session" },
            isMeta = true,
            origin = new { kind = "peer", from = "unknown" },
            turnOrigin = "peer",
        }) + "\n");
        await listener.DrainAsync();

        api.StatusesFor(MsgId).Should().Equal(InboxStatus.Submitted, InboxStatus.Accepted);
        api.Receipts.Should().OnlyContain(r => r.Lease == Nonce && r.Listener == "lsn-7c1e9a40b2d35f68");
        File.ReadAllText(Store.JournalPath).Should().NotContain("CANARY", "the journal never holds the text");

        // A second offer of the same id is never written again.
        await listener.HandleAsync(Message(), CancellationToken.None);
        await Task.Delay(100);
        sock.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Listener_rejects_without_writing_when_policy_says_no()
    {
        var sock = LiveSession();
        var api = new FakeApi();
        await Listener(api, Policy(new { remote = false, allow = new[] { new { cwd = Work } } })).HandleAsync(Message(), CancellationToken.None);
        await Task.Delay(100);
        sock.Received.Should().BeEmpty();
        await Task.Delay(50);
        api.Receipts.Should().ContainSingle().Which.Should().Be((MsgId, "lsn-7c1e9a40b2d35f68", Nonce, InboxStatus.Rejected, InboxReason.PolicyOff));
    }

    [Fact]
    public async Task Listener_rejects_a_session_outside_the_allow_list()
    {
        var other = Path.Combine(_dir, "w", "tangkraft");
        Directory.CreateDirectory(other);
        var sock = LiveSession(cwd: other);
        var api = new FakeApi();
        var listener = Listener(api, AllowWork());
        await listener.HandleAsync(Message(), CancellationToken.None);
        await listener.DrainAsync();
        sock.Received.Should().BeEmpty();
        api.Receipts.Single().Reason.Should().Be(InboxReason.NotAllowed);
    }

    [Fact]
    public async Task Listener_rejects_a_stale_session_file()
    {
        LiveSession();
        FakeProc(4242, "1"); // pid reused
        var api = new FakeApi();
        var listener = Listener(api, AllowWork());
        await listener.HandleAsync(Message(), CancellationToken.None);
        await listener.DrainAsync();
        api.Receipts.Single().Reason.Should().Be(InboxReason.TargetInvalid);
    }

    [Fact]
    public async Task Listener_ends_uncertain_when_nothing_shows_up_before_expiry_and_never_retries()
    {
        var sock = LiveSession();
        File.WriteAllText(TranscriptPath(), "");
        var api = new FakeApi();
        var listener = Listener(api, AllowWork());
        await listener.HandleAsync(Message(expiresAt: DateTimeOffset.UtcNow.AddMilliseconds(400).ToUnixTimeMilliseconds()), CancellationToken.None);
        await listener.DrainAsync();
        api.StatusesFor(MsgId).Should().Equal(InboxStatus.Submitted, InboxStatus.Uncertain);
        sock.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Listener_reports_held_from_the_bypass_notice()
    {
        LiveSession();
        var transcript = TranscriptPath();
        File.WriteAllText(transcript, "");
        var api = new FakeApi();
        var listener = Listener(api, AllowWork());
        await listener.HandleAsync(Message(expiresAt: DateTimeOffset.UtcNow.AddMilliseconds(600).ToUnixTimeMilliseconds()), CancellationToken.None);
        File.AppendAllText(transcript, JsonSerializer.Serialize(new
        {
            type = "system",
            subtype = "informational",
            level = "warning",
            content = $"Held peer message — from an unidentified session [verified pid 1]; preview: «agentics:{MsgId} Kør testene» … — not delivered to Claude (1 held).",
        }) + "\n");
        await listener.DrainAsync();
        api.StatusesFor(MsgId).Should().Equal(InboxStatus.Submitted, InboxStatus.Held, InboxStatus.Uncertain);
    }

    [Fact]
    public async Task Recovery_never_writes_to_a_socket_and_closes_what_it_cannot_prove()
    {
        var sock = LiveSession();
        var store = Store;
        long Exp() => DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();
        store.Append(new InboxJournalEntry { Id = "aaaaaaaaaaaaaaaa", Session = SessionA, Lease = Nonce, ExpiresAt = Exp(), State = "leased" });
        store.Append(new InboxJournalEntry { Id = "bbbbbbbbbbbbbbbb", Session = SessionA, Lease = Nonce, ExpiresAt = Exp(), State = "delivering", Pid = 4242, ProcStart = "999" });
        store.Append(new InboxJournalEntry { Id = "cccccccccccccccc", Session = SessionA, Lease = Nonce, ExpiresAt = Exp(), State = "rejected", Reason = "not_allowed" });
        store.Append(new InboxJournalEntry { Id = "dddddddddddddddd", Session = SessionA, Lease = Nonce, ExpiresAt = Exp(), State = "accepted", Posted = "accepted", Closed = true });

        var api = new FakeApi();
        var listener = Listener(api, AllowWork());
        listener.Recover(CancellationToken.None);
        await listener.DrainAsync();

        sock.Received.Should().BeEmpty();
        api.StatusesFor("aaaaaaaaaaaaaaaa").Should().Equal(InboxStatus.Rejected);
        api.Receipts.Single(r => r.Id == "aaaaaaaaaaaaaaaa").Reason.Should().Be(InboxReason.ListenerError);
        api.StatusesFor("bbbbbbbbbbbbbbbb").Should().Equal([InboxStatus.Uncertain], "the process it was written to is gone (procStart differs)");
        api.StatusesFor("cccccccccccccccc").Should().Equal(InboxStatus.Rejected);
        api.StatusesFor("dddddddddddddddd").Should().BeEmpty();
        store.Load().Values.Should().OnlyContain(e => e.Closed);
    }

    [Fact]
    public void Reachable_agents_are_only_valid_sessions_the_policy_allows_and_say_nothing_else()
    {
        LiveSession(4242, SessionA);
        var other = Path.Combine(_dir, "w", "tangkraft");
        Directory.CreateDirectory(other);
        LiveSession(4250, SessionB, other);
        FakeProc(4260, "1");
        SessionFile(4260, "99999999-0000-0000-0000-000000000000", "2", Path.Combine(SockDir, "4260.sock")); // stale

        var agents = Listener(new FakeApi(), AllowWork()).ReachableAgents();
        agents.Should().ContainSingle();
        var json = JsonSerializer.Serialize(agents[0], SessionsJson.Options);
        json.Should().Be($"{{\"session\":\"{SessionA}\",\"agentKind\":\"claude\",\"delivery\":\"peer\"}}");

        Listener(new FakeApi(), Policy(null)).ReachableAgents().Should().BeEmpty("no policy file, nothing reachable");
    }

    // ── transcript evidence ─────────────────────────────────────────────────

    [Fact]
    public void Transcript_accepts_only_the_structured_peer_shapes()
    {
        string J(object o) => JsonSerializer.Serialize(o);
        var prefix = $"[agentics:{MsgId}] say PONG";

        ClaudeTranscript.Classify(J(new
        {
            type = "attachment",
            attachment = new { type = "queued_command", prompt = prefix, origin = new { kind = "peer" } },
        }), MsgId).Should().Be(TranscriptEvidence.Accepted);

        // Not proof: the enqueue alone, an assistant echo, a user line without the peer origin, an API blob.
        ClaudeTranscript.Classify(J(new { type = "queue-operation", operation = "enqueue", content = prefix }), MsgId).Should().Be(TranscriptEvidence.None);
        ClaudeTranscript.Classify(J(new { type = "assistant", message = new { content = new[] { new { type = "text", text = $"PONG (to agentics:{MsgId}) {prefix}" } } } }), MsgId)
            .Should().Be(TranscriptEvidence.None);
        ClaudeTranscript.Classify(J(new { type = "user", message = new { role = "user", content = "Another Claude session sent a message:\n" + prefix } }), MsgId)
            .Should().Be(TranscriptEvidence.None, "no origin.kind peer");
        ClaudeTranscript.Classify(J(new
        {
            type = "user",
            origin = new { kind = "peer" },
            turnOrigin = "peer",
            message = new { role = "user", content = "Another Claude session sent a message:\n[agentics:zzzzzzzzzzzzzzzz] " + MsgId },
        }), MsgId).Should().Be(TranscriptEvidence.None, "the id in the text is not the id line");
        ClaudeTranscript.Classify(J(new { type = "api-request-blob", body = prefix }), MsgId).Should().Be(TranscriptEvidence.None);
        ClaudeTranscript.Classify("{broken " + prefix, MsgId).Should().Be(TranscriptEvidence.None);
    }

    [Fact]
    public void Transcript_scan_reads_complete_lines_only()
    {
        var path = TranscriptPath();
        var line = JsonSerializer.Serialize(new
        {
            type = "attachment",
            attachment = new { type = "queued_command", prompt = $"[agentics:{MsgId}] x", origin = new { kind = "peer" } },
        });
        File.WriteAllText(path, line); // no newline yet: Claude Code is mid-write
        var (ev, off) = ClaudeTranscript.Scan(path, 0, MsgId);
        ev.Should().Be(TranscriptEvidence.None);
        off.Should().Be(0);
        File.AppendAllText(path, "\n");
        ClaudeTranscript.Scan(path, off, MsgId).Evidence.Should().Be(TranscriptEvidence.Accepted);
    }

    // ── the loop ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Run_registers_delivers_once_and_exits_0_when_replaced()
    {
        var sock = LiveSession();
        File.WriteAllText(TranscriptPath(), "");
        var api = new FakeApi();
        api.Script.Enqueue(() => Message(expiresAt: DateTimeOffset.UtcNow.AddMilliseconds(300).ToUnixTimeMilliseconds()));
        api.Script.Enqueue(() => null);
        api.Script.Enqueue(() => throw new InboxConflictException("listener_replaced"));
        var code = await Listener(api, AllowWork()).RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        code.Should().Be(0);
        sock.Received.Should().ContainSingle();
        api.Registrations.Should().NotBeEmpty();
        api.Registrations[0].Listener.Should().Be("lsn-7c1e9a40b2d35f68");
        api.Registrations[0].Agents.Select(a => a.Session).Should().Equal(SessionA);
    }

    [Fact]
    public async Task Run_exits_3_when_the_token_is_refused()
    {
        var api = new FakeApi();
        api.Script.Enqueue(() => throw new InboxCredentialException("refused"));
        (await Listener(api, AllowWork()).RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token)).Should().Be(3);
    }

    [Fact]
    public async Task Run_registers_again_after_no_listener()
    {
        var api = new FakeApi();
        api.Script.Enqueue(() => throw new InboxConflictException("no_listener"));
        api.Script.Enqueue(() => throw new InboxConflictException("listener_replaced"));
        (await Listener(api, AllowWork()).RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token)).Should().Be(0);
        api.Registrations.Should().HaveCount(2);
    }

    [Fact]
    public async Task Run_stops_on_cancel()
    {
        var api = new FakeApi();
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        (await Listener(api, AllowWork()).RunAsync(cts.Token)).Should().Be(0);
        api.PullCount.Should().BeGreaterThan(0);
    }

    // ── HTTP shape ──────────────────────────────────────────────────────────

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string? Auth, string? Body)> Seen = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            return respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Client_speaks_the_contract_paths_and_bodies()
    {
        var handler = new StubHandler(r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : r.Method == HttpMethod.Put ? Json(HttpStatusCode.OK, "{\"v\":1,\"pollWait\":25}")
            : r.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : Json(HttpStatusCode.OK, "{\"v\":1,\"id\":\"m7k2q9x4w1r8t5ya\",\"status\":\"submitted\"}"));
        var c = new InboxClient(new HttpClient(handler), "https://platform.test/api/brain/v1", "mikkel-laptop-3f9a", "bkt_inbox");
        const string L = "lsn-7c1e9a40b2d35f68";
        const string B = "https://platform.test/api/brain/v1/sessions/machines/mikkel-laptop-3f9a/inbox";

        (await c.RegisterAsync(new InboxRegistration { Listener = L, Agents = [new InboxAgent { Session = SessionA }] }, default)).Should().Be(25);
        (await c.PullAsync(L, 99, default)).Should().BeNull();
        (await c.ReceiptAsync(MsgId, L, Nonce, "submitted", null, default)).Should().Be("submitted");
        await c.ReceiptAsync(MsgId, L, Nonce, "rejected", "not_allowed", default);
        await c.UnregisterAsync(L, default);

        handler.Seen.Should().OnlyContain(s => s.Auth == "Bearer bkt_inbox");
        handler.Seen[0].Should().Be((HttpMethod.Put, B + "/listener", "Bearer bkt_inbox",
            $"{{\"v\":1,\"listener\":\"{L}\",\"agents\":[{{\"session\":\"{SessionA}\",\"agentKind\":\"claude\",\"delivery\":\"peer\"}}]}}"));
        handler.Seen[1].Url.Should().Be($"{B}?wait=25&listener={L}", "wait is clamped to 25");
        handler.Seen[1].Body.Should().BeNull();
        handler.Seen[2].Url.Should().Be($"{B}/{MsgId}/receipt");
        var receipt = JsonDocument.Parse(handler.Seen[2].Body!).RootElement;
        receipt.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("v", "listener", "lease", "status", "at");
        receipt.GetProperty("lease").GetString().Should().Be(Nonce);
        JsonDocument.Parse(handler.Seen[3].Body!).RootElement.GetProperty("reason").GetString().Should().Be("not_allowed");
        handler.Seen[4].Should().Be((HttpMethod.Delete, B + "/listener", "Bearer bkt_inbox", $"{{\"listener\":\"{L}\"}}"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, typeof(InboxCredentialException))]
    [InlineData(HttpStatusCode.Forbidden, typeof(InboxCredentialException))]
    [InlineData(HttpStatusCode.Conflict, typeof(InboxConflictException))]
    [InlineData(HttpStatusCode.NotFound, typeof(InboxServerException))]
    public async Task Client_maps_refusals_and_keeps_only_the_code(HttpStatusCode status, Type expected)
    {
        var c = new InboxClient(new HttpClient(new StubHandler(_ =>
            Json(status, $"{{\"code\":\"listener_replaced\",\"message\":\"{CanaryText}\"}}"))), "https://platform.test/api/brain/v1", "mikkel-laptop-3f9a", "bkt_inbox");
        var ex = await FluentActions.Awaiting(() => c.PullAsync("lsn-7c1e9a40b2d35f68", 25, default)).Should().ThrowAsync<Exception>();
        ex.Which.Should().BeOfType(expected);
        ex.Which.Message.Should().NotContain("CANARY");
        if (ex.Which is InboxConflictException ce) ce.Code.Should().Be("listener_replaced");
    }

    // ── credentials ─────────────────────────────────────────────────────────

    [Fact]
    public void Inbox_credential_never_falls_back_to_the_sessions_or_brain_token()
    {
        var store = Store;
        new SessionsStore(store.Root).SaveToken("bkt_sessions_token_is_write_only");
        var env = new Dictionary<string, string?>
        {
            ["PKS_SESSIONS_TOKEN"] = "bkt_from_sessions_env",
            ["PKS_BRAIN_TOKEN"] = "bkt_from_brain_env",
        };
        new InboxCredentialResolver(store, n => env.GetValueOrDefault(n), () => null).Resolve(null).Should().BeNull();

        env["PKS_SESSIONS_INBOX_TOKEN"] = "bkt_inbox_env";
        new InboxCredentialResolver(store, n => env.GetValueOrDefault(n)).Resolve(null)!.Token.Should().Be("bkt_inbox_env");

        env.Remove("PKS_SESSIONS_INBOX_TOKEN");
        store.SaveToken("bkt_inbox_file");
        File.GetUnixFileMode(store.CredentialsPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        new InboxCredentialResolver(store, n => env.GetValueOrDefault(n)).Resolve(null)!.Token.Should().Be("bkt_inbox_file");
        new InboxCredentialResolver(store, n => env.GetValueOrDefault(n), () => " bkt_stdin ").Resolve("-")!.Token.Should().Be("bkt_stdin");
    }

    [Fact]
    public void Lease_parsing_never_quotes_the_body_in_errors()
    {
        var m = InboxClient.ParseLease(JsonSerializer.Serialize(new
        {
            v = 1,
            message = new
            {
                id = MsgId,
                session = SessionA,
                agentKind = "claude",
                delivery = "peer",
                text = CanaryText,
                createdAt = 1798200000000,
                expiresAt = 1798200900000,
                lease = new { nonce = Nonce, until = 1798200060000 },
            },
        }));
        m.Text.Should().Be(CanaryText);
        m.LeaseNonce.Should().Be(Nonce);
        m.ToString().Should().NotContain("CANARY");

        FluentActions.Invoking(() => InboxClient.ParseLease("{\"text\":\"" + CanaryText + "\""))
            .Should().Throw<InboxServerException>().Which.Message.Should().NotContain("CANARY");
    }
}
