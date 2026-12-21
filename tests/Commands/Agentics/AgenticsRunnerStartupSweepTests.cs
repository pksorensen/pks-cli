using FluentAssertions;
using Moq;
using PKS.Commands.Agentics.Runner;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Agent;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using PKS.CLI.Tests.Security;
using Spectre.Console.Testing;
using Xunit;

namespace PKS.CLI.Tests.Commands.Agentics;

/// <summary>
/// A runner started with <c>--no-prompt</c> in a tmux pane has a real terminal and nobody at it.
/// On 2026-12-20 four of nine such runners on the main host sat at "Clean up 2 container(s)…?"
/// after a restart, taking no jobs, until somebody looked.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Speed", "Fast")]
[Collection("RunnerPromptingSeam")]
public class AgenticsRunnerStartupSweepTests
{
    [Fact]
    public async Task With_no_prompt_on_an_interactive_terminal_the_startup_cleanup_runs_without_asking()
    {
        var reaper = new Mock<IRunnerReaper>();
        reaper.Setup(r => r.PlanAsync(It.IsAny<ReapOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReapPlan
            {
                Containers = new[]
                {
                    new RunnerContainerInfo("abcdef0123456789", "stale_one", true, RunnerContainerKind.Ephemeral, "abc", Array.Empty<string>())
                    { IsIdle = true, CreatedAt = DateTimeOffset.UtcNow.AddDays(-2) }
                }
            });
        reaper.Setup(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReapResult { ContainersRemoved = 1 });

        // A tmux pane: stdin is a real terminal, and nobody is at it.
        var console = new TestConsole().Interactive();
        var original = PKS.Commands.Runner.RunnerPrompting.InputRedirected;
        PKS.Commands.Runner.RunnerPrompting.InputRedirected = () => false;
        try
        {
            var foundry = new Mock<IAzureFoundryAuthService>();
            var command = new AgenticsRunnerRunCommand(
                new Mock<IAgenticsRunnerConfigurationService>().Object,
                new Mock<IDevcontainerSpawnerService>().Object,
                new Mock<IHttpClientFactory>().Object,
                new Mock<IGitHubAuthenticationService>().Object,
                foundry.Object,
                new AzureFoundryAuthConfig(),
                new AgentChatProviderFactory(new Mock<IConfigurationService>().Object, new HttpClient(), FakeSecretResolver.Empty, foundry.Object),
                console,
                new Mock<IRunnerExecutionCapabilityProbe>().Object,
                reaper: reaper.Object);

            var settings = new AgenticsRunnerRunCommand.Settings { Project = "o/p", NoPrompt = true, InProcess = false };

            // Only the startup sweep is under test; what the runner does after it does not matter here.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var run = Task.Run(async () => { try { await command.ExecuteAsync(null!, settings); } catch { } });
            while (!cts.IsCancellationRequested &&
                   reaper.Invocations.All(i => i.Method.Name != nameof(IRunnerReaper.ReapAsync)) &&
                   !console.Output.Contains("Clean up") && !run.IsCompleted)
                await Task.Delay(50);

            console.Output.Should().NotContain("Clean up", "nobody is there to answer");
            reaper.Verify(r => r.ReapAsync(It.IsAny<ReapPlan>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            PKS.Commands.Runner.RunnerPrompting.InputRedirected = original;
        }
    }
}

/// <summary>
/// <see cref="PKS.Commands.Runner.RunnerPrompting.InputRedirected"/> is process-wide; a test that
/// changes it must not run beside tests that read it.
/// </summary>
[CollectionDefinition("RunnerPromptingSeam", DisableParallelization = true)]
public class RunnerPromptingSeamCollection { }
