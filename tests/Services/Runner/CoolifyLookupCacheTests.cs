using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// The broker's Coolify lookup against a fake Coolify that throttles the way arvo's does
/// (Laravel <c>throttle:api</c>, 429 with <c>Retry-After</c>, an HTML body without
/// <c>Accept: application/json</c>).
///
/// What these pin down is the failure of December 2026: a throttled lookup was logged and swallowed,
/// and the job was registered with no applications, or applications with a blank environment, as if
/// that were the truth. The deploy then failed with "Proxy returned HTTP 404 for environment
/// 'production'", which names the wrong cause.
/// </summary>
public class CoolifyLookupCacheTests
{
    private const string Arvo = "https://projects.kjeldager.io";
    private const string Hetzner = "https://projects.si14agents.com";

    // ── fake Coolify ────────────────────────────────────────────────────────────────────────────

    private sealed class FakeCoolify : HttpMessageHandler
    {
        public readonly ConcurrentDictionary<string, int> Hits = new();
        public readonly ConcurrentQueue<string> AcceptHeaders = new();

        /// <summary>Responses to give before the real one, per path ("429" or "html429").</summary>
        public readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Before = new();

        /// <summary>Paths that answer 429 forever.</summary>
        public readonly HashSet<string> AlwaysThrottled = new();

        /// <summary>When set, every request waits on it — to hold concurrent callers in flight.</summary>
        public TaskCompletionSource? Gate;

        public List<object> Apps = new();
        public List<(string Uuid, string Name, List<(int Id, string Name)> Envs)> Projects = new();

        public int Total => Hits.Values.Sum();
        public int HitsOn(string path) => Hits.TryGetValue(path, out var n) ? n : 0;
        public int ProjectDetailHits => Hits.Where(h => h.Key.StartsWith("/api/v1/projects/")).Sum(h => h.Value);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Hits.AddOrUpdate(path, 1, (_, n) => n + 1);
            AcceptHeaders.Enqueue(string.Join(",", request.Headers.Accept.Select(a => a.MediaType)));

            if (Gate != null)
                await Gate.Task.WaitAsync(ct);

            if (AlwaysThrottled.Contains(path))
                return Throttled(html: true);

            if (Before.TryGetValue(path, out var queue) && queue.TryDequeue(out var scripted))
                return Throttled(html: scripted == "html429");

            if (path == "/api/v1/applications")
                return Json(Apps);
            if (path == "/api/v1/projects")
                return Json(Projects.Select(p => new { id = 1, uuid = p.Uuid, name = p.Name, description = (string?)null }));
            if (path.StartsWith("/api/v1/projects/"))
            {
                var uuid = path["/api/v1/projects/".Length..];
                var project = Projects.FirstOrDefault(p => p.Uuid == uuid);
                if (project.Uuid == null)
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"Project not found.\"}") };
                return Json(new
                {
                    uuid = project.Uuid,
                    name = project.Name,
                    environments = project.Envs.Select(e => new { id = e.Id, name = e.Name, project_id = 1 })
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"Not found.\"}") };
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        private static HttpResponseMessage Throttled(bool html)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = html
                    ? new StringContent("<!DOCTYPE html><html><head><title>Too Many Requests</title></head></html>", Encoding.UTF8, "text/html")
                    : new StringContent("{\"message\":\"Too Many Attempts.\"}", Encoding.UTF8, "application/json")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            response.Headers.Add("X-RateLimit-Limit", "200");
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return response;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static object App(string uuid, string name, int envId, string repo = "pksorensen/pks-agent-video", string branch = "main")
        => new
        {
            uuid,
            name,
            fqdn = $"https://{name}",
            git_repository = repo,
            git_branch = branch,
            environment_id = envId,
            environment_name = (string?)null // Coolify 4.5 — what arvo sends
        };

    private sealed record Harness(
        CoolifyLookupService Sut, FakeCoolify Fake, ManualClock Clock, List<TimeSpan> Delays, List<string> Trace);

