using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PKS.Infrastructure.Services.Runner.Threads;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>The models of an agent on their way from vibecast to the platform.</summary>
[SupportedOSPlatform("linux")]
[Trait("Category", "Core")]
public sealed class ThreadModelsTests
{
    private const string Models =
        """[{"id":"opus","label":"Opus","efforts":["low","max"],"defaultEffort":"low"},{"id":"haiku","efforts":[]},{"id":"new","later":1}]""";

    private static List<HostAgent> Read(string models)
    {
        using var document = JsonDocument.Parse($$"""{"agents":[{"kind":"claude","version":"2","ready":true{{models}}},{"kind":"codex","ready":true}]}""");
        return ThreadWorkers.ReadAgents(document.RootElement);
    }

    [Theory]
    [InlineData(Models)]
    [InlineData("[]")]
    public void A_list_is_passed_on_as_it_is(string models)
    {
        var agents = Read($",\"models\":{models}");
        agents[0].Models!.Value.GetRawText().Should().Be(models);
        agents[1].Models.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","models":null""")]
    [InlineData(""","models":"opus" """)]
    [InlineData(""","models":{"id":"opus"}""")]
    public void Without_a_usable_list_the_agent_is_still_reported(string models)
    {
        var agents = Read(models);
        agents.Should().HaveCount(2);
        agents[0].Should().Be(new HostAgent("claude", "2", true, null));
    }

    [Fact]
    public void A_list_that_would_make_the_report_too_large_is_left_out() =>
        Read($",\"models\":[\"{new string('x', ThreadModels.MaxChars)}\"]")[0].Models.Should().BeNull();

    [Fact]
    public void The_list_in_this_build_belongs_to_the_pinned_vibecast()
    {
        var file = JsonNode.Parse(ThreadModels.Resource()!)!;
        var version = (string?)file["vibecast"];
        version.Should().Be(ThreadContainerWorkers.VibecastVersion, "scripts/pin-vibecast.sh sets both");
        var kinds = file["agents"]!.AsArray().Select(a => (string)a!["kind"]!).ToList();
        ThreadModels.Pinned.Keys.Should().BeEquivalentTo(kinds);
        // The first one is from before the command.
        if (version != "0.1.41") kinds.Should().Contain("claude");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no json")]
    [InlineData("""{"vibecast":"1.0.0"}""")]
    [InlineData("""{"vibecast":"0.9.0","agents":[{"kind":"claude","models":[]}]}""")]
    public void A_pinned_list_that_does_not_fit_is_no_list(string? json) => ThreadModels.ReadPinned(json, "1.0.0").Should().BeEmpty();

    [Fact]
    public void The_pinned_list_wins_and_leaves_other_agents_alone()
    {
        var pinned = ThreadModels.ReadPinned($$"""{"vibecast":"1.0.0","agents":[{"kind":"claude","models":{{Models}}},{"kind":"pi","models":[]}]}""", "1.0.0");
        using var older = JsonDocument.Parse("""[{"id":"older"}]""");
        var agents = ThreadModels.Complete(
            [new("claude", "2", true, null, older.RootElement), new("fake", "1", true, null, older.RootElement), new("codex", "1", false, "no")], pinned);
        agents.Select(a => a.Models?.GetRawText()).Should().Equal(Models, """[{"id":"older"}]""", null);
        agents[2].Reason.Should().Be("no");
    }

    [Fact]
    public async Task With_no_container_running_the_pinned_list_is_reported()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "thread-models", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var state = ThreadLaneState.Open(root);
            var machine = new ThreadContainerWorkers(state, new SignedIn(), _ => { })
            {
                Pinned = ThreadModels.ReadPinned($$"""{"vibecast":"1.0.0","agents":[{"kind":"claude","models":{{Models}}}]}""", "1.0.0"),
            };
            var agent = (await machine.ProbeAgentsAsync("", CancellationToken.None)).Should().ContainSingle().Subject;
            agent.Ready.Should().BeTrue();
            agent.Models!.Value.GetRawText().Should().Be(Models);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task What_the_runner_knows_about_codex_goes_next_to_what_a_container_says()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "thread-models", Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using var state = ThreadLaneState.Open(root);
            var machine = new ThreadContainerWorkers(state, new SignedIn { Codex = new("codex", null, false, "no login") }, _ => { });
            (await machine.ProbeAgentsAsync("", CancellationToken.None)).Select(a => (a.Kind, a.Ready, a.Reason))
                .Should().Equal(("claude", true, null), ("codex", false, "no login"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class SignedIn : IThreadContainerSetup
    {
        public HostAgent? Codex { get; init; }
        public Task<HostAgent?> ProbeCodexAsync(CancellationToken ct) => Task.FromResult(Codex);
        public string Folder => "/workspaces/one";
        public Task<bool> IsSignedInAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<(string ContainerId, string? User)> CreateAsync(
            string threadId, ThreadRepository repository, Dictionary<string, string> labels, string? jobToken, Action<string> log) => throw new NotSupportedException();
        public string? Admit(string jobId, ThreadRepository repository) => throw new NotSupportedException();
        public void Dismiss(string jobId) => throw new NotSupportedException();
        public Task EquipAsync(string containerId, string user, string? jobToken) => throw new NotSupportedException();
    }
}
