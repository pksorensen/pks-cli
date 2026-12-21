using System.ComponentModel;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Security;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.GitHub.Runner;

/// <summary>
/// Start the runner daemon to poll for and execute queued workflow runs
/// </summary>
public class RunnerStartCommand : RunnerCommand<RunnerStartCommand.Settings>
{
    private readonly IRunnerDaemonService _daemonService;
    private readonly IRunnerContainerService _containerService;
    private readonly IRunnerConfigurationService _configService;
    private readonly IGitHubAuthenticationService _authService;
    private readonly IJobTokenService _jobTokenService;
    private readonly ICoolifyTokenStore _coolifyTokenStore;
    private readonly IRegistryConfigurationService _registryConfig;
    private readonly ICertStore _certStore;
    private readonly PKS.Infrastructure.Services.Runner.IRunnerReaper _reaper;
    private readonly PKS.Infrastructure.Services.Expo.IExpoCredentialService _expoCredentials;
    private readonly PKS.Infrastructure.Services.TypeSafe.ITypeSafeCredentialService? _typeSafe;
    private readonly ICoolifyLookupService? _coolifyLookup;

    public RunnerStartCommand(
        IRunnerDaemonService daemonService,
        IRunnerContainerService containerService,
        IRunnerConfigurationService configService,
        IGitHubAuthenticationService authService,
        IJobTokenService jobTokenService,
        ICoolifyTokenStore coolifyTokenStore,
        IRegistryConfigurationService registryConfig,
        ICertStore certStore,
        PKS.Infrastructure.Services.Runner.IRunnerReaper reaper,
        PKS.Infrastructure.Services.Expo.IExpoCredentialService expoCredentials,
        IAnsiConsole console,
        PKS.Infrastructure.Services.TypeSafe.ITypeSafeCredentialService? typeSafe = null,
        ICoolifyLookupService? coolifyLookup = null)
        : base(console)
    {
        _daemonService = daemonService ?? throw new ArgumentNullException(nameof(daemonService));
        _containerService = containerService ?? throw new ArgumentNullException(nameof(containerService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _jobTokenService = jobTokenService ?? throw new ArgumentNullException(nameof(jobTokenService));
        _coolifyTokenStore = coolifyTokenStore ?? throw new ArgumentNullException(nameof(coolifyTokenStore));
        _registryConfig = registryConfig ?? throw new ArgumentNullException(nameof(registryConfig));
        _certStore = certStore ?? throw new ArgumentNullException(nameof(certStore));
        _reaper = reaper ?? throw new ArgumentNullException(nameof(reaper));
        _expoCredentials = expoCredentials ?? throw new ArgumentNullException(nameof(expoCredentials));
        _typeSafe = typeSafe;
        _coolifyLookup = coolifyLookup;
    }

    public class Settings : RunnerSettings
    {
        [CommandOption("--max-jobs <MAX_JOBS>")]
        [Description("Maximum number of concurrent jobs (default: 1)")]
        public int? MaxJobs { get; set; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        return ExecuteAsync(context, settings).GetAwaiter().GetResult();
    }

    public async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        try
        {
            DisplayBanner("Start");

            // 0. Reap what the previous runner could not. A runner killed by a reboot never reaches
            // its job-end cleanup, so startup is the only moment its leftovers get collected.
            await PKS.Commands.Runner.RunnerStartupSweep.RunAsync(_reaper, Console);

            // 1. Pre-flight: authentication (with auto-refresh)
            DisplayInfo("Running pre-flight checks...");

            var isAuthenticated = await WithSpinnerAsync("Checking authentication...", async () =>
                await _authService.IsAuthenticatedAsync());

            if (!isAuthenticated)
            {
                // Try refreshing the token first
                DisplayWarning("Token expired, attempting refresh...");
                var refreshed = await WithSpinnerAsync("Refreshing token...", async () =>
                    await _authService.RefreshTokenAsync());

                if (refreshed != null)
                {
                    DisplaySuccess("Token refreshed");
                    isAuthenticated = true;
                }
                else
                {
                    // Refresh failed — run device code flow inline
                    DisplayWarning("Refresh failed. Starting login flow...");
                    Console.WriteLine();

                    var deviceCode = await _authService.InitiateDeviceCodeFlowAsync();
                    Console.MarkupLine($"[yellow]Open:[/]  [link]{deviceCode.VerificationUri}[/]");
                    Console.MarkupLine($"[yellow]Code:[/]  [bold cyan]{deviceCode.UserCode}[/]");
                    Console.WriteLine();
                    DisplayInfo("Waiting for authorization...");

                    PKS.Infrastructure.Services.Models.GitHubDeviceAuthStatus? authResult = null;
                    var expiresAt = DateTime.UtcNow.AddSeconds(deviceCode.ExpiresIn);
                    var pollInterval = TimeSpan.FromSeconds(Math.Max(deviceCode.Interval, 5));

                    while (DateTime.UtcNow < expiresAt)
                    {
                        await Task.Delay(pollInterval);
                        authResult = await _authService.PollForAuthenticationAsync(deviceCode.DeviceCode);

                        if (authResult.IsAuthenticated)
                            break;

                        if (authResult.Error == "authorization_pending" || authResult.Error == "slow_down")
                        {
                            if (authResult.Error == "slow_down")
                                pollInterval = pollInterval.Add(TimeSpan.FromSeconds(5));
                            continue;
                        }
                        break;
                    }

                    if (authResult == null || !authResult.IsAuthenticated)
                    {
                        var errorDetail = authResult?.ErrorDescription ?? authResult?.Error ?? "authorization timed out";
                        DisplayError($"Authentication failed: {errorDetail}");
                        return 1;
                    }

                    await _authService.StoreTokenAsync(new PKS.Infrastructure.Services.Models.GitHubStoredToken
                    {
                        AccessToken = SecretValue.From(authResult.AccessToken),
                        RefreshToken = SecretValue.From(authResult.RefreshToken),
                        Scopes = authResult.Scopes,
                        CreatedAt = DateTime.UtcNow,
                        ExpiresAt = authResult.ExpiresAt,
                        IsValid = true,
                        LastValidated = DateTime.UtcNow
                    });

                    isAuthenticated = true;
                }
            }

            if (!isAuthenticated)
            {
                DisplayError("Not authenticated with GitHub.");
                return 1;
            }

            DisplaySuccess("Authenticated with GitHub");

            // 2. Pre-flight: Docker and devcontainer CLI
            var (dockerOk, devcontainerCliOk, prereqError) = await WithSpinnerAsync(
                "Checking Docker and devcontainer CLI...", async () =>
                    await _containerService.CheckPrerequisitesAsync());

            if (!dockerOk)
            {
                DisplayError("Docker is not available.");
                if (!string.IsNullOrEmpty(prereqError))
                    DisplayWarning(prereqError);
                return 1;
            }

            if (!devcontainerCliOk)
            {
                DisplayError("devcontainer CLI is not installed.");
                DisplayWarning("Install it with: npm install -g @devcontainers/cli");
                return 1;
            }

            DisplaySuccess("Docker and devcontainer CLI available");

            // 3. Load registrations (optionally filter by --repo)
            var registrations = await WithSpinnerAsync("Loading registrations...", async () =>
                await _configService.ListRegistrationsAsync());

            if (!string.IsNullOrEmpty(settings.Repository))
            {
                var (owner, repo) = ParseRepository(settings.Repository);
                registrations = registrations
                    .Where(r =>
                        string.Equals(r.Owner, owner, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Repository, repo, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var enabledRegistrations = registrations.Where(r => r.Enabled).ToList();

            if (!enabledRegistrations.Any())
            {
                DisplayError("No enabled runner registrations found.");
                DisplayWarning("Use 'pks github runner register --repo owner/repo' to add one.");
                return 1;
            }

            // Apply --max-jobs override if specified
            if (settings.MaxJobs.HasValue && settings.MaxJobs.Value > 0)
            {
                var config = await _configService.LoadAsync();
                config.MaxConcurrentJobs = settings.MaxJobs.Value;
                await _configService.SaveAsync(config);
                DisplaySuccess($"Found {enabledRegistrations.Count} enabled registration(s) (max {settings.MaxJobs.Value} concurrent jobs)");
            }
            else
            {
                DisplaySuccess($"Found {enabledRegistrations.Count} enabled registration(s)");
            }
            Console.WriteLine();

            // 4. Set up log file
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".pks-cli");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "runner.log");

            // Cache hits, refreshes and 429 retries of the Coolify lookup belong in this file: its
            // ILogger is filtered to warnings on the console, and this is where a failed deploy is
            // investigated from.
            if (_coolifyLookup != null)
                _coolifyLookup.Diagnostics = msg => AppendLog(logPath, $"[coolify] {msg}");

            // 5. Start credential server for git operations inside containers
            var firstRegistration = enabledRegistrations.First();
            await using var credentialServer = new GitCredentialServer(
                _authService,
                firstRegistration.Id,
                msg =>
                {
                    AppendLog(logPath, $"[cred-server] {msg}");
                },
                _jobTokenService,
                _coolifyTokenStore,
                _registryConfig,
                _certStore,
                _expoCredentials,
                typeSafe: _typeSafe);
            await credentialServer.StartAsync();
            DisplaySuccess($"Credential server started: {credentialServer.SocketPath}");
            DisplayInfo($"Detailed logs: {logPath}");
            DisplayInfo("Starting daemon... Press Ctrl+C to stop.");
            Console.WriteLine();

            // Ring buffer of recent events for the live table
            var recentEvents = new List<(DateTime Time, string Message, string Color)>();
            var maxEvents = 12;
            var eventsLock = new object();

            void AddEvent(string message, string color = "dim")
            {
                lock (eventsLock)
                {
                    recentEvents.Add((DateTime.UtcNow, message, color));
                    if (recentEvents.Count > maxEvents)
                        recentEvents.RemoveAt(0);
                }

                AppendLog(logPath, message);
            }

            // 5. Wire up daemon events
            _daemonService.JobStarted += (_, job) =>
            {
                AddEvent(
                    $"Job started: {job.Registration.Owner}/{job.Registration.Repository} run #{job.RunId}",
                    "green");
            };

            _daemonService.JobCompleted += (_, job) =>
            {
                // Abandoned is neither: the dispatch was called off, the GitHub job is fine.
                var color = job.Status switch
                {
                    RunnerJobStatus.Completed => "green",
                    RunnerJobStatus.Abandoned => "yellow",
                    _ => "red"
                };
                var what = job.Status == RunnerJobStatus.Abandoned ? "Dispatch abandoned" : $"Job {job.Status}";
                AddEvent(
                    $"{what}: {job.Registration.Owner}/{job.Registration.Repository} run #{job.RunId}",
                    color);
            };

            _daemonService.StatusChanged += (_, message) =>
            {
                // Skip noisy polling messages in the event log, keep them in the file only
                if (message.StartsWith("Polled "))
                {
                    AppendLog(logPath, message);
                    return;
                }

                AddEvent(message);
            };

            // 6. Start daemon with clean live display
            using var cts = new CancellationTokenSource();
            System.Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                AddEvent("Shutdown requested, finishing active jobs...", "yellow");
                _daemonService.RequestShutdown();
                cts.Cancel();
            };

            // Repeat the startup sweep while the daemon runs: a runner that works is never restarted,
            // so a startup-only sweep is one that never runs. Each job gets a fresh named container;
            // this is what removes them once they are a day old and idle.
            _ = PKS.Commands.Runner.RunnerPeriodicSweep.Start(_reaper, message => AddEvent(message), cts.Token);

            await Console.Live(BuildStatusTable(_daemonService.GetStatus(), recentEvents, eventsLock))
                .AutoClear(true)
                .StartAsync(async ctx =>
                {
                    // Refresh the live display periodically
                    var refreshTask = Task.Run(async () =>
                    {
                        while (!cts.Token.IsCancellationRequested)
                        {
                            try
                            {
                                await Task.Delay(1000, cts.Token);
                                ctx.UpdateTarget(BuildStatusTable(_daemonService.GetStatus(), recentEvents, eventsLock));
                                ctx.Refresh();
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }
                    }, cts.Token);

                    try
                    {
                        await _daemonService.RunAsync(cts.Token, credentialServer.SocketDirectory);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on shutdown
                    }

                    // Wait for refresh to finish
                    try { await refreshTask; } catch (OperationCanceledException) { }
                });

            Console.WriteLine();
            DisplaySuccess("Runner daemon stopped.");

            // Display final summary
            var finalStatus = _daemonService.GetStatus();
            DisplayInfo($"Total jobs completed: {finalStatus.TotalJobsCompleted}");
            DisplayInfo($"Total jobs failed: {finalStatus.TotalJobsFailed}");
            DisplayInfo($"Full log: {logPath}");

            return 0;
        }
        catch (Exception ex)
        {
            DisplayError($"Runner daemon failed: {ex.Message}");
            if (settings.Verbose)
            {
                Console.WriteException(ex);
            }
            return 1;
        }
    }

    private static readonly object LogFileLock = new();
    private const long MaxLogBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Appends one timestamped line to the daemon log, rotating at 16 MB. Without this the log grows
    /// without bound — 24 registrations polling every 30 s had produced a 131 MB file.
    /// </summary>
    private static void AppendLog(string logPath, string message)
    {
        try
        {
            lock (LogFileLock)
            {
                var info = new FileInfo(logPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    var rotated = logPath + ".1";
                    if (File.Exists(rotated))
                        File.Delete(rotated);
                    File.Move(logPath, rotated);
                }

                File.AppendAllText(logPath, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] {message}\n");
            }
        }
        catch
        {
            // Don't let log writing crash the daemon
        }
    }

    private static Table BuildStatusTable(
        RunnerDaemonStatus status,
        List<(DateTime Time, string Message, string Color)> recentEvents,
        object eventsLock)
    {
        var table = new Table()
            .Title("[cyan bold]Runner Daemon[/]")
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Blue)
            .Expand();

        table.AddColumn(new TableColumn("[yellow]Property[/]").Width(20));
        table.AddColumn(new TableColumn("[cyan]Value[/]"));

        var runningText = status.IsRunning ? "[green]Running[/]" : "[red]Stopped[/]";
        var uptime = status.StartedAt.HasValue
            ? (DateTime.UtcNow - status.StartedAt.Value).ToString(@"hh\:mm\:ss")
            : "-";

        table.AddRow("Status", runningText);
        table.AddRow("Uptime", uptime);
        table.AddRow("Active / Done / Failed",
            $"[bold]{status.ActiveJobs.Count}[/] / [green]{status.TotalJobsCompleted}[/] / [red]{status.TotalJobsFailed}[/]");

        // Active jobs
        if (status.ActiveJobs.Any())
        {
            table.AddEmptyRow();
            foreach (var job in status.ActiveJobs)
            {
                var statusColor = job.Status switch
                {
                    RunnerJobStatus.Cloning => "blue",
                    RunnerJobStatus.Building => "yellow",
                    RunnerJobStatus.Running => "green",
                    RunnerJobStatus.Cleaning => "dim",
                    _ => "white"
                };

                var elapsed = (DateTime.UtcNow - job.StartedAt).ToString(@"hh\:mm\:ss");
                var jobName = string.IsNullOrEmpty(job.WorkflowJobName) ? "(unknown job)" : job.WorkflowJobName;
                var detail = string.IsNullOrEmpty(job.Detail) ? "" : $" — {job.Detail}";

                table.AddRow(
                    $"[{statusColor}]{job.Status}[/] [dim]{elapsed}[/]",
                    $"{job.Registration.Owner}/{job.Registration.Repository} #{job.RunId} [bold]{jobName.EscapeMarkup()}[/]{detail.EscapeMarkup()}");

                if (!string.IsNullOrEmpty(job.RunnerName))
                    table.AddRow("", $"[dim]{job.RunnerName.EscapeMarkup()}[/]");
            }
        }

        // Recent events
        List<(DateTime Time, string Message, string Color)> events;
        lock (eventsLock)
        {
            events = new List<(DateTime, string, string)>(recentEvents);
        }

        if (events.Any())
        {
            table.AddEmptyRow();
            table.AddRow("[bold yellow]Recent Activity[/]", "");

            foreach (var evt in events)
            {
                var time = evt.Time.ToString("HH:mm:ss");
                table.AddRow(
                    $"[dim]{time}[/]",
                    $"[{evt.Color}]{evt.Message.EscapeMarkup()}[/]");
            }
        }

        return table;
    }
}
