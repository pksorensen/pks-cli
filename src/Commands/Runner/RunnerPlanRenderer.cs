using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Commands.Runner;

/// <summary>
/// Renders a <see cref="ReapPlan"/> for a human, identically on every surface that shows one.
///
/// <para>Shared rather than duplicated because the startup prompt asks the user to approve the same
/// thing <c>runner cleanup --dry-run --stale-after 24</c> prints: if the two tables could drift, a
/// dry run would stop being a rehearsal of what startup is about to do.</para>
/// </summary>
internal static class RunnerPlanRenderer
{
    public static void Render(IAnsiConsole console, ReapPlan plan)
    {
        if (plan.Containers.Count > 0)
        {
            var table = new Table()
                .Title("[bold]Containers[/]")
                .AddColumn("ID")
                .AddColumn("Name")
                .AddColumn("Kind")
                .AddColumn("Age")
                .AddColumn("State");

            var now = DateTimeOffset.UtcNow;

            foreach (var container in plan.Containers)
            {
                table.AddRow(
                    container.Id[..Math.Min(12, container.Id.Length)],
                    container.Name.EscapeMarkup(),
                    container.Kind.ToString(),
                    container.AgeAt(now) is { } age ? $"{age.TotalHours:F0}h" : "?",
                    // A running row is one the idle probe cleared; saying so is what makes an
                    // unexpected line in a dry run obvious before it is removed for real.
                    container.IsRunning ? "running, idle" : "exited");
            }

            console.Write(table);
        }

        if (plan.AttachedVolumes.Count > 0)
        {
            console.MarkupLine($"[grey]Volumes owned by those containers: {plan.AttachedVolumes.Count}[/]");
        }

        if (plan.OrphanVolumes.Count > 0)
        {
            // The population with no container left to point at it — the one that reached 319 GB.
            console.MarkupLine($"[yellow]Orphaned volumes (no container references them): {plan.OrphanVolumes.Count}[/]");
        }

        if (plan.StaleWorkspaceVolumes.Count > 0)
        {
            // Said out loud, with what it is rather than just how many: this is the one family in a
            // plan that can take a failed job's unpushed commits with it.
            console.MarkupLine(
                $"[yellow]Abandoned job workspaces (no container, past the workspace age gate): " +
                $"{plan.StaleWorkspaceVolumes.Count}[/]");
            console.MarkupLine("[grey]  These are devcontainer-* clones; a failed job's unpushed commits would be in one.[/]");
        }
    }
}
