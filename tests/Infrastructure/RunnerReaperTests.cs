using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Infrastructure;

/// <summary>
/// Unit tests for the devcontainer volume reaper: the naming rules in
/// <see cref="DevcontainerVolumes"/> and the discovery/classification rules in
/// <see cref="RunnerReaperParsing"/>.
///
/// <para>The fixtures are captured from the si14agents Coolify host on 2026-08-24, the incident that
/// produced this code: 231 orphaned <c>dind-var-lib-docker-*</c> volumes totalling 319 GB, four dead
/// ephemeral containers holding another 202.8 GB, and a shipped reaper that would have skipped every
/// one of them.</para>
/// </summary>
[Trait(TestTraits.Category, TestCategories.Unit)]
[Trait(TestTraits.Speed, TestSpeed.Fast)]
public class RunnerReaperTests
{
    // Real ids from the host: the feature volumes and the workspace volume of the SAME container
    // carry different suffixes. This is the fact the whole design turns on.
    private const string DevcontainerId = "1se3hgq99o0ml0jm6h0fh1lc7pfvhcbnr9vhqe6ld8v4hj3ha9d0";
    private const string WorkspaceVolume = "devcontainer-agentic-live-www-2c9c1947";

    // Docker's own .Created spelling: RFC 3339 with nine fractional digits.
    private const string CreatedRaw = "2026-08-30T09:12:20.641972506Z";

    private static string InspectLine(
        string id = "abc123",
        bool running = false,
        string name = "/nice_shirley",
        string? volumes = null,
        string labels = "null",
        string created = CreatedRaw)
    {
        volumes ??= $"dind-var-lib-docker-{DevcontainerId};{WorkspaceVolume};";
        return $"{id}|{running.ToString().ToLowerInvariant()}|{created}|{name}|{volumes}|{labels}";
    }

    // ---- DevcontainerVolumes: the four-not-five rule ----

    [Fact]
    public void SiblingsFor_DoesNotDeriveTheWorkspaceVolume()
    {
        var siblings = DevcontainerVolumes.SiblingsFor(DevcontainerId, includeTranscripts: true);

        // A derived "devcontainer-{devcontainerId}" would name a volume that never existed, while
        // the real workspace volume went unnoticed.
        siblings.Should().NotContain($"devcontainer-{DevcontainerId}");
        siblings.Should().NotContain(WorkspaceVolume);
        siblings.Should().HaveCount(4);
    }

    [Fact]
    public void SiblingsFor_ReturnsTheFourFeatureVolumes()
    {
        DevcontainerVolumes.SiblingsFor(DevcontainerId, includeTranscripts: true).Should().BeEquivalentTo(new[]
        {
            $"dind-var-lib-docker-{DevcontainerId}",
            $"claude-code-config-{DevcontainerId}",
            $"claude-code-bashhistory-{DevcontainerId}",
            $"gcm-credentials-{DevcontainerId}",
        });
    }

    [Fact]
    public void SiblingsFor_ExcludesTranscriptsByDefault()
    {
        var siblings = DevcontainerVolumes.SiblingsFor(DevcontainerId);

        siblings.Should().HaveCount(3);
        siblings.Should().NotContain($"claude-code-config-{DevcontainerId}");
        siblings.Should().Contain($"dind-var-lib-docker-{DevcontainerId}");
    }

    [Fact]
    public void SiblingsFor_EmptyId_ReturnsNothing()
    {
        // Guards against sweeping every "dind-var-lib-docker-" volume on the host when the id is
        // missing because inspect failed.
        DevcontainerVolumes.SiblingsFor(string.Empty).Should().BeEmpty();
        DevcontainerVolumes.SiblingsFor("  ").Should().BeEmpty();
    }

