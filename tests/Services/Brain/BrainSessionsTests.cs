using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PKS.Infrastructure.Services.Brain;
using PKS.Infrastructure.Services.Brain.Asf;
using PKS.Infrastructure.Services.Brain.Sessions;
using PKS.Infrastructure.Services.Brain.Wrapped;
using Xunit;

namespace PKS.CLI.Tests.Services.Brain;

/// `pks brain sessions`: metadata only ever leaves the machine. Most of this file
/// is about that boundary; the rest is the incremental tick and the scheduler text.
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public sealed class BrainSessionsTests : IDisposable
{
    private const string ApiBase = "https://platform.test/api/brain/v1";
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    // Canaries: each stands for one kind of history that must never be uploaded.
    private const string CanaryPrompt = "CANARY-PROMPT-7f3a";
    private const string CanaryReply = "CANARY-REPLY-19bc";
    private const string CanaryToolOutput = "CANARY-TOOLOUT-55de";
    private const string CanaryFilePath = "CANARY-FILEPATH-a0e1";
    private const string CanaryMotif = "CANARY-MOTIF-c4c4";
    private const string CanaryTranscript = "CANARY-TRANSCRIPT-9e9e";
    private const string Secret = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pks-sessions-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private string Home => Path.Combine(_dir, "home");
    private SessionsStore Store => new(Path.Combine(_dir, "state"));

    public BrainSessionsTests()
    {
        Directory.CreateDirectory(Home);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeSession
    {
        public required string Id { get; init; }
        public string Tool { get; init; } = AsfSource.Claude;
        public string Cwd { get; init; } = "/home/mikkel/work/havnen-app";
        public string Slug { get; init; } = "-home-mikkel-work-havnen-app";
        public int Prompts { get; init; } = 4;
        public DateTime Modified { get; set; } = Now.UtcDateTime.AddHours(-1);
        public long Bytes { get; set; } = 1000;
        public string? Origin { get; init; }
        public string Path { get; set; } = "";
    }

    private sealed class FakeSource(string kind, List<FakeSession> sessions) : IAgentSessionSource
    {
        public int Reads;
        public int Discoveries;
        public string Kind => kind;
        public bool IsAvailable => true;
        public string Location => "fake";

        public IEnumerable<DiscoveredAgentSession> Discover(string? projectFilter = null)
        {
            Discoveries++;
            return sessions.Where(s => s.Tool == kind).Select(s => new DiscoveredAgentSession(kind, s.Id, s.Slug, s.Cwd, s.Path, s.Modified, s.Bytes)
            {
                Origin = s.Origin,
            });
        }

        public async IAsyncEnumerable<AsfEvent> ReadAsync(DiscoveredAgentSession session, ISecretMasker masker,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            await Task.Yield();
            var s = sessions.Single(x => x.Id == session.NativeSessionId);
            var t = Now.AddDays(-2);
            yield return new AsfEvent { Kind = AsfKind.SessionStart, Ts = t, Cwd = s.Cwd };
            for (var i = 0; i < s.Prompts; i++)
            {
                t = t.AddMinutes(5);
                yield return new AsfEvent { Kind = AsfKind.Prompt, Ts = t, Text = $"{CanaryPrompt} please fix the order flow, step {i}, token {Secret}" };
                yield return new AsfEvent { Kind = AsfKind.Assistant, Ts = t, Text = $"{CanaryReply} done with step {i}" };
                yield return new AsfEvent { Kind = AsfKind.ToolResult, Ts = t, Output = $"{CanaryToolOutput} 3 files changed" };
                yield return new AsfEvent { Kind = AsfKind.FileOp, Ts = t, Op = "edit", Path = $"{s.Cwd}/src/{CanaryFilePath}/order.ts" };
                yield return new AsfEvent { Kind = AsfKind.FileOp, Ts = t, Op = "read", Path = $"{s.Cwd}/{Secret}/notes.md" };
            }
        }

        public long? WriteRawBackup(DiscoveredAgentSession session, Stream destination) => null;
    }

    private sealed class FakeModel(string? notReady = null) : IWrappedModelClient
    {
        public int Completions;
        public int Embeds;
        public int Images;
        public readonly List<string> Prompts = [];
        public readonly List<string> EmbedInputs = [];

        public Task<string?> CheckReadyAsync(CancellationToken ct = default) => Task.FromResult(notReady);

        public Task<WrappedCompletion> CompleteAsync(string prompt, int maxTokens, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Completions);
            lock (Prompts) Prompts.Add(prompt);
            var reply = JsonSerializer.Serialize(new
            {
                title = "Ordreflow i havnen-app",
                summary = "Byggede ordreflowet og rettede valideringen.",
                topic = "Havnen ordreflow",
                motif = $"{CanaryMotif} a small harbour at dawn",
                tags = new[] { "frontend", "tests" },
                topics = new Dictionary<string, object> { ["0"] = new { name = "Havnen", about = "x" }, ["1"] = new { name = "Tangkraft", about = "y" } },
                areas = new Dictionary<string, object> { ["0"] = "Tangkraft" },
            });
            return Task.FromResult(new WrappedCompletion(reply, 10, 10));
        }

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Embeds);
            lock (EmbedInputs) EmbedInputs.AddRange(texts);
            IReadOnlyList<float[]> v = texts.Select((_, i) => new[] { 1f, i * 0.1f, 0.5f }).ToList();
            return Task.FromResult(v);
        }

        public Task<byte[]> ImageAsync(string prompt, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Images);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    /// Records every request; answers like the platform does.
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string? Auth, byte[] Body)> Requests = [];
        public Func<HttpRequestMessage, HttpResponseMessage?>? Override;
        public string MissingThumbs = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
            if (Override?.Invoke(request) is { } r) return r;
            var url = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && url.EndsWith("/live", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Put && url.Contains("/thumbs/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NoContent);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"rev\":\"r1\",\"unchanged\":false,\"missingThumbs\":{MissingThumbs}}}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static SessionsClient.TokenSource Token(string value = "bkt_test") => (_, _) => Task.FromResult<string?>(value);

    private List<FakeSession> Sessions(params FakeSession[] s)
    {
        var dir = Path.Combine(_dir, "transcripts");
        Directory.CreateDirectory(dir);
        foreach (var x in s)
        {
            x.Path = Path.Combine(dir, x.Id + ".jsonl");
            // A Claude-shaped transcript: the tick may read titles and the last reply from it.
            File.WriteAllLines(x.Path,
            [
                JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = $"{CanaryTranscript} prompt" } }),
                JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = new[] { new { type = "text", text = $"{CanaryTranscript} reply" } } } }),
            ]);
        }

        return s.ToList();
    }

    private async Task<(SessionsTickResult Result, RecordingHandler Http, FakeModel Model, FakeSource Source)> TickAsync(
        List<FakeSession> sessions, bool dryRun = false, int maxModelCalls = 40, RecordingHandler? http = null, FakeModel? model = null,
        bool images = false, FakeSource? source = null)
    {
        http ??= new RecordingHandler();
        model ??= new FakeModel();
        source ??= new FakeSource(AsfSource.Claude, sessions);
        var codex = new FakeSource(AsfSource.Codex, sessions);
        var tick = new SessionsTick([source, codex], model, new SecretMasker(), null, new SessionsClient(new HttpClient(http)));
        var res = await tick.RunAsync(new SessionsTickOptions
        {
            Store = Store,
            Machine = "laptop-3f9a",
            Label = "Mikkels laptop",
            Home = Home,
            Now = Now,
            MaxModelCalls = maxModelCalls,
            Images = images,
            DryRun = dryRun,
            ApiBase = ApiBase,
            Token = Token(),
            ProcRoot = Path.Combine(_dir, "proc"),
        });
        return (res, http, model, source);
    }

    // ── the allow-list ───────────────────────────────────────────────────────

    [Fact]
    public void Record_serialises_exactly_the_allow_listed_fields()
    {
        var r = new SessionsRecord
        {
            Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c",
            Tool = "claude",
            Title = "t",
            Cwd = "/home/mikkel/work/havnen-app",
            Tab = "havnen ordre",
            Thh = "a1b2c3d4e5f60718",
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(r, SessionsJson.Options));
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(SessionsJson.RecordFields);
        SessionsJson.RecordFields.Should().HaveCount(16);

        var slice = JsonDocument.Parse(JsonSerializer.Serialize(new SessionsSlice(), SessionsJson.Options));
        slice.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("v", "label", "builtAt", "sessions");
        var live = JsonDocument.Parse(JsonSerializer.Serialize(new SessionsLive(), SessionsJson.Options));
        live.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("v", "open", "last");
    }

    [Fact]
    public void Golden_fixtures_round_trip()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "fixtures", "sessions");
        foreach (var (file, type) in new[] { ("machine-slice.v1.json", typeof(SessionsSlice)), ("live.v1.json", typeof(SessionsLive)) })
        {
            var text = File.ReadAllText(Path.Combine(dir, file));
            var back = JsonSerializer.Serialize(JsonSerializer.Deserialize(text, type, SessionsJson.Options), type, SessionsJson.Options);
            JsonNodeEquals(text, back).Should().BeTrue($"{file} must round-trip unchanged");
        }

        var s = JsonSerializer.Deserialize<SessionsSlice>(File.ReadAllText(Path.Combine(dir, "machine-slice.v1.json")), SessionsJson.Options)!;
        s.Sessions.Should().HaveCount(2);
        s.Sessions[1].Tab.Should().BeNull();
        s.Sessions[1].Thh.Should().BeNull();
    }

    private static bool JsonNodeEquals(string a, string b) =>
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(a), System.Text.Json.Nodes.JsonNode.Parse(b));

    [Fact]
    public async Task No_prompt_reply_tool_output_path_or_motif_text_reaches_the_server()
    {
        var sessions = Sessions(
            new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" },
            new FakeSession { Id = "0193c0de-7a1b-7c2d-8e3f-405162738495", Tool = AsfSource.Codex, Prompts = 7 });

        var (res, http, model, _) = await TickAsync(sessions);
        res.Slice.Sessions.Should().HaveCount(2);
        model.Prompts.Should().Contain(p => p.Contains(CanaryPrompt), "the model does see prompts — that is how summaries are made");

        var canaries = new[] { CanaryPrompt, CanaryReply, CanaryToolOutput, CanaryFilePath, CanaryMotif, CanaryTranscript };
        http.Requests.Should().NotBeEmpty();
        foreach (var r in http.Requests)
        {
            var body = Encoding.UTF8.GetString(r.Body);
            foreach (var c in canaries)
            {
                body.Should().NotContain(c, $"{r.Method} {r.Url} must carry metadata only");
                r.Url.Should().NotContain(c);
            }
        }

        var bundle = File.ReadAllText(Store.BundlePath);
        foreach (var c in canaries) bundle.Should().NotContain(c);

        // And every uploaded record has only allow-listed keys.
        var slicePut = http.Requests.Single(r => r.Method == HttpMethod.Put && r.Url.EndsWith("/machines/laptop-3f9a", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(slicePut.Body);
        foreach (var rec in doc.RootElement.GetProperty("sessions").EnumerateArray())
            rec.EnumerateObject().Select(p => p.Name).Should().BeSubsetOf(SessionsJson.RecordFields);
        slicePut.Auth.Should().Be("Bearer bkt_test");
    }

    [Fact]
    public async Task Secrets_in_prompts_and_paths_are_masked_before_any_model_sees_them()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" }, new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6d" });
        var (_, _, model, _) = await TickAsync(sessions, dryRun: true);
        model.Prompts.Should().NotBeEmpty();
        model.EmbedInputs.Should().NotBeEmpty();
        model.Prompts.Should().OnlyContain(p => !p.Contains(Secret));
        model.EmbedInputs.Should().OnlyContain(p => !p.Contains(Secret));
        foreach (var f in Directory.EnumerateFiles(Store.Root, "*", SearchOption.AllDirectories))
            File.ReadAllText(f).Should().NotContain(Secret, $"{f} is a local cache, but still must not hold the secret");
    }

    [Fact]
    public void Scheduled_script_finds_pks_when_run_through_dotnet()
    {
        SessionsSchedule.Launcher(null, "/home/mikkel/.dotnet/tools/pks").Should().Be(("/home/mikkel/.dotnet/tools/pks", ""));
        SessionsSchedule.Launcher("/opt/pks/pks", "/usr/share/dotnet/dotnet").Should().Be(("/opt/pks/pks", ""));
        var (exe, prefix) = SessionsSchedule.Launcher(null, "/usr/share/dotnet/dotnet");
        SessionsSchedule.ShellScript(exe, prefix).Should().Contain("exec /usr/share/dotnet/dotnet dnx pks-cli --yes -- brain sessions --quiet --no-login");
    }

    [Fact]
    public async Task Titles_never_fall_back_to_prompt_text()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        var (res, _, _, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 0);
        var r = res.Slice.Sessions.Single();
        r.Title.Should().Be("havnen-app");
        r.Summary.Should().BeEmpty();
        r.Title.Should().NotContain(CanaryPrompt);
    }

    // ── incremental build ────────────────────────────────────────────────────

    [Fact]
    public async Task A_tick_records_what_the_server_holds_for_the_live_push()
    {
        const string id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c";
        var (res, _, _, _) = await TickAsync(Sessions(new FakeSession { Id = id }));
        var state = Store.LoadServerState()!;
        state.Slice.Should().BeEquivalentTo(res.Slice.Sessions.ToDictionary(s => s.Id, s => s.Last));
        state.Live.Should().BeEquivalentTo(res.Live);
        Store.ClearDiffBase();
        Store.LoadServerState().Should().NotBeNull("a missing picture does not make the live push blind");
    }

    [Fact]
    public async Task Unchanged_session_is_not_read_again_and_costs_no_model_call()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        var first = await TickAsync(sessions);
        first.Model.Completions.Should().BeGreaterThan(0);
        first.Result.SlicePut.Should().BeTrue();

        var source = new FakeSource(AsfSource.Claude, sessions);
        var model = new FakeModel();
        var second = await TickAsync(sessions, model: model, source: source);
        source.Reads.Should().Be(0);
        model.Completions.Should().Be(0);
        model.Embeds.Should().Be(0);
        second.Result.ModelCalls.Should().Be(0);

        // Unchanged slice: no slice PUT, the live PUT still goes.
        second.Result.SliceUnchanged.Should().BeTrue();
        second.Http.Requests.Should().ContainSingle();
        second.Http.Requests[0].Url.Should().EndWith("/live");
    }

    [Fact]
    public async Task Changed_session_is_re_read_and_re_summarised()
    {
        var s = new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" };
        var sessions = Sessions(s);
        await TickAsync(sessions);
        s.Modified = s.Modified.AddMinutes(1);
        s.Bytes += 10;
        var sessions2 = new List<FakeSession> { new() { Id = s.Id, Prompts = 5, Modified = s.Modified, Bytes = s.Bytes, Path = s.Path } };
        var (res, _, model, source) = await TickAsync(sessions2);
        source.Reads.Should().BeGreaterThan(0);
        model.Completions.Should().Be(1);
        res.Slice.Sessions.Single().Prompts.Should().Be(5);
    }

    [Fact]
    public async Task Summary_budget_is_respected_and_the_rest_still_ship()
    {
        var sessions = Sessions(Enumerable.Range(0, 5)
            .Select(i => new FakeSession { Id = $"aaaaaaaa-0000-0000-0000-00000000000{i}", Modified = Now.UtcDateTime.AddHours(-i - 1) }).ToArray());
        var (res, _, model, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 2);
        model.Completions.Should().BeLessThanOrEqualTo(3, "two summaries plus at most one label call");
        res.Summarised.Should().Be(2);
        res.PendingSummaries.Should().Be(3);
        res.Slice.Sessions.Should().HaveCount(5);
        res.Slice.Sessions.Count(r => r.Summary.Length > 0).Should().Be(2);
    }

    [Fact]
    public async Task Model_not_ready_still_ships_metadata()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        var (res, _, model, _) = await TickAsync(sessions, dryRun: true, model: new FakeModel("not signed in to Foundry"));
        model.Completions.Should().Be(0);
        res.ModelProblem.Should().Contain("Foundry");
        res.Slice.Sessions.Should().ContainSingle();
    }

    [Fact]
    public async Task Dry_run_writes_files_but_no_bundle_and_no_request()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        var (res, http, _, _) = await TickAsync(sessions, dryRun: true);
        http.Requests.Should().BeEmpty();
        File.Exists(Store.BundlePath).Should().BeFalse();
        File.Exists(Path.Combine(res.DryRunDir!, "slice.json")).Should().BeTrue();
        File.Exists(Path.Combine(res.DryRunDir!, "live.json")).Should().BeTrue();
    }

    [Fact]
    public async Task Short_sessions_agent_ids_and_runner_slugs_are_left_out()
    {
        var sessions = Sessions(
            new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" },
            new FakeSession { Id = "bbbbbbbb-1111-2222-3333-444444444444", Prompts = 2 },
            new FakeSession { Id = "agent-a1b2c3d4e5f6" },
            new FakeSession { Id = "cccccccc-1111-2222-3333-444444444444", Slug = "-tmp-pks-runner-job" });
        var (res, _, _, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 0);
        res.Slice.Sessions.Select(s => s.Id).Should().Equal("3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c");
    }

    [Fact]
    public async Task Rescued_copies_are_not_resumable()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c", Origin = "docker:vol" });
        var (res, _, _, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 0);
        res.Slice.Sessions.Single().Resumable.Should().BeFalse();
    }

    // ── open now ─────────────────────────────────────────────────────────────

    private void FakeProcess(int pid, string sessionId, string procStart, string? actualStart = null, string? kind = null)
    {
        var dir = Path.Combine(Home, ".claude", "sessions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{pid}.json"), JsonSerializer.Serialize(new
        {
            pid,
            sessionId,
            procStart,
            kind = kind ?? "interactive",
            cwd = "/home/mikkel/work/havnen-app",
        }));
        var proc = Path.Combine(_dir, "proc", pid.ToString());
        Directory.CreateDirectory(proc);
        var fields = string.Join(' ', Enumerable.Range(3, 20).Select(i => i == 22 ? (actualStart ?? procStart) : "0"));
        File.WriteAllText(Path.Combine(proc, "stat"), $"{pid} (claude (x) y) {fields}");
    }

    [Fact]
    public void Open_sessions_require_a_live_pid_with_the_recorded_start_time_and_skip_background()
    {
        FakeProcess(101, "open-0000-1111", "5555");
        FakeProcess(102, "reused-0000-2222", "6666", actualStart: "9999");
        FakeProcess(103, "bg-0000-3333", "7777", kind: "bg");
        File.WriteAllText(Path.Combine(Home, ".claude", "sessions", "104.json"),
            JsonSerializer.Serialize(new { pid = 104, sessionId = "dead-0000-4444", procStart = "1" }));

        var open = new SessionLiveState(Home).OpenSessions(Path.Combine(_dir, "proc"));
        open.Should().BeEquivalentTo("open-0000-1111");
    }

    [Fact]
    public void ProcStart_counts_fields_after_the_last_parenthesis()
    {
        var stat = "4242 (my (odd) name) S " + string.Join(' ', Enumerable.Range(4, 19).Select(i => i == 22 ? "123456" : i.ToString()));
        SessionLiveState.ProcStart(stat).Should().Be("123456");
        SessionLiveState.ProcStart("garbage").Should().BeEmpty();
    }

    [Fact]
    public async Task Open_session_with_few_prompts_is_kept_and_listed_live()
    {
        FakeProcess(201, "dddddddd-1111-2222-3333-444444444444", "42");
        var sessions = Sessions(new FakeSession { Id = "dddddddd-1111-2222-3333-444444444444", Prompts = 1 });
        var (res, _, _, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 0);
        res.Open.Should().Be(1);
        res.Live.Open.Should().Equal("dddddddd-1111-2222-3333-444444444444");
        res.Slice.Sessions.Should().ContainSingle();
    }

    // ── credentials and transport ────────────────────────────────────────────

    [Fact]
    public async Task Credential_order_never_uses_PKS_BRAIN_TOKEN()
    {
        var env = new Dictionary<string, string?> { ["PKS_BRAIN_TOKEN"] = "bkt_brain_full" };
        var resolver = new SessionsCredentialResolver(Store, k => env.GetValueOrDefault(k));
        (await resolver.ResolveAsync(null, allowLogin: false)).Should().BeNull();

        Store.SaveToken("bkt_stored");
        (await resolver.ResolveAsync(null, false))!.Token.Should().Be("bkt_stored");
        env["PKS_SESSIONS_TOKEN"] = "bkt_env";
        (await resolver.ResolveAsync(null, false))!.Token.Should().Be("bkt_env");
        (await resolver.ResolveAsync("bkt_flag", false))!.Token.Should().Be("bkt_flag");
    }

    [Fact]
    public async Task Interactive_login_is_only_tried_when_allowed()
    {
        var calls = 0;
        var resolver = new SessionsCredentialResolver(Store, _ => null, (_, _) => { calls++; return Task.FromResult<string?>("kc-bearer"); });
        (await resolver.ResolveAsync(null, allowLogin: false)).Should().BeNull();
        calls.Should().Be(0);
        (await resolver.ResolveAsync(null, allowLogin: true))!.Origin.Should().Be("login");
    }

    [Fact]
    public void Stored_token_is_owner_only()
    {
        if (OperatingSystem.IsWindows()) return;
        Store.SaveToken("bkt_x");
        File.GetUnixFileMode(Store.CredentialsPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task A_401_is_retried_once_with_a_fresh_credential_then_reported_as_refused()
    {
        var http = new RecordingHandler { Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var forced = 0;
        SessionsClient.TokenSource token = (force, _) => { if (force) forced++; return Task.FromResult<string?>("bkt_x"); };
        var client = new SessionsClient(new HttpClient(http));
        var act = () => client.PutLiveAsync(ApiBase, "laptop-3f9a", "{}", token);
        await act.Should().ThrowAsync<SessionsCredentialException>();
        http.Requests.Should().HaveCount(2);
        forced.Should().Be(1);
    }

    [Fact]
    public async Task A_401_followed_by_success_goes_through()
    {
        var n = 0;
        var http = new RecordingHandler { Override = _ => n++ == 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null };
        var client = new SessionsClient(new HttpClient(http));
        (await client.PutLiveAsync(ApiBase, "laptop-3f9a", "{}", Token())).Should().BeTrue();
        http.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Server_error_is_a_server_exception_and_live_404_means_no_slice()
    {
        var http = new RecordingHandler { Override = r => new HttpResponseMessage(r.RequestUri!.AbsolutePath.EndsWith("/live") ? HttpStatusCode.NotFound : HttpStatusCode.InsufficientStorage) };
        var client = new SessionsClient(new HttpClient(http));
        (await client.PutLiveAsync(ApiBase, "laptop-3f9a", "{}", Token())).Should().BeFalse();
        await FluentActions.Awaiting(() => client.PutSliceAsync(ApiBase, "laptop-3f9a", "{}", Token()))
            .Should().ThrowAsync<SessionsServerException>();
    }

    [Fact]
    public async Task Missing_thumbs_are_uploaded_when_the_server_asks_for_them()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        // First tick (dry run) caches the summary and its motif.
        await TickAsync(sessions, dryRun: true);
        var prompt = WrappedPipeline.ImagePrompt($"{CanaryMotif} a small harbour at dawn");
        var path = Store.Work.BlobPath("images", WrappedPrompts.Hash(FoundryWrappedModelClient.ImageModel, FoundryWrappedModelClient.ImageSize, prompt), ".webp");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var webp = Encoding.ASCII.GetBytes("RIFF0000WEBPVP8 fake");
        File.WriteAllBytes(path, webp);
        var thh = WrappedJson.ThumbHash(webp);

        var http = new RecordingHandler { MissingThumbs = $"[{{\"id\":\"3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c\",\"thh\":\"{thh}\"}}]" };
        var (res, _, model, _) = await TickAsync(sessions, http: http);
        model.Images.Should().Be(0, "images are off; an existing cached picture still ships");
        res.Slice.Sessions.Single().Thh.Should().Be(thh);
        res.ThumbsSent.Should().Be(1);
        var put = http.Requests.Single(r => r.Url.Contains("/thumbs/"));
        put.Url.Should().EndWith("/machines/laptop-3f9a/thumbs/3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c");
        put.Body.Should().Equal(webp);
    }

    [Fact]
    public async Task A_seeded_thumb_ships_without_a_summary_or_a_model_call()
    {
        var sessions = Sessions(new FakeSession { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c" });
        var dir = Path.Combine(Store.Root, "seed", "thumbs");
        Directory.CreateDirectory(dir);
        var webp = Encoding.ASCII.GetBytes("RIFF0000WEBPVP8 seeded");
        File.WriteAllBytes(Path.Combine(dir, "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c.webp"), webp);
        var thh = WrappedJson.ThumbHash(webp);

        var http = new RecordingHandler { MissingThumbs = $"[{{\"id\":\"3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c\",\"thh\":\"{thh}\"}}]" };
        var (res, _, model, _) = await TickAsync(sessions, http: http, maxModelCalls: 0);
        model.Images.Should().Be(0);
        res.Slice.Sessions.Single().Thh.Should().Be(thh);
        res.ThumbsSent.Should().Be(1);
        http.Requests.Single(r => r.Url.Contains("/thumbs/")).Body.Should().Equal(webp);
    }

    [Fact]
    public void A_seed_thumb_with_a_path_like_id_or_over_the_limit_is_ignored()
    {
        var dir = Path.Combine(Store.Root, "seed", "thumbs");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "big-session-0001.webp"), new byte[SessionsJson.MaxThumbBytes + 1]);
        Store.SeedThumbPath("big-session-0001").Should().BeNull();
        Store.SeedThumbPath("../../etc/passwd").Should().BeNull();
        Store.SeedThumbPath("no-such-session-01").Should().BeNull();
    }

    private const string ThumbSession = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c";

    private async Task<string> CachedThumbAsync(List<FakeSession> sessions)
    {
        await TickAsync(sessions, dryRun: true);
        var prompt = WrappedPipeline.ImagePrompt($"{CanaryMotif} a small harbour at dawn");
        var path = Store.Work.BlobPath("images", WrappedPrompts.Hash(FoundryWrappedModelClient.ImageModel, FoundryWrappedModelClient.ImageSize, prompt), ".webp");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var webp = Encoding.ASCII.GetBytes("RIFF0000WEBPVP8 fake");
        File.WriteAllBytes(path, webp);
        return WrappedJson.ThumbHash(webp);
    }

    [Fact]
    public async Task A_thumb_that_fails_to_upload_is_re_sent_on_the_next_tick()
    {
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        var thh = await CachedThumbAsync(sessions);
        var fail = true;
        var http = new RecordingHandler
        {
            MissingThumbs = $"[{{\"id\":\"{ThumbSession}\",\"thh\":\"{thh}\"}}]",
            Override = r => fail && r.RequestUri!.AbsolutePath.Contains("/thumbs/") ? throw new HttpRequestException("network down") : null,
        };

        var (first, _, _, _) = await TickAsync(sessions, http: http);
        first.SlicePut.Should().BeTrue();
        first.ThumbsSent.Should().Be(0);
        first.Problems.Should().Contain(p => p.Contains("network down"));
        Store.LoadBundle().Should().BeNull("the server does not hold the whole slice yet");

        fail = false;
        var (second, _, _, _) = await TickAsync(sessions, http: http);
        second.SliceUnchanged.Should().BeFalse();
        second.SlicePut.Should().BeTrue();
        second.ThumbsSent.Should().Be(1);
        Store.LoadBundle().Should().NotBeNull();

        var (third, _, _, _) = await TickAsync(sessions, http: http);
        third.SlicePut.Should().BeFalse("everything was delivered; the diff base is current again");
    }

    [Fact]
    public async Task Live_404_makes_the_tick_re_send_the_slice_and_retry_live()
    {
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        var http = new RecordingHandler();
        await TickAsync(sessions, http: http);
        Store.LoadBundle().Should().NotBeNull();

        var lost = true;
        http.Override = r =>
        {
            if (lost && r.RequestUri!.AbsolutePath.EndsWith("/live", StringComparison.Ordinal)) { lost = false; return new HttpResponseMessage(HttpStatusCode.NotFound); }
            return null;
        };
        http.Requests.Clear();
        var (res, _, _, _) = await TickAsync(sessions, http: http);
        res.SliceUnchanged.Should().BeTrue();
        res.SlicePut.Should().BeTrue("the server lost the slice");
        res.LivePut.Should().BeTrue();
        http.Requests.Select(r => r.Url.EndsWith("/live") ? "live" : "slice").Should().Equal("live", "slice", "live");
        Store.LoadBundle().Should().NotBeNull();
    }

    [Fact]
    public async Task Claude_ai_title_used_as_fallback_is_masked()
    {
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        File.AppendAllLines(sessions[0].Path,
            [JsonSerializer.Serialize(new { type = "ai-title", aiTitle = $"Deploy with {Secret}" })]);
        var (res, _, _, _) = await TickAsync(sessions, dryRun: true, maxModelCalls: 0);
        var r = res.Slice.Sessions.Single();
        r.Title.Should().StartWith("Deploy with");
        JsonSerializer.Serialize(res.Slice, SessionsJson.Options).Should().NotContain(Secret);
    }

    private sealed class FakeBrainTokens(string value) : PKS.Infrastructure.Services.Brain.IBrainTokenResolver
    {
        public Task<PKS.Infrastructure.Services.Brain.BrainToken?> ResolveAsync(PKS.Infrastructure.Services.Brain.BrainTokenRequest request, CancellationToken ct = default) =>
            Task.FromResult<PKS.Infrastructure.Services.Brain.BrainToken?>(new(value, "login"));
    }

    [Fact]
    public async Task Status_remote_lists_machines_with_a_Keycloak_bearer_not_the_stored_sessions_token()
    {
        Store.SaveToken("bkt_sessions_stored");
        var runner = new PKS.Commands.Brain.SessionsRunner(null!, [], null!, null!, null!, new FakeBrainTokens("kc-access-token"), null!);
        var endpoint = new PKS.Infrastructure.Services.Discovery.BrainEndpoint("https://platform.test", ApiBase, "", "", null, null, false);
        var settings = new PKS.Commands.Brain.BrainSessionsStatusSettings { StateDir = Store.Root, NoLogin = true, Remote = true, Token = "bkt_sessions_flag" };
        var http = new RecordingHandler { Override = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") } };
        await new SessionsClient(new HttpClient(http)).ListMachinesAsync(ApiBase, runner.KeycloakTokens(settings, endpoint));
        http.Requests.Single().Auth.Should().Be("Bearer kc-access-token");
    }

    // ── live push beside the tick ────────────────────────────────────────────

    private sealed class NoLiveApi : ISessionsLiveApi
    {
        public Task<bool> PutLiveAsync(SessionsLive live, CancellationToken ct) => throw new InvalidOperationException("nothing should be sent");
    }

    private Task<LiveRound> PushRoundAsync() =>
        new SessionsLivePush(Store, Home, new NoLiveApi(), () => { }, () => Now, procRoot: Path.Combine(_dir, "proc")).RoundAsync(default);

    [Fact]
    public async Task A_tick_sends_the_same_last_as_the_live_push_so_an_idle_session_costs_no_push()
    {
        FakeProcess(301, ThumbSession, "42");
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        var at = Now.AddMinutes(-3);
        File.SetLastWriteTimeUtc(sessions[0].Path, at.UtcDateTime);

        var (res, _, _, _) = await TickAsync(sessions, maxModelCalls: 0);
        res.Live.Last[ThumbSession].Should().Be(at.ToUnixTimeMilliseconds());
        res.Slice.Sessions.Single().Last.Should().BeLessThan(at.ToUnixTimeMilliseconds(), "the slice keeps the last prompt");
        (await PushRoundAsync()).Should().Be(LiveRound.Nothing);

        // Closed: neither the tick nor the push moves it back.
        File.Delete(Path.Combine(Home, ".claude", "sessions", "301.json"));
        for (var i = 0; i < 2; i++)
        {
            (res, _, _, _) = await TickAsync(sessions, maxModelCalls: 0);
            res.Live.Open.Should().BeEmpty();
            res.Live.Last[ThumbSession].Should().Be(at.ToUnixTimeMilliseconds());
        }

        (await PushRoundAsync()).Should().Be(LiveRound.Nothing);
    }

    [Fact]
    public async Task The_tick_sends_what_is_open_when_it_uploads_and_holds_the_upload_lock_only_then()
    {
        FakeProcess(302, ThumbSession, "42");
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        var free = new List<(string Call, bool Free)>();
        var http = new RecordingHandler
        {
            Override = r =>
            {
                var live = r.RequestUri!.AbsolutePath.EndsWith("/live", StringComparison.Ordinal);
                using var l = Store.TryUploadLock();
                free.Add((live ? "live" : "slice", l is not null));
                if (!live) File.Delete(Path.Combine(Home, ".claude", "sessions", "302.json")); // closed while the slice is on its way
                return null;
            },
        };
        var (res, _, _, _) = await TickAsync(sessions, http: http, maxModelCalls: 0);
        res.Live.Open.Should().BeEmpty();
        free.Should().Equal(("slice", true), ("live", false));
        Store.TryUploadLock().Should().NotBeNull();
    }

    [Fact]
    public async Task A_failed_upload_does_not_make_the_next_tick_read_everything_again()
    {
        var sessions = Sessions(new FakeSession { Id = ThumbSession });
        var http = new RecordingHandler { Override = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        var source = new FakeSource(AsfSource.Claude, sessions);
        await FluentActions.Awaiting(() => TickAsync(sessions, http: http, source: source, maxModelCalls: 0)).Should().ThrowAsync<SessionsServerException>();
        source.Reads.Should().Be(1);
        Store.LoadBundle().Should().BeNull();

        http.Override = null;
        var (res, _, _, _) = await TickAsync(sessions, http: http, source: source, maxModelCalls: 0);
        source.Reads.Should().Be(1);
        res.SlicePut.Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_credential_is_asked_about_before_any_work()
    {
        Store.SaveConfig(new SessionsConfig { Machine = "laptop-3f9a", Label = "Mikkels laptop", Server = "https://platform.test" });
        var source = new FakeSource(AsfSource.Claude, []);
        var model = new FakeModel();
        var http = new RecordingHandler { Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
        var discovery = new Moq.Mock<PKS.Infrastructure.Services.Discovery.IAgenticPlatformDiscovery>();
        Moq.ReturnsExtensions.ThrowsAsync(discovery.Setup(d => d.BrainAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>())), new HttpRequestException("none"));
        var runner = new PKS.Commands.Brain.SessionsRunner(null!, [source], model, new SecretMasker(), new SessionsClient(new HttpClient(http)), null!, discovery.Object);
        var settings = new PKS.Commands.Brain.BrainSessionsPushSettings { StateDir = Store.Root, Token = "bkt_test", NoLogin = true, Quiet = true };

        // Never uploaded: the first tick asks too.
        (await runner.TickAsync(settings)).Should().Be(3);
        // The server holds a slice, but refused last time.
        Store.SaveServerState(new SessionsServerState());
        (await runner.TickAsync(settings)).Should().Be(3);
        (await runner.CheckCredentialAsync(settings, default)).Should().Be(3, "watch then starts none of its parts");
        http.Requests.Should().HaveCount(6, "one live PUT and its 401 retry each time").And.OnlyContain(r => r.Url.EndsWith("/live"));
        source.Discoveries.Should().Be(0);

        http.Override = null;
        http.Requests.Clear();
        (await runner.CheckCredentialAsync(settings, default)).Should().Be(0);
        (await runner.CheckCredentialAsync(settings, default)).Should().Be(0);
        http.Requests.Should().ContainSingle("an accepted credential is not asked about again");
        Store.LoadStatus().Refused.Should().BeFalse();
    }

    // ── records ──────────────────────────────────────────────────────────────

    [Fact]
    public void Clean_strips_control_characters_and_caps_length()
    {
        SessionsRecords.Clean("a\u0000b\u001bc\nd\te", 100).Should().Be("a b c d e");
        SessionsRecords.Clean(new string('x', 80), 70).Should().HaveLength(70).And.EndWith("…");
    }

    [Fact]
    public void Records_with_relative_cwd_or_bad_ids_are_dropped()
    {
        var ok = new SessionsFacts { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c", Tool = "claude", Cwd = "/home/mikkel/work/havnen-app", Project = "havnen-app", First = 1, Last = 2, Prompts = 3 };
        SessionsRecords.Build(ok, "t", "s", ["a"], "", "", [], null).Should().NotBeNull();
        SessionsRecords.Build(ok with { Cwd = "work/havnen-app" }, "t", "s", [], "", "", [], null).Should().BeNull();
        SessionsRecords.Build(ok with { Id = "short" }, "t", "s", [], "", "", [], null).Should().BeNull();
        SessionsRecords.Build(ok with { Tool = "cursor" }, "t", "s", [], "", "", [], null).Should().BeNull();
    }

    [Fact]
    public void Related_is_capped_and_limited_to_the_slice()
    {
        var f = new SessionsFacts { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c", Tool = "claude", Cwd = "/home/mikkel/x", Project = "x", First = 1, Last = 2, Prompts = 3 };
        var rel = Enumerable.Range(0, 9).Select(i => $"rrrrrrrr-{i}").Append(f.Id).ToList();
        var r = SessionsRecords.Build(f, "t", "", [], "", "", rel, null)!;
        r.Related.Should().HaveCount(6).And.NotContain(f.Id);
        var slice = SessionsRecords.Slice("L", 1, [r]);
        slice.Sessions.Single().Related.Should().BeEmpty("none of them is in the slice");
    }

    [Fact]
    public void Content_hash_ignores_builtAt()
    {
        var f = new SessionsFacts { Id = "3f2a9c1e-5b7d-4e21-9a0c-1d2e3f4a5b6c", Tool = "claude", Cwd = "/home/mikkel/x", Project = "x", First = 1, Last = 2, Prompts = 3 };
        var r = SessionsRecords.Build(f, "t", "", [], "", "", [], null)!;
        SessionsJson.ContentHash(SessionsRecords.Slice("L", 1, [r])).Should().Be(SessionsJson.ContentHash(SessionsRecords.Slice("L", 999, [r])));
    }

    // ── schedule and lock ────────────────────────────────────────────────────

    [Fact]
    public void Tick_script_and_schedules_run_every_five_minutes_without_login()
    {
        var script = "/home/mikkel/.pks-cli/brain/daemon/sessions-tick.sh";
        var five = SessionsSchedule.ParseInterval("5m");
        five.Should().Be(TimeSpan.FromMinutes(5));
        SessionsSchedule.ParseInterval("1h").Should().Be(TimeSpan.FromHours(1));

        SessionsSchedule.ShellScript("/usr/bin/pks").Should().Contain("brain sessions --quiet --no-login");
        SessionsSchedule.ShellScript("/usr/bin/pks").Should().NotContain("PKS_BRAIN_TOKEN");
        SessionsSchedule.CronLine(script, five).Should().Be($"*/5 * * * * {script}");
        SessionsSchedule.SchTasksCreateArgs(script, five).Should().Contain("/sc minute /mo 5");
        SessionsSchedule.WatchHint("pks", five).Should().Contain("tmux").And.Contain("brain sessions watch");
    }

    private static SessionsInstallPlan Plan(DaemonScheduler s, params string[] existing) =>
        SessionsSchedule.Plan(s, "/home/mikkel/.pks-cli/brain", "/home/mikkel", "/usr/bin/pks", "", TimeSpan.FromMinutes(5), "/home/mikkel/x.log", existing.Contains);

    [Fact]
    public void Systemd_runs_watch_as_a_service_that_always_restarts()
    {
        var p = Plan(DaemonScheduler.Systemd);
        p.Watches.Should().BeTrue();
        p.ScriptBody.Should().Contain("exec /usr/bin/pks brain sessions watch --interval 5m --quiet --no-login");
        var unit = p.Units.Should().ContainSingle().Which;
        unit.Path.Should().EndWith("pks-brain-sessions.service");
        unit.Body.Should().Contain($"ExecStart={p.Script}").And.Contain("Restart=always").And.Contain("Type=simple").And.Contain("WantedBy=default.target");
        p.Before.Should().BeEmpty();
        p.Remove.Should().BeEmpty();
        p.Commands.Select(c => c.Args).Should().Equal("--user daemon-reload", "--user enable pks-brain-sessions.service", "--user restart pks-brain-sessions.service");
    }

    [Fact]
    public void Systemd_install_moves_away_from_the_old_timer()
    {
        const string timer = "/home/mikkel/.config/systemd/user/pks-brain-sessions.timer";
        SessionsSchedule.SystemdPath("/home/mikkel", "pks-brain-sessions.timer").Should().Be(timer);
        var tick = SessionsSchedule.ScriptPath("/home/mikkel/.pks-cli/brain", false);
        var p = Plan(DaemonScheduler.Systemd, timer, tick);
        p.Before.Should().Equal(("systemctl", "--user disable --now pks-brain-sessions.timer"));
        p.Remove.Should().Equal(timer, tick);
    }

    [Fact]
    public void Launchd_keeps_watch_alive_and_replaces_a_loaded_agent()
    {
        var agent = SessionsSchedule.LaunchAgentPath("/home/mikkel");
        Plan(DaemonScheduler.Launchd).Before.Should().BeEmpty();
        var p = Plan(DaemonScheduler.Launchd, agent);
        p.Units.Single().Body.Should().Contain("<key>KeepAlive</key><true/>").And.Contain("sessions-watch.sh").And.NotContain("StartInterval");
        p.Before.Single().Args.Should().StartWith("bootout gui/").And.NotContain("$(");
        p.Commands.Single().Args.Should().StartWith("bootstrap gui/").And.EndWith(agent);
    }

    [Theory]
    [InlineData(DaemonScheduler.Cron)]
    [InlineData(DaemonScheduler.SchTasks)]
    public void Cron_and_task_scheduler_only_get_the_tick(DaemonScheduler s)
    {
        var p = Plan(s);
        p.Watches.Should().BeFalse();
        p.ScriptBody.Should().Contain("brain sessions --quiet --no-login").And.NotContain("watch");
        p.Remove.Should().BeEmpty();
    }

    [Fact]
    public void The_lock_prevents_overlapping_ticks()
    {
        using var first = Store.TryLock();
        first.Should().NotBeNull();
        Store.TryLock().Should().BeNull();
        first!.Dispose();
        using var again = Store.TryLock();
        again.Should().NotBeNull();
    }
}
