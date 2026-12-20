using System.ComponentModel;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.GitHub.Runner;

/// <summary>
/// One command from a fresh machine to a runner that is ready to start: checks Docker and the
/// devcontainer CLI (and offers to install the CLI), signs in to GitHub, lists the repositories
/// the runner can serve, and lets the user switch them on and off in the terminal.
/// </summary>
public class RunnerInitCommand : RunnerCommand<RunnerInitCommand.Settings>
{
    private readonly IGitHubAuthenticationService _authService;
    private readonly IGitHubApiClient _apiClient;
    private readonly IRunnerConfigurationService _configService;
    private readonly IRunnerContainerService _containerService;
    private readonly IProcessRunner _processRunner;
    private readonly IRunnerRepoDiscovery _discovery;

    public RunnerInitCommand(
        IGitHubAuthenticationService authService,
        IGitHubApiClient apiClient,
        IRunnerConfigurationService configService,
        IRunnerContainerService containerService,
        IProcessRunner processRunner,
        IAnsiConsole console)
        : base(console)
    {
        _authService = authService;
        _apiClient = apiClient;
        _configService = configService;
        _containerService = containerService;
        _processRunner = processRunner;
        // Built here, not injected: IGitHubApiClient is a transient typed client, and discovery
        // must use the very instance this command puts the token on.
        _discovery = new RunnerRepoDiscovery(apiClient);
    }

    public class Settings : GitHubSettings
    {
        [CommandOption("--enable <REPO>")]
        [Description("Switch owner/repo on without the interactive picker. Repeatable.")]
        public string[] Enable { get; set; } = Array.Empty<string>();

        [CommandOption("--disable <REPO>")]
        [Description("Switch owner/repo off without the interactive picker. Repeatable.")]
        public string[] Disable { get; set; } = Array.Empty<string>();

        [CommandOption("--all")]
        [Description("Also offer repositories without a .devcontainer/devcontainer.json or .devcontainer.json")]
        public bool All { get; set; }

        [CommandOption("--labels <LABELS>")]
        [Description("Labels for newly added repositories (default: devcontainer-runner)")]
        public string? Labels { get; set; }

        [CommandOption("-y|--yes")]
        [Description("Install the devcontainer CLI without asking, if it is missing (on Ubuntu/Debian as root also Node.js 22 from NodeSource)")]
        public bool Yes { get; set; }

        [CommandOption("--engine <ENGINE>")]
        [Description("Windows: container engine for the WSL runner — engine (Docker Engine in WSL, default), podman, desktop")]
        public string? Engine { get; set; }

        [CommandOption("--skip-checks")]
        [Description("Skip the Docker and devcontainer CLI checks")]
        public bool SkipChecks { get; set; }
    }

    public override int Execute(CommandContext context, Settings settings)
        => ExecuteAsync(settings).GetAwaiter().GetResult();

