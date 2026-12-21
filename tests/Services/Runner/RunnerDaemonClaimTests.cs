using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

/// <summary>
/// The daemon end of job claims: several daemons against one (fake) GitHub, so what is asserted is
/// what the daemon does with a claim, not only what the coordinator decides.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Medium")]
public class RunnerDaemonClaimTests
{
    private const long RunId = 900;
    private const long JobId = 77;

    /// <summary>One repository on GitHub: its claim refs and the state of its one job.</summary>
    private sealed class FakeRepo
    {
        public readonly HashSet<string> Refs = new();
        public string JobStatus = "queued";
        public int JitMinted;
        public int ClaimsCreated;
        public readonly List<string> Journals = new();
    }

    private static (RunnerDaemonService Daemon, Mock<IGitHubActionsService> Actions) Daemon(
        FakeRepo repo, Func<Task<RunnerJobState>>? container = null)
    {
        var registration = new RunnerRegistration
        {
            Id = "reg",
            Owner = "o",
            Repository = "r",
            Labels = "devcontainer-runner",
            Enabled = true
        };
        var config = new Mock<IRunnerConfigurationService>();
        config.Setup(c => c.LoadAsync()).ReturnsAsync(new RunnerConfiguration
        {
            Registrations = new List<RunnerRegistration> { registration },
            PollingIntervalSeconds = 1,
            MaxConcurrentJobs = 2
        });
        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(null)).ReturnsAsync(new GitHubStoredToken
        {
            AccessToken = SecretValue.From("ghp_test"),
            IsValid = true,
            Scopes = new[] { "repo" }
        });
        var pool = new Mock<INamedContainerPool>();
        pool.Setup(p => p.GetAll()).Returns(new List<NamedContainerEntry>().AsReadOnly());