    [Theory]
    [InlineData("dind-var-lib-docker-xyz", true)]
    [InlineData("gcm-credentials-xyz", true)]
    [InlineData("claude-code-bashhistory-xyz", true)]
    [InlineData("claude-code-config-xyz", true)]
    [InlineData(WorkspaceVolume, false)]
    [InlineData("agent-inbox-data", false)]        // real app data, sat among the dangling volumes
    [InlineData("pks-cli-vnext-devcontainer", false)]
    [InlineData("dind-var-lib-docker-", false)]    // prefix with no id is not a member
    public void IsReapable_RecognisesOnlyOurFamilies(string volume, bool expected)
    {
        DevcontainerVolumes.IsReapable(volume).Should().Be(expected);
    }

    [Fact]
    public void IsWorkspace_DoesNotClaimTheFeatureFamilies()
    {
        DevcontainerVolumes.IsWorkspace(WorkspaceVolume).Should().BeTrue();
        DevcontainerVolumes.IsWorkspace($"devcontainer-{DevcontainerId}").Should().BeTrue();
        DevcontainerVolumes.IsWorkspace($"dind-var-lib-docker-{DevcontainerId}").Should().BeFalse();
    }

    [Fact]
    public void DevcontainerIdFromMounts_PrefersAFeatureVolumeOverTheWorkspaceVolume()
    {
        var id = DevcontainerVolumes.DevcontainerIdFromMounts(new[]
        {
            WorkspaceVolume,
            $"dind-var-lib-docker-{DevcontainerId}",
        });

        id.Should().Be(DevcontainerId);
    }

    [Fact]
    public void DevcontainerIdFromMounts_NoneOfOurs_ReturnsEmpty()
    {
        DevcontainerVolumes.DevcontainerIdFromMounts(new[] { WorkspaceVolume, "agent-inbox-data" })
            .Should().BeEmpty();
    }

    // ---- Classification: three populations, do not conflate them ----

    [Fact]
    public void Classify_NoLabels_IsForeign()
    {
        // vigorous_sanderson, the VS Code devcontainer: 171.6 GB and carries no labels at all.
        RunnerReaperParsing.Classify(new Dictionary<string, string>())
            .Should().Be(RunnerContainerKind.Foreign);
    }