    private static Harness Build(FakeCoolify? fake = null, params CoolifyInstance[] instances)
    {
        fake ??= new FakeCoolify();
        if (instances.Length == 0)
            instances = new[] { new CoolifyInstance { Url = Arvo, Token = "arvo-token" } };

        var config = new Mock<ICoolifyConfigurationService>();
        config.Setup(c => c.ListInstancesAsync()).ReturnsAsync(instances.ToList());

        var clock = new ManualClock();
        var delays = new List<TimeSpan>();
        var trace = new List<string>();

        var sut = new CoolifyLookupService(
            config.Object,
            new Mock<ICoolifyApiService>(MockBehavior.Strict).Object, // the cached path must not use it
            NullLogger<CoolifyLookupService>.Instance,
            new HttpClient(fake),
            new CoolifyLookupOptions(),
            clock,
            (d, _) => { lock (delays) delays.Add(d); return Task.CompletedTask; },
            new Random(42));
        sut.Diagnostics = msg => { lock (trace) trace.Add(msg); };

        return new Harness(sut, fake, clock, delays, trace);
    }

    /// <summary>arvo's shape: the video app sits in environment 38 of the third of ten projects.</summary>
    private static FakeCoolify ArvoLike()
    {
        var fake = new FakeCoolify();
        fake.Apps.Add(App("k8vchqiqk2jxkswhmrttctxw", "video.agentics.dk", 38));
        fake.Apps.Add(App("other-1", "linkedin.agentics.dk", 20, repo: "pksorensen/pks-agent-linkedin"));
        for (var i = 0; i < 10; i++)
        {
            var envs = new List<(int, string)> { (i * 10 + 1, "staging") };
            if (i == 2) envs.Add((38, "production"));
            if (i == 5) envs.Add((20, "production"));
            fake.Projects.Add(($"proj-{i}", $"project {i}", envs));
        }
        return fake;
    }

