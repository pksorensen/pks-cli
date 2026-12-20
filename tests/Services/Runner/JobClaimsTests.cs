using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
public class JobClaimsTests
{
    private static readonly RunnerRegistration Reg = new() { Owner = "o", Repository = "r" };

    /// <summary>GitHub's refs for one repository, shared by every "machine" in a test.</summary>
    private sealed class FakeGitHub
    {
        public readonly HashSet<string> Refs = new();
        public readonly Dictionary<long, string> JobStatus = new();
        public ClaimRefResult? ForcedCreate;
        public bool CreateThrows;

        public Mock<IGitHubActionsService> Machine()
        {
            var m = new Mock<IGitHubActionsService>();
            m.Setup(a => a.TryCreateRefAsync("o", "r", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string _, string _, string name, string _, CancellationToken _) =>
             {
                 if (CreateThrows) throw new HttpRequestException("boom");
                 if (ForcedCreate is { } forced) return Task.FromResult(forced);
                 lock (Refs) return Task.FromResult(Refs.Add(name) ? ClaimRefResult.Created : ClaimRefResult.Exists);
             });
            m.Setup(a => a.DeleteRefAsync("o", "r", It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string _, string _, string name, CancellationToken _) =>
             {
                 lock (Refs) return Task.FromResult(Refs.Remove(name));
             });
            m.Setup(a => a.ListRefsAsync("o", "r", It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .Returns((string _, string _, string prefix, CancellationToken _) =>
             {
                 lock (Refs)
                     return Task.FromResult<IReadOnlyList<string>>(
                         Refs.Where(x => x.StartsWith(prefix)).Select(x => "refs/" + x).ToList());
             });
            m.Setup(a => a.GetDefaultBranchShaAsync("o", "r", It.IsAny<CancellationToken>()))
             .ReturnsAsync("anchor-sha");
            m.Setup(a => a.GetJobAsync("o", "r", It.IsAny<long>(), It.IsAny<CancellationToken>()))
             .Returns((string _, string _, long id, CancellationToken _) => Task.FromResult(
                 JobStatus.TryGetValue(id, out var st) ? new WorkflowJob { Id = id, Status = st } : null));
            return m;
        }
    }

    private static JobClaimCoordinator Coordinator(FakeGitHub gh, Func<DateTime>? now = null, string? journal = null) =>
        new(gh.Machine().Object, NullLogger.Instance, now, journal);

    [Fact]
    public async Task Of_two_machines_seeing_the_same_job_exactly_one_dispatches()
    {
        var gh = new FakeGitHub();
        var a = Coordinator(gh);
        var b = Coordinator(gh);

        var results = await Task.WhenAll(
            a.TryClaimAsync(Reg, 42), b.TryClaimAsync(Reg, 42));

        results.Count(r => r == ClaimDecision.Dispatch).Should().Be(1);
        results.Count(r => r == ClaimDecision.HeldElsewhere).Should().Be(1);
        gh.Refs.Should().BeEquivalentTo("pks-runner-claims/42");
    }

    [Fact]
    public async Task A_machine_that_already_holds_the_claim_dispatches_again_without_a_new_ref()
    {
        var gh = new FakeGitHub();
        var a = Coordinator(gh);

        (await a.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.Dispatch);
        (await a.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.Dispatch);
    }

    [Fact]
    public async Task Releasing_frees_the_job_for_another_machine()
    {
        var gh = new FakeGitHub();
        var a = Coordinator(gh);
        var b = Coordinator(gh);

        await a.TryClaimAsync(Reg, 42);
        (await b.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.HeldElsewhere);

        await a.ReleaseAsync(Reg, 42);

        gh.Refs.Should().BeEmpty();
        (await b.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.Dispatch);
    }

    [Fact]
    public async Task Releasing_a_claim_held_by_another_machine_does_not_delete_it()
    {
        var gh = new FakeGitHub();
        var a = Coordinator(gh);
        var b = Coordinator(gh);

        await a.TryClaimAsync(Reg, 42);
        await b.ReleaseAsync(Reg, 42);

        gh.Refs.Should().Contain("pks-runner-claims/42");
    }

    [Fact]
    public async Task A_foreign_claim_is_honoured_until_the_lease_runs_out_then_taken_over()
    {
        var gh = new FakeGitHub();
        var t = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var dead = Coordinator(gh);
        var b = Coordinator(gh, () => t);

        await dead.TryClaimAsync(Reg, 42);

        (await b.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.HeldElsewhere);
        t += JobClaimCoordinator.Lease - TimeSpan.FromMinutes(1);
        (await b.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.HeldElsewhere);
        t += TimeSpan.FromMinutes(2);
        (await b.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.Dispatch);
        b.Holds(Reg, 42).Should().BeTrue();
    }

    [Fact]
    public async Task When_the_token_may_not_create_refs_the_repo_falls_back_to_unclaimed_dispatch_and_says_so_once()
    {
        var gh = new FakeGitHub { ForcedCreate = ClaimRefResult.NotPermitted };
        var a = Coordinator(gh);
        var notices = new List<string>();
        a.Notice += notices.Add;

        (await a.TryClaimAsync(Reg, 1)).Should().Be(ClaimDecision.DispatchUnclaimed);
        (await a.TryClaimAsync(Reg, 2)).Should().Be(ClaimDecision.DispatchUnclaimed);

        notices.Should().ContainSingle().Which.Should().Contain("contents: write");
    }

    [Fact]
    public async Task A_rejected_ref_dispatches_unclaimed_without_disabling_the_repo()
    {
        var gh = new FakeGitHub { ForcedCreate = ClaimRefResult.Invalid };
        var a = Coordinator(gh);
        var notices = new List<string>();
        a.Notice += notices.Add;

        (await a.TryClaimAsync(Reg, 1)).Should().Be(ClaimDecision.DispatchUnclaimed);
        gh.ForcedCreate = null;
        (await a.TryClaimAsync(Reg, 2)).Should().Be(ClaimDecision.Dispatch);
        notices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_network_failure_is_neither_a_no_nor_a_yes()
    {
        var gh = new FakeGitHub { CreateThrows = true };
        var a = Coordinator(gh);

        (await a.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.TryLater);

        gh.CreateThrows = false;
        (await a.TryClaimAsync(Reg, 42)).Should().Be(ClaimDecision.Dispatch,
            "a hiccup must not have switched claims off for the repository");
    }

    [Fact]
    public async Task The_sweep_removes_claims_on_finished_or_unknown_jobs_and_keeps_live_ones()
    {
        var gh = new FakeGitHub();
        gh.Refs.UnionWith(new[] { "pks-runner-claims/1", "pks-runner-claims/2", "pks-runner-claims/3", "pks-runner-claims/probe-box" });
        gh.JobStatus[1] = "completed";
        gh.JobStatus[2] = "queued";
        // job 3 is unknown to GitHub

        var removed = await Coordinator(gh).SweepAsync(Reg);

        removed.Should().Be(2);
        gh.Refs.Should().BeEquivalentTo("pks-runner-claims/2", "pks-runner-claims/probe-box");
    }

    [Fact]
    public async Task The_probe_leaves_nothing_behind_and_reports_a_missing_permission()
    {
        var gh = new FakeGitHub();
        (await Coordinator(gh).ProbeAsync(Reg, "Runner Box")).Should().BeNull();
        gh.Refs.Should().BeEmpty();

        gh.ForcedCreate = ClaimRefResult.NotPermitted;
        (await Coordinator(gh).ProbeAsync(Reg, "runnerbox")).Should().Contain("contents: write");
    }

    [Fact]
    public async Task A_killed_daemon_releases_its_own_claims_at_the_next_start()
    {
        var gh = new FakeGitHub();
        var journal = Path.Combine(Path.GetTempPath(), $"pks-claims-{Guid.NewGuid():N}.txt");
        try
        {
            var before = Coordinator(gh, journal: journal);
            await before.TryClaimAsync(Reg, 42);
            await before.TryClaimAsync(Reg, 43);
            await before.ReleaseAsync(Reg, 43);
            // ...killed here, without releasing 42.

            var after = Coordinator(gh, journal: journal);
            (await after.ReleaseOrphansAsync()).Should().Be(1);

            gh.Refs.Should().BeEmpty();
            (await after.ReleaseOrphansAsync()).Should().Be(0, "the journal is emptied once handled");
        }
        finally
        {
            File.Delete(journal);
        }
    }

    [Theory]
    [InlineData("runnerbox", "pks-runner-runnerbox-")]
    [InlineData("DESKTOP-04SJU11", "pks-runner-desktop-04sju11-")]
    [InlineData("Poul's PX13 laptop!!", "pks-runner-poul-s-px13-laptop-")]
    [InlineData("---", "pks-runner-host-")]
    public void Runner_names_carry_the_machine(string machine, string prefix)
    {
        RunnerMachine.Prefix(machine).Should().Be(prefix);
        (RunnerMachine.Prefix(machine).Length + "1234567890123-20261220101010".Length)
            .Should().BeLessThanOrEqualTo(64);
    }

    [Theory]
    [InlineData("pks-runner-box-42-20261220101010", true)]
    [InlineData("pks-runner-box-2-42-20261220101010", false)]   // machine "box-2", not "box"
    [InlineData("pks-runner-42-20261220101010", false)]         // a pre-claims daemon
    [InlineData("GitHub Actions 1000005219", false)]
    [InlineData(null, false)]
    public void A_daemon_recognises_only_its_own_machines_runners(string? runner, bool ours)
    {
        RunnerMachine.IsMintedBy(runner, RunnerMachine.Prefix("box")).Should().Be(ours);
    }
}