    [Fact]
    public void Classify_NamedLabelWithValue_IsNamed()
    {
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [RunnerReaperParsing.NamedLabel] = "pks-runner-agentic-live",
        }).Should().Be(RunnerContainerKind.Named);
    }

    [Fact]
    public void Classify_NamedLabelPresentButEmpty_IsEphemeral()
    {
        // The four dead containers that held 202.8 GB: the key was present, the value was not.
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [RunnerReaperParsing.NamedLabel] = "",
        }).Should().Be(RunnerContainerKind.Ephemeral);
    }

    [Fact]
    public void Classify_FingerprintLabel_IsEphemeral()
    {
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [RunnerReaperParsing.FingerprintLabel] = "abc",
        }).Should().Be(RunnerContainerKind.Ephemeral);
    }

    [Fact]
    public void DiscoveryLabels_CoverBothHistoricalSchemes()
    {
        // Measured on the host: 10 containers carried the fingerprint label, 10 carried the named
        // label, and the sets were disjoint. Filtering on one key alone missed half the fleet; the
        // spawner label covered all 25, which is why no new label had to be introduced.
        RunnerReaperParsing.DiscoveryLabels.Should().Contain(RunnerReaperParsing.FingerprintLabel);
        RunnerReaperParsing.DiscoveryLabels.Should().Contain(RunnerReaperParsing.NamedLabel);
        RunnerReaperParsing.DiscoveryLabels.Should().Contain(RunnerReaperParsing.LocalVolumeLabel);
    }

    [Fact]
    public void Classify_OnlyTheSpawnerLabel_IsUnattributed()
    {
        // pks claude spawn / pks vibecast: ours, but not a runner's to delete.
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [RunnerReaperParsing.LocalVolumeLabel] = "devcontainer-foo-1234",
        }).Should().Be(RunnerContainerKind.Unattributed);
    }

    [Fact]
    public void Classify_SpawnerLabelPlusRunnerLabel_IsStillTheRunners()
    {
        // Every runner spawn carries the spawner label too; the runner label must win.
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            [RunnerReaperParsing.LocalVolumeLabel] = "devcontainer-foo-1234",
            [RunnerReaperParsing.FingerprintLabel] = "abc",
        }).Should().Be(RunnerContainerKind.Ephemeral);
    }

    [Fact]
    public void Classify_VsCodeLabels_StayForeign()
    {
        // Verified on the si14agents host: VS Code writes devcontainer.config_file and
        // devcontainer.local_folder (underscore). The dotted local.volume form is ours alone.
        RunnerReaperParsing.Classify(new Dictionary<string, string>
        {
            ["devcontainer.config_file"] = "/workspaces/agentic-live-www/.devcontainer/devcontainer.json",
            ["devcontainer.local_folder"] = "/workspaces/agentic-live-www",
            ["devcontainer.metadata"] = "[]",
        }).Should().Be(RunnerContainerKind.Foreign);
    }

    [Fact]
    public void ShouldReap_Unattributed_RequiresIncludeUnattributed()
    {
        var spawned = RunnerReaperParsing.ParseInspectLine(
            InspectLine(labels: "{\"devcontainer.local.volume\":\"devcontainer-foo-1234\"}"))!;

        spawned.Kind.Should().Be(RunnerContainerKind.Unattributed);
        RunnerReaperParsing.ShouldReap(spawned, new ReapOptions()).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(spawned, new ReapOptions { IncludeUnattributed = true }).Should().BeTrue();
    }

    // ---- Inspect parsing ----

    [Fact]
    public void ParseInspectLine_ExtractsAllFields()
    {
        var line = InspectLine(
            id: "deadbeef",
            running: true,
            name: "/musing_lichterman",
            volumes: $"dind-var-lib-docker-{DevcontainerId};gcm-credentials-{DevcontainerId};{WorkspaceVolume};",
            labels: "{\"pks.runner.name\":\"runner-1\"}");

        var info = RunnerReaperParsing.ParseInspectLine(line)!;

        info.Id.Should().Be("deadbeef");
        info.Name.Should().Be("musing_lichterman");   // leading slash stripped
        info.IsRunning.Should().BeTrue();
        info.Kind.Should().Be(RunnerContainerKind.Named);
        info.DevcontainerId.Should().Be(DevcontainerId);
        info.MountedVolumes.Should().HaveCount(3);
    }

    [Fact]
    public void ParseInspectLine_PipeInsideALabelValue_DoesNotShiftFields()
    {
        // Labels are last and the split is capped at 6, so a pipe in a value stays in the value.
        var line = InspectLine(labels: "{\"pks.runner.name\":\"a|b\"}");

        var info = RunnerReaperParsing.ParseInspectLine(line)!;

        info.Kind.Should().Be(RunnerContainerKind.Named);
        info.DevcontainerId.Should().Be(DevcontainerId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("only|three|fields")]
    [InlineData("abc|false|/x|vol;|null")]                       // five fields: the pre-.Created shape
    [InlineData("|false|2026-08-30T09:12:20Z|/x|vol;|null")]     // empty id
    public void ParseInspectLine_Malformed_ReturnsNull(string line)
    {
        // A garbled line must drop the container from the plan, never reach a removal half-parsed.
        RunnerReaperParsing.ParseInspectLine(line).Should().BeNull();
    }

    [Fact]
    public void ParseInspectLine_NoMounts_IsStillParsed()
    {
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(volumes: "", labels: "{}"))!;

        info.MountedVolumes.Should().BeEmpty();
        info.DevcontainerId.Should().BeEmpty();
        info.Kind.Should().Be(RunnerContainerKind.Foreign);
    }

    // ---- ShouldReap: the safety gates ----

    [Fact]
    public void ShouldReap_RunningContainer_IsNeverReaped()
    {
        var running = RunnerReaperParsing.ParseInspectLine(
            InspectLine(running: true, labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        // The reaper runs at `runner start`, concurrently with other runners on the same host.
        RunnerReaperParsing.ShouldReap(running, new ReapOptions()).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(running, new ReapOptions { IncludeNamed = true }).Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_ForeignContainer_IsNeverReaped()
    {
        var vscode = RunnerReaperParsing.ParseInspectLine(
            InspectLine(name: "/vigorous_sanderson", labels: "null"))!;

        RunnerReaperParsing.ShouldReap(vscode, new ReapOptions { IncludeNamed = true }).Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_ExitedEphemeral_IsReapedByDefault()
    {
        var ephemeral = RunnerReaperParsing.ParseInspectLine(
            InspectLine(labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        RunnerReaperParsing.ShouldReap(ephemeral, new ReapOptions()).Should().BeTrue();
    }

    [Fact]
    public void ShouldReap_ExitedNamed_RequiresIncludeNamed()
    {
        var named = RunnerReaperParsing.ParseInspectLine(
            InspectLine(labels: "{\"pks.runner.name\":\"runner-1\"}"))!;

        // Named persistence is deliberate; the startup sweep must not silently change that contract.
        RunnerReaperParsing.ShouldReap(named, new ReapOptions()).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(named, new ReapOptions { IncludeNamed = true }).Should().BeTrue();
    }

    // ---- ReapableVolumes ----

    [Fact]
    public void ReapableVolumes_KeepsWorkspaceAndTranscriptsByDefault()
    {
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(
            volumes: $"dind-var-lib-docker-{DevcontainerId};claude-code-config-{DevcontainerId};{WorkspaceVolume};",
            labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        var volumes = RunnerReaperParsing.ReapableVolumes(info, new ReapOptions());

        volumes.Should().Contain($"dind-var-lib-docker-{DevcontainerId}");
        volumes.Should().NotContain(WorkspaceVolume);                       // may hold unpushed work
        volumes.Should().NotContain($"claude-code-config-{DevcontainerId}"); // Brain/ASF ingests these
    }

    [Fact]
    public void ReapableVolumes_OptIn_IncludesWorkspaceAndTranscripts()
    {
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(
            volumes: $"dind-var-lib-docker-{DevcontainerId};claude-code-config-{DevcontainerId};{WorkspaceVolume};",
            labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        var volumes = RunnerReaperParsing.ReapableVolumes(
            info, new ReapOptions { IncludeWorkspaces = true, IncludeTranscripts = true });

        volumes.Should().Contain(WorkspaceVolume);
        volumes.Should().Contain($"claude-code-config-{DevcontainerId}");
    }

    [Fact]
    public void ReapableVolumes_AddsSiblingsTheContainerNeverMounted()
    {
        // nice_shirley had no gcm mount while musing_lichterman did; the derived name covers the gap.
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(
            volumes: $"dind-var-lib-docker-{DevcontainerId};",
            labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        RunnerReaperParsing.ReapableVolumes(info, new ReapOptions())
            .Should().Contain($"gcm-credentials-{DevcontainerId}");
    }

    [Fact]
    public void ReapableVolumes_NoDevcontainerId_DoesNotInventNames()
    {
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(
            volumes: $"{WorkspaceVolume};",
            labels: "{\"pks.agentics.fingerprint\":\"x\"}"))!;

        RunnerReaperParsing.ReapableVolumes(info, new ReapOptions()).Should().BeEmpty();
    }

    // ---- Orphan volumes: the 319 GB case ----

    [Fact]
    public void SelectOrphanVolumes_PicksTheDindFamilyAndSparesAppData()
    {
        var dangling = new[]
        {
            $"dind-var-lib-docker-{DevcontainerId}",
            $"gcm-credentials-{DevcontainerId}",
            $"claude-code-config-{DevcontainerId}",
            WorkspaceVolume,
            "agent-inbox-data",              // real application data
            "pks-cli-vnext-devcontainer",
            "agentics-live-www-devcontainer", // the live workspace
        };

        var selected = RunnerReaperParsing.SelectOrphanVolumes(dangling, new ReapOptions());

        selected.Should().BeEquivalentTo(new[]
        {
            $"dind-var-lib-docker-{DevcontainerId}",
            $"gcm-credentials-{DevcontainerId}",
        });
    }

    [Fact]
    public void SelectOrphanVolumes_IgnoresBlankLines()
    {
        RunnerReaperParsing.SelectOrphanVolumes(new[] { "", "  ", $"dind-var-lib-docker-{DevcontainerId}" }, new ReapOptions())
            .Should().ContainSingle();
    }

    /// <summary>
    /// Regression: the template was interpolated unquoted, and because <c>{{json .Config.Labels}}</c>
    /// contains a space, ProcessStartInfo.Arguments split it in two. Docker answered
    /// "template parsing error: unclosed action" on exit 64 with empty stdout, so the reaper found
    /// zero containers on a host that had 25. Mocks could not catch it: they matched the very
    /// argument string the test had written.
    /// </summary>
    [Fact]
    public void InspectArguments_QuotesTheFormatSoItSurvivesArgumentSplitting()
    {
        var args = RunnerReaperParsing.InspectArguments("abc", "def");

        args.Should().Contain($"--format \"{RunnerReaperParsing.InspectFormat}\"");
        args.Should().EndWith("abc def");

        // The template may never carry an inner double quote, or quoting it whole would not be enough.
        RunnerReaperParsing.InspectFormat.Should().NotContain("\"");
    }

    /// <summary>
    /// Regression, and the one that made the whole reaper a no-op on the real host: with
    /// <c>{{.Id}}</c> as the first field, docker cannot resolve the template against its typed
    /// struct and falls back to the raw JSON map — where <c>{{range .Mounts}}{{.Name}}</c> fails with
    /// <c>map has no entry for key "Name"</c> for every container that has a bind mount. Measured
    /// 2026-09-07: 100 of 153 containers produced no output line, including all 25 runner-labelled
    /// ones. A mock cannot catch this, because it answers whatever the test wrote; pinning the
    /// spelling is the only defence a unit test has.
    /// </summary>
    [Fact]
    public void InspectFormat_UsesTheTypedIdSpelling()
    {
        RunnerReaperParsing.InspectFormat.Should().StartWith("{{.ID}}");
        RunnerReaperParsing.InspectFormat.Should().NotContain("{{.Id}}");
        RunnerReaperParsing.InspectFormat.Should().Contain("{{.Created}}");

        // Labels stay last so a pipe inside a label value cannot shift a field.
        RunnerReaperParsing.InspectFormat.Should().EndWith("{{json .Config.Labels}}");
    }

    // ---- .Created: the age the whole stale gate rests on ----

    [Fact]
    public void ParseCreated_DockersNineFractionalDigits_Parses()
    {
        // Docker emits nine digits; .NET's parser has historically accepted seven. If this ever
        // returns null the stale sweep silently does nothing on every host with a real daemon.
        var parsed = RunnerReaperParsing.ParseCreated(CreatedRaw);

        parsed.Should().NotBeNull();
        parsed!.Value.ToUniversalTime().Should().BeCloseTo(
            new DateTimeOffset(2026, 8, 30, 9, 12, 20, TimeSpan.Zero), TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("0001-01-01T00:00:00Z-nonsense")]
    public void ParseCreated_Unparseable_IsNull(string raw)
    {
        RunnerReaperParsing.ParseCreated(raw).Should().BeNull();
    }

    [Fact]
    public void ParseInspectLine_ExposesTheCreationTime()
    {
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine())!;

        info.CreatedAt.Should().NotBeNull();
        info.IsIdle.Should().BeNull();   // never probed until the age gate asks for it
    }

    [Fact]
    public void UnknownCreationTime_IsNeverStale()
    {
        // Fail closed: a container whose age we could not read must not be removed for being old.
        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(created: "not-a-date"))!;

        info.CreatedAt.Should().BeNull();
        RunnerReaperParsing.IsStale(info, Stale24h, Now).Should().BeFalse();
    }

    // ---- The stale gate: the Ctrl+C case ----

    private static readonly DateTimeOffset Now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly ReapOptions Stale24h = new() { StaleAfter = TimeSpan.FromHours(24) };

    private static RunnerContainerInfo Container(
        RunnerContainerKind kind,
        bool running,
        double ageHours,
        bool? idle = null)
    {
        var labels = kind switch
        {
            RunnerContainerKind.Named => "{\"pks.runner.name\":\"agentics-live-www-devcontainer\"}",
            RunnerContainerKind.Ephemeral => "{\"pks.agentics.fingerprint\":\"x\"}",
            RunnerContainerKind.Unattributed => "{\"devcontainer.local.volume\":\"devcontainer-foo-1234\"}",
            _ => "null",
        };

        var info = RunnerReaperParsing.ParseInspectLine(InspectLine(
            running: running,
            labels: labels,
            created: Now.AddHours(-ageHours).ToString("O")))!;

        info.Kind.Should().Be(kind);
        return info with { IsIdle = idle };
    }

    [Theory]
    [InlineData(RunnerContainerKind.Ephemeral)]
    [InlineData(RunnerContainerKind.Named)]
    public void ShouldReap_RunningIdleAndOld_IsReaped(RunnerContainerKind kind)
    {
        // Ctrl+C on `pks github runner` leaves the job containers running — the runner process owns
        // nothing inside them. Seven such containers held 267 GB on the si14agents host, and a
        // state-only rule would have spared every one of them for ever.
        var container = Container(kind, running: true, ageHours: 200, idle: true);

        RunnerReaperParsing.ShouldReap(container, Stale24h, Now).Should().BeTrue();

        // ...and not without the age gate, which is what `runner cleanup` runs with by default.
        RunnerReaperParsing.ShouldReap(container, new ReapOptions(), Now).Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_RunningAndOldButBusy_IsSpared()
    {
        RunnerReaperParsing.ShouldReap(
            Container(RunnerContainerKind.Named, running: true, ageHours: 200, idle: false), Stale24h, Now)
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_RunningAndOldButNeverProbed_IsSpared()
    {
        // null means "the probe did not run or could not answer", and that must read as busy.
        RunnerReaperParsing.ShouldReap(
            Container(RunnerContainerKind.Named, running: true, ageHours: 200, idle: null), Stale24h, Now)
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_RunningAndIdleButYoung_IsSpared()
    {
        // A container between two jobs is idle by definition. Age is what separates it from an
        // abandoned one.
        RunnerReaperParsing.ShouldReap(
            Container(RunnerContainerKind.Ephemeral, running: true, ageHours: 3, idle: true), Stale24h, Now)
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_OldUnattributed_IsNeverStaleReaped()
    {
        // `pks claude spawn` and `pks vibecast` sessions are long-lived on purpose; a developer's
        // week-old session is not abandoned just because nothing is running in it right now.
        var running = Container(RunnerContainerKind.Unattributed, running: true, ageHours: 500, idle: true);
        var exited = Container(RunnerContainerKind.Unattributed, running: false, ageHours: 500);

        RunnerReaperParsing.ShouldReap(running, Stale24h, Now).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(exited, Stale24h, Now).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(exited, new ReapOptions { IncludeUnattributed = true }, Now).Should().BeTrue();
    }

    [Fact]
    public void ShouldReap_OldForeign_IsNeverReaped()
    {
        // vigorous_sanderson, the VS Code devcontainer: idle for days at a time and 79.5 GB. The
        // age gate must not be the thing that finally claims it.
        var vscode = Container(RunnerContainerKind.Foreign, running: true, ageHours: 900, idle: true);

        RunnerReaperParsing.ShouldReap(vscode, Stale24h, Now).Should().BeFalse();
    }

    [Fact]
    public void ShouldReap_ExitedNamedAndOld_NoLongerNeedsIncludeNamed()
    {
        var named = Container(RunnerContainerKind.Named, running: false, ageHours: 200);

        RunnerReaperParsing.ShouldReap(named, new ReapOptions(), Now).Should().BeFalse();
        RunnerReaperParsing.ShouldReap(named, Stale24h, Now).Should().BeTrue();
    }

    [Fact]
    public void NeedsIdleProbe_OnlyTheHandfulThatCouldChangeTheAnswer()
    {
        // The probe costs a process each, and the host has 153 containers.
        RunnerReaperParsing.NeedsIdleProbe(
            Container(RunnerContainerKind.Ephemeral, running: true, ageHours: 200), Stale24h, Now)
            .Should().BeTrue();

        RunnerReaperParsing.NeedsIdleProbe(
            Container(RunnerContainerKind.Ephemeral, running: true, ageHours: 2), Stale24h, Now)
            .Should().BeFalse();
        RunnerReaperParsing.NeedsIdleProbe(
            Container(RunnerContainerKind.Ephemeral, running: false, ageHours: 200), Stale24h, Now)
            .Should().BeFalse();
        RunnerReaperParsing.NeedsIdleProbe(
            Container(RunnerContainerKind.Foreign, running: true, ageHours: 200), Stale24h, Now)
            .Should().BeFalse();
        RunnerReaperParsing.NeedsIdleProbe(
            Container(RunnerContainerKind.Ephemeral, running: true, ageHours: 200), new ReapOptions(), Now)
            .Should().BeFalse();
    }

    // ---- The idle probe: an allowlist, not a blocklist ----

    // Captured from `docker top <id> -eo pid,args` on inspiring_robinson, si14agents 2026-09-07: a
    // container the runner started, still running, with no job in it.
    private const string IdleTop = """
        PID                 COMMAND
        1234                /bin/sh -c echo Container started ; trap "exit 0" 15 ; while sleep 1 & wait $!; do :; done
        1290                /usr/bin/dockerd
        1301                containerd --config /var/run/docker/containerd/containerd.toml
        4711                sleep 1
        """;

    [Fact]
    public void IsIdleProcessListing_TheMeasuredIdleContainer_IsIdle()
    {
        RunnerReaperParsing.IsIdleProcessListing(IdleTop).Should().BeTrue();
    }

    [Fact]
    public void IsIdleProcessListing_AGitHubJob_IsBusy()
    {
        RunnerReaperParsing.IsIdleProcessListing(IdleTop +
            "\n5000                /bin/bash ./run.sh --jitconfig eyJhZ2VudCI6")
            .Should().BeFalse();
    }

    [Fact]
    public void IsIdleProcessListing_AnAssemblyLineSession_IsBusy()
    {
        // Why the allowlist. This container is mid-job on the `pks agentics runner` surface and
        // matches none of run.sh / Runner.Listener / Runner.Worker; a blocklist would call it idle
        // and reap a working session.
        RunnerReaperParsing.IsIdleProcessListing(IdleTop +
            "\n6001                tmux new-session -d -s alp\n6002                claude --dangerously-skip-permissions")
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("PID                 COMMAND")]
    public void IsIdleProcessListing_NothingToReadIsBusy(string output)
    {
        // "I could not tell" has to mean "leave it alone".
        RunnerReaperParsing.IsIdleProcessListing(output).Should().BeFalse();
        RunnerReaperParsing.IsIdleProcessListing(null).Should().BeFalse();
    }

    [Fact]
    public void TopArguments_AsksForFullCommandLines()
    {
        // The marker that matters is an argument (`./run.sh --jitconfig …`), not a process name.
        RunnerReaperParsing.TopArguments("abc123").Should().Be("top abc123 -eo pid,args");
    }

    [Fact]
    public void InspectArguments_SplitByTheWindowsStyleParser_KeepsTheTemplateWhole()
    {
        var tokens = SplitLikeProcessStartInfo(RunnerReaperParsing.InspectArguments("abc"));

        tokens.Should().Equal("inspect", "--format", RunnerReaperParsing.InspectFormat, "abc");
    }

    /// <summary>
    /// The subset of .NET's ProcessStartInfo argument parsing this template exercises: split on
    /// whitespace, except inside double quotes, which are consumed.
    /// </summary>
    private static List<string> SplitLikeProcessStartInfo(string arguments)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var c in arguments)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    [Fact]
    public void StaleWorkspaceCandidates_OnlyWhenThereIsAGateAndNoFlag()
    {
        var dangling = new[]
        {
            "devcontainer-kjeldager-drift-1a2b3c4d",
            "dind-var-lib-docker-abc",
            "agent-inbox-data",
        };

        // No gate: the family stays untouchable, which is what `runner cleanup` does by hand.
        RunnerReaperParsing.SelectStaleWorkspaceCandidates(dangling, new ReapOptions())
            .Should().BeEmpty();

        // With the flag the whole family is already in SelectOrphanVolumes' result, so there is
        // nothing left to age and no inspect call to pay for.
        RunnerReaperParsing.SelectStaleWorkspaceCandidates(
                dangling,
                new ReapOptions { IncludeWorkspaces = true, WorkspaceStaleAfter = TimeSpan.FromDays(7) })
            .Should().BeEmpty();

        // The gate alone: workspace volumes only, and app data is never a candidate.
        RunnerReaperParsing.SelectStaleWorkspaceCandidates(
                dangling, new ReapOptions { WorkspaceStaleAfter = TimeSpan.FromDays(7) })
            .Should().Equal("devcontainer-kjeldager-drift-1a2b3c4d");
    }

    [Fact]
    public void SelectStaleWorkspaces_TakesThePastTheGateAndSkipsWhatItCannotDate()
    {
        var now = DateTimeOffset.Parse("2026-10-05T12:00:00Z");

        var lines = new[]
        {
            "devcontainer-kjeldager-drift-old|2026-09-20T08:00:00+02:00",
            "devcontainer-kjeldager-drift-new|2026-10-04T08:00:00+02:00",
            // An unparseable date must leave the volume alone: "I could not tell how old this is"
            // has to mean "do not remove it" for the one family that can hold unpushed work.
            "devcontainer-kjeldager-drift-weird|not-a-date",
            // Not our family even if docker hands it back.
            "agent-inbox-data|2026-01-01T00:00:00+00:00",
            "garbled line with no separator",
        };

        RunnerReaperParsing.SelectStaleWorkspaces(lines, TimeSpan.FromDays(7), now)
            .Should().Equal("devcontainer-kjeldager-drift-old");
    }

    [Fact]
    public void VolumeInspectArguments_QuotesTheTemplate()
    {
        // The same trap as the container inspect: ProcessStartInfo.Arguments is split on whitespace,
        // so an unquoted template is one field away from exit 64 and an empty stdout.
        RunnerReaperParsing.VolumeInspectArguments(new[] { "a", "b" })
            .Should().Be("volume inspect --format \"{{.Name}}|{{.CreatedAt}}\" a b");
    }

    [Fact]
    public void Plan_CountsTheWorkspaceFamilySeparatelyFromOrphans()
    {
        // Merged into OrphanVolumes it would be a number in a prompt; kept apart, the plan can say
        // what it is about to take.
        var plan = new ReapPlan
        {
            OrphanVolumes = new[] { "dind-var-lib-docker-abc" },
            StaleWorkspaceVolumes = new[] { "devcontainer-kjeldager-drift-1a2b3c4d" },
        };

        plan.IsEmpty.Should().BeFalse();
        plan.AllVolumes.Should().Equal("dind-var-lib-docker-abc", "devcontainer-kjeldager-drift-1a2b3c4d");

        new ReapPlan().IsEmpty.Should().BeTrue();
    }
}
