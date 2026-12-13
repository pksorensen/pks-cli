using System.ComponentModel;
using PKS.Commands.Runner;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Agentics.Runner;

/// <summary>
/// Removes the devcontainers and volumes left behind by Agentics runner jobs.
///
/// <para>Superseded the ADR 0002 runner-instance heuristic, which asked <c>pgrep</c> whether any
/// runner process was alive and spared every labelled container if one was. The container's own
/// state answers that better: a running container is never touched, and an exited one cannot be the
/// warm container a live runner is about to reuse. The real work now happens in
/// <see cref="IRunnerReaper"/>, which also removes the volumes the old command left behind.</para>
/// </summary>
public sealed class AgenticsRunnerCleanupCommand : RunnerCleanupCommandBase<AgenticsRunnerCleanupCommand.Settings>
{
    public AgenticsRunnerCleanupCommand(IAnsiConsole console, IRunnerReaper reaper)
        : base(console, reaper)
    {
    }

    public sealed class Settings : AgenticsRunnerSettings, IRunnerCleanupSettings
    {
        [Description("Show what would be removed without removing anything.")]
        [CommandOption("-n|--dry-run")]
        public bool DryRun { get; set; }

        [Description("Skip the confirmation prompt.")]
        [CommandOption("-y|--yes")]
        public bool Yes { get; set; }

        [Description("Also remove exited named runners and devcontainers spawned outside a runner.")]
        [CommandOption("--all")]
        public bool All { get; set; }

        [Description("Also remove claude-code-config-* session transcripts. These feed Brain/ASF ingest.")]
        [CommandOption("--include-transcripts")]
        public bool IncludeTranscripts { get; set; }

        [Description("Also remove dangling devcontainer-* workspace volumes. These can hold unpushed work.")]
        [CommandOption("--include-workspaces")]
        public bool IncludeWorkspaces { get; set; }

        [Description("Also remove runner containers older than this many hours, including running ones that docker top shows are idle. The startup sweep uses 24.")]
        [CommandOption("--stale-after")]
        public double? StaleAfterHours { get; set; }

        [Description("Also remove dangling devcontainer-* workspace volumes older than this many hours, without taking the whole family. The startup sweep uses 168 (7 days).")]
        [CommandOption("--workspace-stale-after")]
        public double? WorkspaceStaleAfterHours { get; set; }
    }
}
