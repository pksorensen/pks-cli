using PKS.Infrastructure.Services.Agentics;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Commands.Agentics.Runner;

/// <summary>
/// <c>pks agentics runner run --sponsor &lt;owner&gt;</c>: one host runner for a sponsor's own projects
/// and every owner its integration app provisioned. A customer created by the sponsor's app is
/// picked up on the next reconcile (within a minute) with nobody starting anything — the same
/// <see cref="InstallationRunnerHost"/> a self-hosted box runs, fed by the platform's sponsor
/// endpoint instead of the box's installation key.
///
/// It signs in as the user from <c>pks agentics init</c>, who must hold the sponsor. Jobs use the
/// sponsor's Claude login: <c>pks agentics runner claude-login --local --volume pks-claude-&lt;sponsor&gt;</c>.
/// </summary>
internal static class SponsorRunnerMode
{
    public static async Task<int> RunAsync(
        string sponsor,
        string server,
        IAgenticsAuthService auth,
        IAgenticsRunnerConfigurationService registrations,
        IAnsiConsole console)
    {
        // Plain lines, not markup: project output carries brackets.
        void Log(string line) => console.WriteLine(line);

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var source = new SponsorProjectSource(http, auth, server, sponsor);

        // Fail fast on the two mistakes an operator can make — not signed in, or signed in as
        // someone who does not hold the sponsor — instead of logging them once a minute forever.
        try
        {
            var projects = await source.ListProjectsAsync(cts.Token);
            Log($"Sponsor {sponsor}: {projects.Count} project(s) to serve");
        }
        catch (InvalidOperationException ex)
        {
            console.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }

        Log($"Claude credentials for every job: volume {ClaudeCredentialVolumes.ResolveVolumeName(sponsor, "-", null, "runner")}");
        var host = new InstallationRunnerHost(
            source,
            registrations,
            new ChildProcessProjectRunnerLauncher(RunnerLauncher.ResolveSelf(), Log),
            Log);
        await host.RunAsync(cts.Token);
        return 0;
    }
}
