using FluentAssertions;
using PKS.Infrastructure.Services.Runner;
using Xunit;

namespace PKS.CLI.Tests.Services.Runner;

public class TaskVolumesTests
{
    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Speed", "Fast")]
    public void ATasksVolume_IsLeftToTheCleanupThatSparesUnsavedWork()
    {
        var name = TaskVolumes.NameFor("0A1B2C3D4E5F6071");
        name.Should().Be("devcontainer-task-0a1b2c3d4e5f6071");

        RunnerReaperParsing.SelectStaleWorkspaceCandidates([name], new ReapOptions { WorkspaceStaleAfter = TimeSpan.FromDays(7) })
            .Should().Equal(name);
        RunnerReaperParsing.HasUnsavedWork(0, "DIRTY /w/repo").Should().BeTrue();
    }
}
