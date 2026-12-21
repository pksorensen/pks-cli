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
/// `pks github runner init --enable/--disable` writes runners.json while the daemon runs. Moving a
/// repository from one runner machine to another must not need a restart of either daemon — a
/// restart stops polling every other repository on that machine.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Medium")]
public class RunnerDaemonReloadTests
{
    private static RunnerRegistration Reg(string repo, bool enabled = true) => new()
    {
        Id = repo,
        Owner = "o",
        Repository = repo,
        Labels = "devcontainer-runner",
        Enabled = enabled
    };

    private static RunnerConfiguration Config(params RunnerRegistration[] regs) => new()
    {
        Registrations = regs.ToList(),
        PollingIntervalSeconds = 1,
        MaxConcurrentJobs = 2
    };

    [Fact]
    public async Task A_repository_switched_on_or_off_while_running_is_picked_up_without_a_restart()
    {
        var current = Config(Reg("a"), Reg("b"));
        var config = new Mock<IRunnerConfigurationService>();
        config.Setup(c => c.LoadAsync()).ReturnsAsync(() => current);

        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(null)).ReturnsAsync(new GitHubStoredToken
        {
            AccessToken = SecretValue.From("ghp_test"),
            IsValid = true,
            Scopes = new[] { "repo" }
        });
        var pool = new Mock<INamedContainerPool>();
        pool.Setup(p => p.GetAll()).Returns(new List<NamedContainerEntry>().AsReadOnly());

        var polled = new List<string>();
        var actions = new Mock<IGitHubActionsService>();
        actions.Setup(a => a.GetDefaultBranchShaAsync("o", It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("sha");
        actions.Setup(a => a.ListRefsAsync("o", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        actions.Setup(a => a.GetQueuedRunsAsync("o", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string repo, CancellationToken _) =>
            {
                lock (polled) polled.Add(repo);
                return new List<QueuedWorkflowRun>();
            });

        var journal = Path.Combine(Path.GetTempPath(), $"pks-claims-{Guid.NewGuid():N}.txt");
        var daemon = new RunnerDaemonService(
            config.Object, actions.Object, new Mock<IRunnerContainerService>().Object, auth.Object,
            new Mock<IGitHubApiClient>().Object, pool.Object, new Mock<ICoolifyTokenStore>().Object,
            new Mock<ILogger<RunnerDaemonService>>().Object, claimJournalPath: journal);
        var lines = new List<string>();
        daemon.StatusChanged += (_, m) => { lock (lines) lines.Add(m); };

        using var cts = new CancellationTokenSource();
        var run = daemon.RunAsync(cts.Token);
        try
        {
            await Task.Delay(1500);
            lock (polled) polled.Should().Contain("a").And.Contain("b").And.NotContain("c");

            // Another terminal: `init --disable o/b --enable o/c`.
            current = Config(Reg("a"), Reg("b", enabled: false), Reg("c"));
            await Task.Delay(2500);
            lock (polled) polled.Clear();
            await Task.Delay(2500);

            lock (polled) polled.Should().Contain("a").And.Contain("c").And.NotContain("b");
            lock (lines) lines.Should().Contain(l => l.Contains("+o/c") && l.Contains("-o/b"));
            actions.Verify(a => a.GetDefaultBranchShaAsync("o", "c", It.IsAny<CancellationToken>()), Times.AtLeastOnce,
                "a repository switched on gets its claims checked like one present at start");
        }
        finally
        {
            cts.Cancel();
            await run;
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task A_runners_json_that_cannot_be_read_mid_write_keeps_the_current_repositories()
    {
        var calls = 0;
        var config = new Mock<IRunnerConfigurationService>();
        config.Setup(c => c.LoadAsync()).Returns(() =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromResult(Config(Reg("a")))
                // What LoadAsync returns for a file it cannot parse: an empty configuration.
                : Task.FromResult(new RunnerConfiguration()));

        var auth = new Mock<IGitHubAuthenticationService>();
        auth.Setup(a => a.GetStoredTokenAsync(null)).ReturnsAsync(new GitHubStoredToken
        {
            AccessToken = SecretValue.From("ghp_test"),
            IsValid = true,
            Scopes = new[] { "repo" }
        });
        var pool = new Mock<INamedContainerPool>();
        pool.Setup(p => p.GetAll()).Returns(new List<NamedContainerEntry>().AsReadOnly());
        var polls = 0;
        var actions = new Mock<IGitHubActionsService>();
        actions.Setup(a => a.GetQueuedRunsAsync("o", "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { Interlocked.Increment(ref polls); return new List<QueuedWorkflowRun>(); });

        var journal = Path.Combine(Path.GetTempPath(), $"pks-claims-{Guid.NewGuid():N}.txt");
        var daemon = new RunnerDaemonService(
            config.Object, actions.Object, new Mock<IRunnerContainerService>().Object, auth.Object,
            new Mock<IGitHubApiClient>().Object, pool.Object, new Mock<ICoolifyTokenStore>().Object,
            new Mock<ILogger<RunnerDaemonService>>().Object, claimJournalPath: journal);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await daemon.RunAsync(cts.Token);
        File.Delete(journal);

        calls.Should().BeGreaterThan(1, "the file is read again while running");
        polls.Should().BeGreaterThan(2, "a bad read must not stop the repositories already being served");
    }
}
