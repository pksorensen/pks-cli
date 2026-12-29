using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

[Trait("Category", "Unit")]
public class ThreadTurnSlotsTests
{
    [Fact]
    public void TurnsOfDifferentTasksRunBesideEachOther()
    {
        var turns = new ThreadTurnSlots(2);
        turns.TryTake("a", "task-1").Should().BeTrue();
        turns.TryTake("b", "task-2").Should().BeTrue();
        turns.IsFull.Should().BeTrue();
        turns.TryTake("c", "task-3").Should().BeFalse();
        turns.Release("a");
        turns.TryTake("c", "task-3").Should().BeTrue();
    }

    [Fact]
    public void ATaskHasOneTurnAtATime()
    {
        var turns = new ThreadTurnSlots(4);
        turns.TryTake("a", "task-1").Should().BeTrue();
        turns.TryTake("a", "task-1").Should().BeFalse("a poll can still list a job that is being claimed");
        turns.TryTake("b", "task-1").Should().BeFalse();
        turns.Release("a");
        turns.TryTake("b", "task-1").Should().BeTrue();
    }
}