        var actions = new Mock<IGitHubActionsService>();
        actions.Setup(a => a.GetDefaultBranchShaAsync("o", "r", It.IsAny<CancellationToken>())).ReturnsAsync("anchor");
        actions.Setup(a => a.TryCreateRefAsync("o", "r", It.IsAny<string>(), "anchor", It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string name, string _, CancellationToken _) =>
            {
                lock (repo)
                {
                    if (!repo.Refs.Add(name)) return Task.FromResult(ClaimRefResult.Exists);
                    if (!name.Contains("probe")) repo.ClaimsCreated++;
                    return Task.FromResult(ClaimRefResult.Created);
                }
            });
        actions.Setup(a => a.DeleteRefAsync("o", "r", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string name, CancellationToken _) =>
            {
                lock (repo) return Task.FromResult(repo.Refs.Remove(name));
            });
        actions.Setup(a => a.ListRefsAsync("o", "r", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        actions.Setup(a => a.GetQueuedRunsAsync("o", "r", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                lock (repo)
                    return repo.JobStatus == "queued"
                        ? new List<QueuedWorkflowRun> { new() { Id = RunId, Name = "CI", HeadBranch = "main", HeadSha = "head" } }
                        : new List<QueuedWorkflowRun>();
            });
        actions.Setup(a => a.GetJobsForRunAsync("o", "r", RunId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                lock (repo)
                    return new List<WorkflowJob>
                    {
                        new() { Id = JobId, RunId = RunId, Name = "build", Status = repo.JobStatus,
                                Labels = new List<string> { "self-hosted", "devcontainer-runner" } }
                    };
            });
        actions.Setup(a => a.GenerateJitConfigAsync("o", "r", It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                lock (repo) repo.JitMinted++;
                return new GitHubJitRunnerConfig { RunnerId = 1, EncodedJitConfig = "jit" };
            });
        actions.Setup(a => a.DeleteRunnerAsync("o", "r", It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var containers = new Mock<IRunnerContainerService>();
        containers.Setup(c => c.ExecuteJobAsync(
                It.IsAny<RunnerRegistration>(), It.IsAny<long>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Action<string>?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(container ?? (async () =>
            {
                // Building the devcontainer takes a while, and the job stays queued on GitHub
                // until the runner inside it connects — the window in which a second machine
                // would otherwise dispatch the same job. Then it runs and GitHub marks it done.
                await Task.Delay(2500);
                lock (repo) repo.JobStatus = "in_progress";
                await Task.Delay(300);
                lock (repo) repo.JobStatus = "completed";
                return new RunnerJobState { RunId = RunId, Status = RunnerJobStatus.Completed };
            }));

        var journal = Path.Combine(Path.GetTempPath(), $"pks-claims-{Guid.NewGuid():N}.txt");
        repo.Journals.Add(journal);
        var daemon = new RunnerDaemonService(
            config.Object, actions.Object, containers.Object, auth.Object,
            new Mock<IGitHubApiClient>().Object, pool.Object, new Mock<ICoolifyTokenStore>().Object,
            new Mock<ILogger<RunnerDaemonService>>().Object, claimJournalPath: journal);
        return (daemon, actions);
    }

    private static async Task RunFor(TimeSpan duration, params RunnerDaemonService[] daemons)
    {
        using var cts = new CancellationTokenSource(duration);
        await Task.WhenAll(daemons.Select(d => d.RunAsync(cts.Token)));
    }

    private static void Cleanup(FakeRepo repo)
    {
        foreach (var j in repo.Journals) File.Delete(j);
    }

    [Fact]
    public async Task Two_daemons_on_the_same_repository_mint_exactly_one_runner_for_a_job()
    {
        var repo = new FakeRepo();
        try
        {
            var (a, _) = Daemon(repo);
            var (b, _) = Daemon(repo);

            await RunFor(TimeSpan.FromSeconds(5), a, b);

            repo.JitMinted.Should().Be(1, "the second daemon must see the claim and leave the job alone");
            repo.Refs.Should().BeEmpty("the winner releases its claim when the job is done");
        }
        finally { Cleanup(repo); }
    }

    [Fact]
    public async Task A_job_claimed_by_another_machine_is_left_alone_and_said_so_once()
    {
        var repo = new FakeRepo();
        repo.Refs.Add(JobClaimCoordinator.RefName(JobId));
        try
        {
            var (daemon, actions) = Daemon(repo);
            var lines = new List<string>();
            daemon.StatusChanged += (_, m) => { lock (lines) lines.Add(m); };

            await RunFor(TimeSpan.FromSeconds(3), daemon);

            repo.JitMinted.Should().Be(0);
            lines.Count(l => l.Contains("claimed by another runner machine")).Should().Be(1);
            lines.Should().NotContain(l => l.Contains("Gave up on"), "a job held elsewhere is not a failed attempt");
            repo.Refs.Should().Contain(JobClaimCoordinator.RefName(JobId), "it is not ours to delete");
        }
        finally { Cleanup(repo); }
    }

    [Fact]
    public async Task A_dispatch_that_fails_releases_its_claim_so_another_machine_can_try()
    {
        var repo = new FakeRepo();
        try
        {
            var (daemon, _) = Daemon(repo, () => throw new InvalidOperationException("container refused to start"));

            var lines = new List<string>();
            daemon.StatusChanged += (_, m) => { lock (lines) lines.Add(m); };
            await RunFor(TimeSpan.FromSeconds(2.5), daemon);

            repo.JitMinted.Should().BeGreaterThan(0);
            repo.ClaimsCreated.Should().BeGreaterThan(0);
            repo.Refs.Should().BeEmpty();
            lines.Should().Contain(l => l.Contains("claimed 'build'"));
        }
        finally { Cleanup(repo); }
    }

    [Fact]
    public async Task Giving_up_on_a_job_releases_its_claim()
    {
        var repo = new FakeRepo();
        try
        {
            // Every container exits without the runner taking the job: the job stays queued.
            var (daemon, _) = Daemon(repo, () => Task.FromResult(
                new RunnerJobState { RunId = RunId, Status = RunnerJobStatus.Failed }));
            var gaveUp = false;
            daemon.StatusChanged += (_, m) => { if (m.Contains("Gave up on")) gaveUp = true; };

            using var cts = new CancellationTokenSource();
            var run = daemon.RunAsync(cts.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!gaveUp && DateTime.UtcNow < deadline) await Task.Delay(100);
            await Task.Delay(1500);
            cts.Cancel();
            await run;

            gaveUp.Should().BeTrue();
            repo.JitMinted.Should().Be(RunnerDaemonService.MaxDispatchAttempts);
            repo.ClaimsCreated.Should().BeGreaterThan(0, "the dispatches were claimed in the first place");
            repo.Refs.Should().BeEmpty("a job this machine gave up on must be free for another machine");
        }
        finally { Cleanup(repo); }
    }
}
