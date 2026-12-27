using FluentAssertions;
using PKS.Commands.Agentics.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Core")]
public sealed class RunnerPollLoopTests
{
    [Fact]
    public async Task ARequestThatTimesOutDoesNotStopTheRunner()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var polls = 0;
        var errors = new List<Exception>();

        await AgenticsRunnerRunCommand.PollUntilStoppedAsync(() =>
        {
            if (++polls == 1) throw new TaskCanceledException("the request timed out", new TimeoutException());
            stop.Cancel();
            return Task.CompletedTask;
        }, errors.Add, TimeSpan.FromMilliseconds(1), stop.Token);

        polls.Should().Be(2);
        errors.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
    }

    [Fact]
    public async Task BeingStoppedInTheMiddleOfARequestEndsTheLoopWithoutAnError()
    {
        using var stop = new CancellationTokenSource();
        var errors = new List<Exception>();

        await AgenticsRunnerRunCommand.PollUntilStoppedAsync(() =>
        {
            stop.Cancel();
            throw new TaskCanceledException();
        }, errors.Add, TimeSpan.FromMinutes(1), stop.Token);

        errors.Should().BeEmpty();
    }
}
