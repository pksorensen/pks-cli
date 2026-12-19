using System.ComponentModel;
using PKS.Infrastructure.Services;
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
        [Description("Install the devcontainer CLI with npm without asking, if it is missing")]
        public bool Yes { get; set; }

        [CommandOption("--skip-checks")]
        [Description("Skip the Docker and devcontainer CLI checks")]
        public bool SkipChecks { get; set; }
    }

    public override int Execute(CommandContext context, Settings settings)
        => ExecuteAsync(settings).GetAwaiter().GetResult();

    public async Task<int> ExecuteAsync(Settings settings)
    {
        DisplayBanner("Init");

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

        // ── 6. Next ──────────────────────────────────────────────────────────
        Console.WriteLine();
        var enabledCount = (await _configService.ListRegistrationsAsync()).Count(r => r.Enabled);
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
        Console.MarkupLine("  Start taking jobs:  [cyan]pks github runner start[/]");
        Console.MarkupLine("  Workflows pick this machine with:  [cyan]runs-on: [[self-hosted, devcontainer-runner]][/]");
        return 0;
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

        var npmFound = true;
        try { npmFound = (await _processRunner.RunAsync("npm", "--version")).ExitCode == 0; }
        catch { npmFound = false; }

        if (!npmFound)
        {
            Console.MarkupLine("    Install Node.js 20+ first, then: [cyan]npm install -g @devcontainers/cli[/]");
            return false;
        }

        var install = yes || (Console.Profile.Capabilities.Interactive
            && Console.Confirm("    Install it now with [cyan]npm install -g @devcontainers/cli[/]?", defaultValue: true));
        if (!install)
        {
            Console.MarkupLine("    Install it with: [cyan]npm install -g @devcontainers/cli[/]");
            return false;
        }

        var result = await WithSpinnerAsync("Installing @devcontainers/cli...", () =>
            _processRunner.RunAsync("npm", "install -g @devcontainers/cli"));
        if (result.ExitCode == 0)
        {
            DisplaySuccess("devcontainer CLI installed");
            return true;
        }

        DisplayError("npm install failed");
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