    public async Task<int> ExecuteAsync(Settings settings)
    {
        DisplayBanner("Init");

        // The runner cannot run on Windows itself, so on Windows init prepares WSL2 and
        // continues inside it with the same arguments.
        if (OperatingSystem.IsWindows() && !settings.SkipChecks)
            return await WindowsAsync(settings);

        // ── 1. Machine ───────────────────────────────────────────────────────
        var machineReady = settings.SkipChecks || await CheckMachineAsync(settings);
        Console.WriteLine();

        // ── 2. GitHub ────────────────────────────────────────────────────────
        Console.MarkupLine("[bold]GitHub[/]");
        if (!await GitHubDeviceLogin.EnsureAuthenticatedAsync(_authService, Console))
            return 1;
        var token = await _authService.GetStoredTokenAsync();
        if (token is null || !token.AccessToken.HasValue)
        {
            DisplayError("No GitHub token stored after login.");
            return 1;
        }
        _apiClient.SetAuthenticationToken(token.AccessToken);
        DisplaySuccess("Signed in");
        Console.WriteLine();

        // ── 3. Repositories ──────────────────────────────────────────────────
        List<RunnerRepoCandidate> repos;
        try
        {
            repos = await Console.Status().Spinner(Spinner.Known.Dots).StartAsync("Listing repositories...",
                async ctx => await _discovery.DiscoverAsync(new Progress<string>(m => ctx.Status(m.EscapeMarkup()))));
        }
        catch (GitHubApiException ex)
        {
            DisplayError($"Could not list repositories: {ex.Message}");
            return 1;
        }

        var offered = repos
            .Where(r => r.IsAdmin && !r.IsArchived && (settings.All || r.HasDevcontainer))
            .ToList();
        var registrations = await _configService.ListRegistrationsAsync();

        ReportHidden(repos, settings.All);

        if (offered.Count == 0)
        {
            DisplayWarning("No repository can be served by this runner yet.");
            PrintAppInstallHint();
            return machineReady ? 0 : 1;
        }

        // ── 4. Selection ─────────────────────────────────────────────────────
        var currentlyOn = registrations
            .Where(r => r.Enabled)
            .Select(r => $"{r.Owner}/{r.Repository}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> selected;
        if (settings.Enable.Length > 0 || settings.Disable.Length > 0)
        {
            var offeredNames = offered.Select(o => o.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = settings.Enable.Where(e => !offeredNames.Contains(e)).ToList();
            foreach (var u in unknown)
                DisplayError($"{u} cannot be switched on: {WhyNotOffered(u, repos, settings.All)}");
            if (unknown.Count > 0) return 1;

            var set = new HashSet<string>(currentlyOn, StringComparer.OrdinalIgnoreCase);
            set.UnionWith(settings.Enable);
            set.ExceptWith(settings.Disable);
            selected = set;
        }
        else if (!Console.Profile.Capabilities.Interactive)
        {
            PrintOfferedTable(offered, currentlyOn);
            DisplayInfo("Not an interactive terminal — use --enable/--disable owner/repo to change the selection.");
            return machineReady ? 0 : 1;
        }
        else
        {
            var prompt = new MultiSelectionPrompt<RunnerRepoCandidate>()
                .Title("Which repositories should this machine run jobs for?")
                .NotRequired()
                .PageSize(15)
                .MoreChoicesText("[grey](scroll for more)[/]")
                .InstructionsText("[grey](space toggles, enter saves)[/]")
                .UseConverter(r => r.FullName.EscapeMarkup()
                    + (r.IsPrivate ? " [grey]private[/]" : "")
                    + (r.HasDevcontainer ? "" : " [yellow]no devcontainer[/]"))
                .AddChoices(offered);
            foreach (var r in offered.Where(o => currentlyOn.Contains(o.FullName)))
                prompt.Select(r);
            selected = Console.Prompt(prompt).Select(r => r.FullName);
        }

        // ── 5. Apply ─────────────────────────────────────────────────────────
        var plan = RunnerInitPlan.Compute(offered, registrations, selected);
        await ApplyAsync(plan, settings.Labels);
        PrintResult(plan);

        // ── 6. Claims ────────────────────────────────────────────────────────
        var enabled = (await _configService.ListRegistrationsAsync()).Where(r => r.Enabled).ToList();
        if (enabled.Count > 0)
        {
            Console.WriteLine();
            await CheckClaimsAsync(enabled);
        }

        // ── 7. Next ──────────────────────────────────────────────────────────
        Console.WriteLine();
        var enabledCount = enabled.Count;
        if (!machineReady)
        {
            DisplayWarning("The machine is not ready yet — fix the items marked ✗ above, then run 'pks github runner init' again.");
            return 1;
        }
        if (enabledCount == 0)
        {
            DisplayInfo("No repositories are switched on. Run 'pks github runner init' again to pick some.");
            return 0;
        }
        DisplaySuccess($"Ready. {enabledCount} repositor{(enabledCount == 1 ? "y" : "ies")} switched on.");
        Console.MarkupLine("  Start taking jobs:  [cyan]pks github runner start[/]  [dim](a daemon already running picks the change up by itself)[/]");
        Console.MarkupLine("  Workflows pick this machine with:  [cyan]runs-on: [[self-hosted, devcontainer-runner]][/]");
        return 0;
    }

    /// <summary>
    /// Proves, per switched-on repository, that this machine's GitHub token can hold job claims,
    /// so several runner machines can serve the same repository without two of them building a
    /// container for the same job. See <see cref="JobClaimCoordinator"/>.
    /// </summary>
    private async Task CheckClaimsAsync(List<RunnerRegistration> registrations)
    {
        Console.MarkupLine("[bold]Job claims[/] [dim](lets several machines serve the same repositories)[/]");
        var actions = new GitHubActionsService(_apiClient, _authService);
        var claims = new JobClaimCoordinator(actions, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        foreach (var reg in registrations)
        {
            var name = $"{reg.Owner}/{reg.Repository}".EscapeMarkup();
            try
            {
                var problem = await claims.ProbeAsync(reg, Environment.MachineName);
                if (problem == null) DisplaySuccess($"{name}: claims OK");
                else DisplayError($"{name}: {problem.EscapeMarkup()}");
            }
            catch (Exception ex)
            {
                DisplayWarning($"{name}: not checked — {ex.Message.EscapeMarkup()}");
            }
        }
    }

    // ── Windows: WSL2 ────────────────────────────────────────────────────────

    private async Task<int> WindowsAsync(Settings settings)
    {
        Console.MarkupLine("[bold]Machine[/] [dim](Windows — the runner lives in WSL2, Ubuntu)[/]");
        var setup = new WslSetup(new WslShell());
        var state = await Console.Status().Spinner(Spinner.Known.Dots).StartAsync("Inspecting WSL…", _ => setup.InspectAsync());
        var interactive = Console.Profile.Capabilities.Interactive && !System.Console.IsInputRedirected;

        if (!state.Ready)
        {
            ContainerEngine engine;
            if (settings.Engine is { } chosen)
            {
                engine = chosen.ToLowerInvariant() switch
                {
                    "engine" or "docker" => ContainerEngine.Engine,
                    "podman" => ContainerEngine.Podman,
                    "desktop" or "docker-desktop" => ContainerEngine.DockerDesktop,
                    _ => (ContainerEngine)(-1),
                };
                if (!Enum.IsDefined(engine))
                {
                    DisplayError($"--engine must be engine, podman or desktop (not '{chosen}').");
                    return 1;
                }
            }
            else if (state.Docker || !interactive)
                engine = ContainerEngine.Engine;
            else
                engine = Console.Prompt(new SelectionPrompt<ContainerEngine>()
                    .Title("Which container engine should the runner use?")
                    .UseConverter(e => e switch
                    {
                        ContainerEngine.Engine => "Docker Engine in WSL2 [green](recommended — free, no Docker Desktop)[/]",
                        ContainerEngine.Podman => "Podman in WSL2 [yellow](experimental — through its docker-compatible CLI)[/]",
                        _ => "Docker Desktop [dim](its WSL integration; needs a licence in larger companies)[/]",
                    })
                    .AddChoices(ContainerEngine.Engine, ContainerEngine.Podman, ContainerEngine.DockerDesktop));

            var plan = setup.Plan(state, engine);
            if (plan.Steps.Count == 0)
            {
                // Everything init knows how to install is there, yet the probe says not ready.
                DisplayError(NotReady(state, engine));
                return 1;
            }
            var table = new Table().Border(TableBorder.Rounded).AddColumn("#").AddColumn("Step").AddColumn("Current").AddColumn("Change");
            for (var i = 0; i < plan.Steps.Count; i++)
                table.AddRow((i + 1).ToString(), plan.Steps[i].Step.EscapeMarkup(), plan.Steps[i].Current.EscapeMarkup(), plan.Steps[i].Change.EscapeMarkup());
            Console.Write(table);

            if (!settings.Yes && !interactive)
            {
                DisplayInfo("No changes applied. Run in a terminal, or pass --yes.");
                return 1;
            }
            if (!settings.Yes && !Console.Confirm("Go through the steps? Each one asks before it runs, and saying no stops there.", defaultValue: true))
                return 0;
            try
            {
                var total = plan.Steps.Count;
                var finished = await plan.ApplyAsync(
                    (index, step) =>
                    {
                        Console.MarkupLine($"[bold][[{index + 1}/{total}]][/] {step.Step.EscapeMarkup()}: {step.Change.EscapeMarkup()}");
                        return settings.Yes || Console.Confirm("      Run this step?", defaultValue: true);
                    },
                    (step, took) => Console.MarkupLine($"      [green]✓[/] {step.Step.EscapeMarkup()} [grey]({took.TotalSeconds:0.0}s)[/]"));
                if (!finished)
                {
                    DisplayWarning("Stopped. Steps already run stay in place; run 'pks github runner init' again to continue.");
                    return 0;
                }
            }
            catch (WslSetupPausedException paused)
            {
                DisplayWarning(paused.Message);
                return 0;
            }
            catch (InvalidOperationException failed)
            {
                DisplayError(failed.Message);
                return 1;
            }

            // The daemon may still be starting after the distro restarted.
            state = await Console.Status().Spinner(Spinner.Known.Dots).StartAsync($"Checking {setup.Distro}…", async _ =>
            {
                var current = await setup.InspectAsync();
                for (var attempt = 0; attempt < 5 && !current.Ready; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    current = await setup.InspectAsync();
                }
                return current;
            });
            if (!state.Ready)
            {
                DisplayError(NotReady(state, engine));
                return 1;
            }
        }

        DisplaySuccess($"{setup.Distro} in WSL has a container engine, the devcontainer CLI and pks — continuing there.");
        Console.WriteLine();
        var exit = await setup.HandOffAsync(Environment.GetCommandLineArgs().Skip(1));
        Console.MarkupLine($"[dim]On Windows, 'pks github runner start' (and the other runner commands) run inside {setup.Distro.EscapeMarkup()} for you.[/]");
        return exit;
    }

    private static string NotReady(WslState state, ContainerEngine engine)
    {
        var missing = new List<string>();
        if (!state.Docker)
            missing.Add(engine switch
            {
                ContainerEngine.Podman => "'docker info' fails — is podman-docker installed (sudo apt-get install podman-docker)?",
                ContainerEngine.DockerDesktop => "Docker Desktop does not answer in the distro — start it and turn on its WSL integration",
                _ => state.Dockerd
                    ? "Docker Engine is installed but 'docker info' fails — try 'sudo systemctl start docker' inside the distro, and check you are in the docker group"
                    : "no Docker Engine",
            });
        if (!state.Devcontainer) missing.Add("no devcontainer CLI");
        if (!state.Pks) missing.Add("no pks");
        return $"{state.DistroName} is not ready yet: {string.Join("; ", missing)}. Fix it, then run 'pks github runner init' again.";
    }

    // ── Machine checks ───────────────────────────────────────────────────────

    private async Task<bool> CheckMachineAsync(Settings settings)
    {
        Console.MarkupLine("[bold]Machine[/]");

        if (OperatingSystem.IsWindows())
        {
            DisplayWarning("Native Windows is not a supported runner host: jobs reach the host's git credentials");
            DisplayWarning("through a Unix socket mounted into a Linux container. Run pks inside WSL2 (Ubuntu) instead.");
        }

        var (dockerOk, cliOk, _) = await _containerService.CheckPrerequisitesAsync();

        if (dockerOk) DisplaySuccess("Docker is running");
        else await ExplainDockerAsync();

        if (cliOk) DisplaySuccess("devcontainer CLI is installed");
        else cliOk = await OfferDevcontainerCliAsync(settings.Yes);

        return dockerOk && cliOk;
    }

    private async Task ExplainDockerAsync()
    {
        string stderr = "";
        var found = true;
        try { stderr = (await _processRunner.RunAsync("docker", "version")).StandardError; }
        catch { found = false; }

        if (!found)
        {
            DisplayError("Docker is not installed");
            if (OperatingSystem.IsMacOS())
                Console.MarkupLine("    Install Docker Desktop or OrbStack, start it, and run init again.");
            else
                Console.MarkupLine("    [cyan]curl -fsSL https://get.docker.com | sh[/]  then  [cyan]sudo usermod -aG docker $USER[/]  and open a new shell.");
        }
        else if (stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
        {
            DisplayError("Docker is installed but your user may not use it");
            Console.MarkupLine("    [cyan]sudo usermod -aG docker $USER[/]  then log out and in again (in WSL: [cyan]wsl --shutdown[/] from Windows).");
        }
        else
        {
            DisplayError("Docker is installed but the daemon is not answering");
            Console.MarkupLine("    Start it: [cyan]sudo systemctl start docker[/] (or start Docker Desktop).");
        }
    }

    private async Task<bool> OfferDevcontainerCliAsync(bool yes)
    {
        DisplayError("devcontainer CLI is missing");

        string? nodeVersion = null;
        try
        {
            var node = await _processRunner.RunAsync("node", "--version");
            if (node.ExitCode == 0) nodeVersion = node.StandardOutput.Trim();
        }
        catch { /* not on PATH */ }

        var action = NodeRuntime.Plan(nodeVersion,
            isRoot: Environment.IsPrivilegedProcess,
            hasApt: OperatingSystem.IsLinux() && File.Exists("/usr/bin/apt-get"));

        if (action == NodeSetupAction.Instructions)
        {
            Console.MarkupLine(nodeVersion is null
                ? $"    Node.js is not installed. The devcontainer CLI needs Node.js {NodeRuntime.MinimumText} or newer."
                : $"    Node.js {nodeVersion.EscapeMarkup()} is too old: the devcontainer CLI needs {NodeRuntime.MinimumText} or newer.");
            Console.MarkupLine("    On Ubuntu/Debian, as root: [cyan]curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && apt-get install -y nodejs[/]");
            Console.MarkupLine("    Then: [cyan]npm install -g @devcontainers/cli[/]  and run init again.");
            return false;
        }

        var withNode = action == NodeSetupAction.InstallWithApt;
        var what = withNode
            ? (nodeVersion is null ? "Node.js 22 (NodeSource) and @devcontainers/cli" : $"Node.js 22 (NodeSource, replacing {nodeVersion}) and @devcontainers/cli")
            : "@devcontainers/cli with npm";
        var install = yes || (Console.Profile.Capabilities.Interactive
            && Console.Confirm($"    Install {what.EscapeMarkup()} now?", defaultValue: true));
        if (!install)
        {
            if (withNode)
                Console.MarkupLine("    Install Node.js 22: [cyan]curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && apt-get install -y nodejs[/]");
            Console.MarkupLine("    Install the CLI: [cyan]npm install -g @devcontainers/cli[/]  (or rerun init with [cyan]-y[/])");
            return false;
        }

        ProcessResult result;
        if (withNode)
        {
            // Through bash, base64-encoded: the script carries both quote kinds, and the argument
            // string of a .NET process is re-parsed before bash ever sees it.
            var script = "export DEBIAN_FRONTEND=noninteractive; " + NodeRuntime.AptInstallScript +
                         " && npm install -g @devcontainers/cli";
            var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script));
            result = await WithSpinnerAsync("Installing Node.js 22 and @devcontainers/cli...", () =>
                _processRunner.RunAsync("bash", $"-c \"echo {b64} | base64 -d | bash\""));
        }
        else
        {
            result = await WithSpinnerAsync("Installing @devcontainers/cli...", () =>
                _processRunner.RunAsync("npm", "install -g @devcontainers/cli"));
        }

        if (result.ExitCode == 0)
        {
            DisplaySuccess(withNode ? "Node.js 22 and the devcontainer CLI installed" : "devcontainer CLI installed");
            return true;
        }

        DisplayError(withNode ? "Installing Node.js or the devcontainer CLI failed" : "npm install failed");
        if (result.StandardError.Contains("EACCES", StringComparison.Ordinal))
            Console.MarkupLine("    npm's global folder is not writable. Use a Node version manager (nvm, fnm) or [cyan]npm config set prefix ~/.local[/].");
        else
            Console.MarkupLine($"    [dim]{Truncate(result.StandardError).EscapeMarkup()}[/]");
        return false;
    }

    // ── Applying ─────────────────────────────────────────────────────────────

    private async Task ApplyAsync(RunnerInitPlan plan, string? labels)
    {
        if (!plan.HasChanges) return;

        foreach (var add in plan.ToAdd)
            await _configService.AddRegistrationAsync(add.Owner, add.Name, labels ?? "devcontainer-runner");

        if (plan.ToEnable.Count == 0 && plan.ToDisable.Count == 0) return;

        var config = await _configService.LoadAsync();
        var on = plan.ToEnable.Select(r => r.Id).ToHashSet();
        var off = plan.ToDisable.Select(r => r.Id).ToHashSet();
        foreach (var reg in config.Registrations)
        {
            if (on.Contains(reg.Id)) reg.Enabled = true;
            else if (off.Contains(reg.Id)) reg.Enabled = false;
        }
        await _configService.SaveAsync(config);
    }

    // ── Output ───────────────────────────────────────────────────────────────

    private void ReportHidden(List<RunnerRepoCandidate> repos, bool all)
    {
        var notAdmin = repos.Count(r => !r.IsAdmin && !r.IsArchived);
        var noDevcontainer = repos.Count(r => r.IsAdmin && !r.IsArchived && !r.HasDevcontainer);
        DisplayInfo($"Found {repos.Count} repositories.");
        if (notAdmin > 0)
            Console.MarkupLine($"  [dim]{notAdmin} hidden: you are not admin (GitHub issues runner tokens to admins only)[/]");
        if (noDevcontainer > 0 && !all)
            Console.MarkupLine($"  [dim]{noDevcontainer} hidden: no devcontainer definition (show them with --all)[/]");
        Console.WriteLine();
    }

    private void PrintOfferedTable(List<RunnerRepoCandidate> offered, HashSet<string> on)
    {
        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Repository").AddColumn("Devcontainer").AddColumn("Runner");
        foreach (var r in offered)
            table.AddRow(r.FullName.EscapeMarkup(),
                r.HasDevcontainer ? "[green]yes[/]" : "[yellow]no[/]",
                on.Contains(r.FullName) ? "[green]on[/]" : "[dim]off[/]");
        Console.Write(table);
    }

    private void PrintResult(RunnerInitPlan plan)
    {
        if (!plan.HasChanges)
        {
            DisplayInfo("No changes.");
            return;
        }
        foreach (var a in plan.ToAdd) Console.MarkupLine($"  [green]+[/] {a.FullName.EscapeMarkup()} [dim]added[/]");
        foreach (var e in plan.ToEnable) Console.MarkupLine($"  [green]+[/] {e.Owner.EscapeMarkup()}/{e.Repository.EscapeMarkup()} [dim]switched on[/]");
        foreach (var d in plan.ToDisable) Console.MarkupLine($"  [red]-[/] {d.Owner.EscapeMarkup()}/{d.Repository.EscapeMarkup()} [dim]switched off (settings kept)[/]");
    }

    private void PrintAppInstallHint()
    {
        Console.MarkupLine("  The runner only sees repositories the Agentics Live GitHub App is installed on.");
        Console.MarkupLine("  Install or extend it: [link]https://github.com/apps/agentics-live/installations/select_target[/]");
    }

    private static string WhyNotOffered(string fullName, List<RunnerRepoCandidate> repos, bool all)
    {
        var r = repos.FirstOrDefault(x => string.Equals(x.FullName, fullName, StringComparison.OrdinalIgnoreCase));
        if (r is null) return "not visible — install the Agentics Live GitHub App on it";
        if (r.IsArchived) return "archived";
        if (!r.IsAdmin) return "you are not admin on it";
        if (!r.HasDevcontainer && !all) return "no devcontainer definition (add --all to allow it anyway)";
        return "not offered";
    }

    private static string Truncate(string s) => s.Length <= 400 ? s : s[..400] + "…";
}