    // ── retry ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Throttled_ThenOk_HonoursRetryAfter_AndReturnsTheNamedEnvironment()
    {
        var fake = ArvoLike();
        fake.Before["/api/v1/applications"] = new ConcurrentQueue<string>(new[] { "html429", "429" });
        var h = Build(fake);

        var apps = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        apps.Should().ContainSingle();
        apps[0].Uuid.Should().Be("k8vchqiqk2jxkswhmrttctxw");
        apps[0].EnvironmentName.Should().Be("production");
        fake.HitsOn("/api/v1/applications").Should().Be(3, "two 429s and the answer");

        h.Delays.Should().HaveCount(2);
        h.Delays.Should().OnlyContain(d => d >= TimeSpan.FromSeconds(7) && d < TimeSpan.FromSeconds(10),
            "Retry-After: 7 is honoured, plus bounded jitter");
        h.Trace.Should().Contain(l => l.Contains("HTTP 429") && l.Contains("retry 1/"));
        fake.AcceptHeaders.Should().OnlyContain(a => a == "application/json",
            "without it Laravel renders its 429 as HTML");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ThrottledForGood_WithNoCache_FailsLoudly_InsteadOfReturningAnEmptyList()
    {
        var fake = ArvoLike();
        fake.AlwaysThrottled.Add("/api/v1/applications");
        var h = Build(fake);

        var act = () => h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        var error = (await act.Should().ThrowAsync<CoolifyLookupException>()).Which;
        error.RateLimited.Should().BeTrue();
        error.Retryable.Should().BeTrue();
        error.Message.Should().Contain("rate-limited (429) after").And.Contain("attempts");
        error.Message.Should().Contain("pksorensen/pks-agent-video@main");

        fake.HitsOn("/api/v1/applications").Should().BeLessThanOrEqualTo(new CoolifyLookupOptions().MaxRetries + 1,
            "retries are bounded");
        h.Delays.Aggregate(TimeSpan.Zero, (a, d) => a + d).Should().BeLessThanOrEqualTo(new CoolifyLookupOptions().MaxTotalWait);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ProjectDetailThrottled_NeverRegistersABlankEnvironment()
    {
        var fake = ArvoLike();
        fake.AlwaysThrottled.Add("/api/v1/projects/proj-2");
        var h = Build(fake);

        var act = () => h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        var error = (await act.Should().ThrowAsync<CoolifyLookupException>()).Which;
        error.Message.Should().Contain("429").And.Contain("38");
    }

    // ── cache ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ColdLookup_FetchesOnlyTheProjectsItNeeds_AndAWarmOneSendsNothing()
    {
        var fake = ArvoLike();
        var h = Build(fake);

        await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        fake.HitsOn("/api/v1/applications").Should().Be(1);
        fake.HitsOn("/api/v1/projects").Should().Be(1);
        fake.ProjectDetailHits.Should().Be(3, "the walk stops at proj-2, where environment 38 lives");
        fake.Total.Should().Be(5, "the old lookup sent 1 + (1 + 10 + 10) + 10 here, and ~110 on arvo");

        var before = fake.Total;
        h.Clock.Advance(TimeSpan.FromMinutes(4));
        var again = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        again.Single().EnvironmentName.Should().Be("production");
        fake.Total.Should().Be(before, "inside the TTL a dispatch costs no requests at all");
        h.Trace.Last().Should().Contain("apps=cached").And.Contain("requests=0");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ConcurrentDispatches_ShareOneFetch()
    {
        var fake = ArvoLike();
        fake.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build(fake);

        var lookups = Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main")))
            .ToList();

        // Let all six reach the cache before the first request is answered.
        await Task.Delay(200);
        fake.Gate.SetResult();
        var results = await Task.WhenAll(lookups);

        results.Should().OnlyContain(r => r.Count == 1 && r[0].EnvironmentName == "production");
        fake.HitsOn("/api/v1/applications").Should().Be(1, "six dispatches, one application list");
        fake.HitsOn("/api/v1/projects").Should().Be(1);
        fake.HitsOn("/api/v1/projects/proj-2").Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task RefreshFails_ServesTheStaleList()
    {
        var fake = ArvoLike();
        var h = Build(fake);
        await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        h.Clock.Advance(TimeSpan.FromMinutes(40)); // past both TTLs
        fake.AlwaysThrottled.Add("/api/v1/applications");
        fake.AlwaysThrottled.Add("/api/v1/projects/proj-2");

        var apps = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        apps.Should().ContainSingle();
        apps[0].EnvironmentName.Should().Be("production", "a stale name is a known-good name; a blank one is a lie");
        h.Trace.Should().Contain(l => l.Contains("stale application list"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task AppCreatedAfterTheCacheWasFilled_IsFoundAtOnce()
    {
        var fake = ArvoLike();
        var h = Build(fake);
        (await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-booking", "main")).Should().BeEmpty();

        // Someone creates the booking app a minute later, in an existing environment.
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        fake.Apps.Add(App("new-booking", "booking.agentics.dk", 20, repo: "pksorensen/pks-agent-booking"));

        var apps = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-booking", "main");

        apps.Should().ContainSingle().Which.EnvironmentName.Should().Be("production");
        fake.HitsOn("/api/v1/applications").Should().Be(2, "the miss invalidated the cached list once");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task RepositoriesWithNoApp_DoNotRefetchOnEveryDispatch()
    {
        var fake = ArvoLike();
        var h = Build(fake);

        for (var i = 0; i < 10; i++)
        {
            (await h.Sut.FindAllAppsAsync("pksorensen", "no-app-here", "main")).Should().BeEmpty();
            h.Clock.Advance(TimeSpan.FromSeconds(2));
        }

        fake.HitsOn("/api/v1/applications").Should().Be(1,
            "a miss refetches only once the cached list is older than the minimum refresh interval");
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task ForcedRefresh_PicksUpANewEnvironmentInAProjectAlreadyCached()
    {
        var fake = ArvoLike();
        var h = Build(fake);
        await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        fake.Projects[2].Envs.Add((99, "preview"));
        fake.Apps.Add(App("video-preview", "preview.video.agentics.dk", 99));

        var apps = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main", forceRefresh: true);

        apps.Select(a => (a.Uuid, a.EnvironmentName)).Should().BeEquivalentTo(new[]
        {
            ("k8vchqiqk2jxkswhmrttctxw", "production"),
            ("video-preview", "preview")
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task TokenAndRole_ComeFromTheCurrentConfig_NotFromTheCache()
    {
        var fake = ArvoLike();
        var instance = new CoolifyInstance { Url = Arvo, Token = "arvo-token" };
        var h = Build(fake, instance);
        await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        instance.Role = CoolifyInstanceRoles.Standby;
        var apps = await h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        apps.Single().InstanceRole.Should().Be(CoolifyInstanceRoles.Standby);
        apps.Single().Token.Should().Be("arvo-token");
    }

    // ── instances ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task PrimaryFails_StandbyAnswers_TheLookupFails_RatherThanOfferTheStandbyAlone()
    {
        var fake = ArvoLike();
        fake.AlwaysThrottled.Add("/api/v1/applications");
        var h = Build(fake,
            new CoolifyInstance { Url = Arvo, Token = "arvo-token" },
            new CoolifyInstance { Url = Hetzner, Token = "hetzner-token", Role = CoolifyInstanceRoles.Standby });

        // Both instances hit the same fake, so both are throttled; what matters is that the primary is.
        var act = () => h.Sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");
        (await act.Should().ThrowAsync<CoolifyLookupException>()).Which.InstanceUrl.Should().Be(Arvo);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task StandbyFails_PrimaryAnswers_TheLookupSucceedsAndSaysSo()
    {
        var primary = ArvoLike();
        var standby = new FakeCoolify();
        standby.AlwaysThrottled.Add("/api/v1/applications");
        var router = new RoutingHandler(new() { [new Uri(Arvo).Host] = primary, [new Uri(Hetzner).Host] = standby });

        var config = new Mock<ICoolifyConfigurationService>();
        config.Setup(c => c.ListInstancesAsync()).ReturnsAsync(new List<CoolifyInstance>
        {
            new() { Url = Arvo, Token = "arvo-token" },
            new() { Url = Hetzner, Token = "hetzner-token", Role = CoolifyInstanceRoles.Standby }
        });
        var trace = new List<string>();
        var sut = new CoolifyLookupService(config.Object, new Mock<ICoolifyApiService>().Object,
            NullLogger<CoolifyLookupService>.Instance, new HttpClient(router), new CoolifyLookupOptions(),
            new ManualClock(), (_, _) => Task.CompletedTask, new Random(1))
        { Diagnostics = trace.Add };

        var apps = await sut.FindAllAppsAsync("pksorensen", "pks-agent-video", "main");

        apps.Should().ContainSingle().Which.InstanceUrl.Should().Be(Arvo);
        trace.Should().Contain(l => l.Contains("standby instance") && l.Contains(Hetzner));
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, FakeCoolify> _byHost;
        public RoutingHandler(Dictionary<string, FakeCoolify> byHost) => _byHost = byHost;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => new HttpMessageInvoker(_byHost[request.RequestUri!.Host]).SendAsync(request, ct);
    }

    // ── token store: failure + relookup ─────────────────────────────────────────────────────────

    private static CoolifyAppMatch Match(string name, string uuid) => new()
    {
        Name = name,
        Uuid = uuid,
        EnvironmentName = "production",
        InstanceUrl = Arvo,
        WebhookUrl = $"{Arvo}/api/v1/deploy?uuid={uuid}",
        Token = "arvo-token"
    };

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Relookup_ReplacesAFailure_AndIsGated()
    {
        var clock = new ManualClock();
        var store = new CoolifyTokenStore(clock);
        var calls = 0;
        store.RegisterRelookup("job-1", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new List<CoolifyAppMatch> { Match("video.agentics.dk", "k8vc") });
        });
        store.RegisterLookupFailure("job-1", new CoolifyLookupFailure("Coolify API rate-limited (429) after 6 attempts", true, true, 7));

        (await store.TryRelookupAsync("job-1")).Should().BeTrue();
        store.GetLookupFailure("job-1").Should().BeNull();
        store.ResolveByJobIdAndEnvironment("job-1", "production").App!.Uuid.Should().Be("k8vc");

        (await store.TryRelookupAsync("job-1")).Should().BeFalse("the deploy action polls every 15 s; each poll must not refetch");
        clock.Advance(CoolifyTokenStore.MinRelookupInterval);
        (await store.TryRelookupAsync("job-1")).Should().BeTrue();
        calls.Should().Be(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Relookup_ConcurrentCallersShareOneRun_AndAFailureIsRecorded()
    {
        var store = new CoolifyTokenStore(new ManualClock());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.RegisterRelookup("job-2", async () =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            throw new CoolifyLookupException("Coolify API rate-limited (429) after 6 attempts in 70s on x", Arvo, true, 6, TimeSpan.FromSeconds(12));
        });

        var a = store.TryRelookupAsync("job-2");
        var b = store.TryRelookupAsync("job-2");
        release.SetResult();
        (await Task.WhenAll(a, b)).Should().OnlyContain(ran => ran);

        calls.Should().Be(1);
        var failure = store.GetLookupFailure("job-2")!;
        failure.RateLimited.Should().BeTrue();
        failure.RetryAfterSeconds.Should().Be(12);
        failure.Message.Should().Contain("after 6 attempts");
    }

    // ── broker: what the job actually receives ──────────────────────────────────────────────────

    private static HttpClient ClientFor(string socketPath) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    });

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AskTokenAsync(
        GitCredentialServer server, JobTokenService tokens, string jobId, string query)
    {
        using var http = ClientFor(server.SocketPath);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost/coolify/token?{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            tokens.CreateToken("pksorensen", "pks-agent-video", "main", "production", "", jobId));
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task FailedLookup_TheJobGets503WithTheReason_NotA404()
    {
        var tokens = new JobTokenService();
        var store = new CoolifyTokenStore();
        var log = new List<string>();
        await using var server = new GitCredentialServer(new Mock<IGitHubAuthenticationService>().Object,
            Guid.NewGuid().ToString("n")[..8], msg => { lock (log) log.Add(msg); }, tokens, store);
        await server.StartAsync();

        store.RegisterRelookup("job-3", () => throw new CoolifyLookupException(
            "Coolify lookup for pksorensen/pks-agent-video@main failed: Coolify API rate-limited (429) after 6 attempts in 70s on https://projects.kjeldager.io/api/v1/applications",
            Arvo, true, 6, TimeSpan.FromSeconds(9)));
        store.RegisterLookupFailure("job-3", new CoolifyLookupFailure("dispatch-time failure", true, true, 9));

        var (status, body) = await AskTokenAsync(server, tokens, "job-3", "environment=production");

        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        body.GetProperty("error").GetString().Should().Be("coolify lookup failed");
        body.GetProperty("detail").GetString().Should().Contain("rate-limited (429) after 6 attempts",
            "the relookup ran and its failure is what the job sees");
        body.GetProperty("retryable").GetBoolean().Should().BeTrue();
        body.GetProperty("retry_after_seconds").GetInt32().Should().Be(9);
        lock (log) log.Should().Contain(l => l.Contains("LOOKUP FAILED (503)"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task FailedAtDispatch_RecoveredByRelookup_TheJobGetsItsApp()
    {
        var tokens = new JobTokenService();
        var store = new CoolifyTokenStore();
        await using var server = new GitCredentialServer(new Mock<IGitHubAuthenticationService>().Object,
            Guid.NewGuid().ToString("n")[..8], _ => { }, tokens, store);
        await server.StartAsync();

        store.RegisterRelookup("job-4", () => Task.FromResult(new List<CoolifyAppMatch> { Match("video.agentics.dk", "k8vc") }));
        store.RegisterLookupFailure("job-4", new CoolifyLookupFailure("rate-limited at dispatch", true, true, 7));

        var (status, body) = await AskTokenAsync(server, tokens, "job-4", "environment=production");

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("webhook_url").GetString().Should().EndWith("uuid=k8vc");
        body.GetProperty("available_environments").GetArrayLength().Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Medium")]
    public async Task NamedAppCreatedAfterDispatch_IsResolvedByRelookup()
    {
        var tokens = new JobTokenService();
        var store = new CoolifyTokenStore();
        await using var server = new GitCredentialServer(new Mock<IGitHubAuthenticationService>().Object,
            Guid.NewGuid().ToString("n")[..8], _ => { }, tokens, store);
        await server.StartAsync();

        store.RegisterAll("job-5", new[] { Match("video.agentics.dk", "k8vc") });
        store.RegisterRelookup("job-5", () => Task.FromResult(new List<CoolifyAppMatch>
        {
            Match("video.agentics.dk", "k8vc"),
            Match("video-studio", "new-uuid")
        }));

        var (status, body) = await AskTokenAsync(server, tokens, "job-5", "environment=production&app=video-studio");

        status.Should().Be(HttpStatusCode.OK);
        body.GetProperty("webhook_url").GetString().Should().EndWith("uuid=new-uuid");
    }

    // ── proxy: always JSON ──────────────────────────────────────────────────────────────────────

    private sealed class Scripted : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses;
        public int Calls;
        public Scripted(params Func<HttpResponseMessage>[] responses) => _responses = new(responses);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.Headers.Accept.Should().Contain(a => a.MediaType == "application/json");
            return Task.FromResult(_responses.Dequeue()());
        }
    }

    private static async Task<(int Status, string ContentType, JsonElement Body)> Execute(IResult result)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
        };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, context.Response.ContentType ?? "", JsonDocument.Parse(text).RootElement.Clone());
    }

    private static HttpResponseMessage Html(HttpStatusCode code, int? retryAfter = null)
    {
        var r = new HttpResponseMessage(code) { Content = new StringContent("<!DOCTYPE html><html>Too Many Requests</html>", Encoding.UTF8, "text/html") };
        if (retryAfter != null)
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfter.Value));
        return r;
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Proxy_AnHtml429_BecomesJsonTheActionCanParse()
    {
        var handler = new Scripted(() => Html(HttpStatusCode.TooManyRequests, retryAfter: 11));

        var result = await GitCredentialServer.ProxyCoolifyAsync(new HttpClient(handler),
            () => new HttpRequestMessage(HttpMethod.Get, $"{Arvo}/api/v1/deployments/x"), retryOn429: 0);
        var (status, contentType, body) = await Execute(result);

        status.Should().Be(429);
        contentType.Should().StartWith("application/json");
        body.GetProperty("upstream_status").GetInt32().Should().Be(429);
        body.GetProperty("retryable").GetBoolean().Should().BeTrue();
        body.GetProperty("retry_after_seconds").GetInt32().Should().Be(11);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Proxy_ANonJson200_IsA502_NotASuccess()
    {
        var handler = new Scripted(() => Html(HttpStatusCode.OK));

        var (status, _, body) = await Execute(await GitCredentialServer.ProxyCoolifyAsync(new HttpClient(handler),
            () => new HttpRequestMessage(HttpMethod.Get, $"{Arvo}/api/v1/applications/x"), retryOn429: 0));

        status.Should().Be(502);
        body.GetProperty("upstream_status").GetInt32().Should().Be(200);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public async Task Proxy_DeployRetries429_ThenPassesCoolifysJsonThrough()
    {
        var handler = new Scripted(
            () => Html(HttpStatusCode.TooManyRequests, retryAfter: 3),
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"deployments\":[{\"deployment_uuid\":\"d-1\"}]}", Encoding.UTF8, "application/json")
            });
        var waits = new List<TimeSpan>();

        var (status, _, body) = await Execute(await GitCredentialServer.ProxyCoolifyAsync(new HttpClient(handler),
            () => new HttpRequestMessage(HttpMethod.Post, $"{Arvo}/api/v1/deploy?uuid=x"), retryOn429: 2,
            d => { waits.Add(d); return Task.CompletedTask; }));

        status.Should().Be(200);
        body.GetProperty("deployments")[0].GetProperty("deployment_uuid").GetString().Should().Be("d-1");
        handler.Calls.Should().Be(2);
        waits.Should().Equal(TimeSpan.FromSeconds(3));
    }
}
