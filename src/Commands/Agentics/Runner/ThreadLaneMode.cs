using System.Runtime.InteropServices;
using PKS.Infrastructure.Services.Agentics;
using PKS.Infrastructure.Services.Runner.Threads;
using Spectre.Console;

namespace PKS.Commands.Agentics.Runner;

/// <summary>
/// <c>pks agentics runner run --threads</c>: the machine's one thread lane, beside its ordinary
/// runners. It checks that the machine is fit for it and then hands over to <see cref="ThreadLane"/>.
/// </summary>
public static class ThreadLaneMode
{
    public static async Task<int> RunAsync(AgenticsRunnerRunCommand.Settings settings, IAgenticsAuthService? auth, IAnsiConsole console)
    {
        if (!OperatingSystem.IsLinux())
        {
            console.MarkupLine("[red]--threads needs Linux.[/]");
            return 1;
        }
        if (Refuse(settings) is { } refusal)
        {
            console.MarkupLine($"[red]{refusal.EscapeMarkup()}[/]");
            return 1;
        }

        // Written straight out: wrapping a log line at the console width makes it unsearchable.
        void Log(string message) => console.Profile.Out.Writer.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

        var root = Path.GetFullPath(settings.State!);
        ThreadLaneState state;
        try
        {
            if (ThreadLaneMachine.RefuseStateFolder(root) is { } unfit)
                throw new InvalidOperationException($"the state folder cannot be used: {unfit}");
            state = ThreadLaneState.Open(root);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            console.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }

        using (state)
        {
            if (ThreadLaneMachine.SystemdService() is { } unit)
                console.MarkupLine($"[bold yellow]WARNING: this runner is part of the systemd service {unit.EscapeMarkup()}. Stopping or restarting it also stops every awake thread. " +
                    "Give the lane its own unit with KillMode=process.[/]");

            // Neither signal touches the workers. They run in their own sessions, and the next lane finds them again.
            using var stop = new CancellationTokenSource();
            void OnSignal(PosixSignalContext signal)
            {
                signal.Cancel = true;
                stop.Cancel();
            }
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

            // Redirects are not followed: they would carry a claim or a grant somewhere else.
            using var http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            { Timeout = Timeout.InfiniteTimeSpan };

            Log($"thread lane {state.Host.HostId}, state in {root}");
            var lane = new ThreadLane(
                state, new ThreadLanePlatform(http), Path.GetFullPath(settings.Policy!), settings.Server,
                BinaryPath(settings.VibecastBinary), audience => UserTokenAsync(auth, audience), Log);
            await lane.RunAsync(PollInterval(settings.PollingInterval), stop.Token);
            Log($"stopped; {lane.Awake} awake thread(s) keep running");
            return 0;
        }
    }

    internal static string? Refuse(AgenticsRunnerRunCommand.Settings settings)
    {
        if (settings.Project is not null || settings.Sponsor is not null || settings.InProcess)
            return "--threads serves every project in the policy file and cannot be combined with --project, --sponsor or --inprocess.";
        if (string.IsNullOrWhiteSpace(settings.State) || string.IsNullOrWhiteSpace(settings.Policy))
            return "--threads needs --state <DIR> and --policy <FILE>.";
        return null;
    }

    /// <summary>Somebody is waiting for a wake, so the ordinary runner's default of 10 seconds is
    /// too slow here. Any other value was chosen on purpose.</summary>
    internal static TimeSpan PollInterval(int seconds) => TimeSpan.FromSeconds(seconds == 10 ? 2 : Math.Max(1, seconds));

    /// <summary>Workers do not start in this folder, so a relative path has to be settled now.</summary>
    private static string? BinaryPath(string? binary) =>
        string.IsNullOrWhiteSpace(binary) ? null : binary.Contains('/') ? Path.GetFullPath(binary) : binary;

    private static async Task<string?> UserTokenAsync(IAgenticsAuthService? auth, string audience)
    {
        var token = Environment.GetEnvironmentVariable("AGENTICS_REGISTRATION_TOKEN");
        if (!string.IsNullOrWhiteSpace(token)) return token.Trim();
        return auth is null ? null : await auth.GetUserTokenAsync(audience, null);
    }
}
