using System.ComponentModel;
using PKS.Infrastructure.Services.Machine;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Machine;

internal class MachineSettings : CommandSettings
{
    [CommandOption("--signer <URL>")]
    [Description("Signer URL (PKS_SIGNER_URL or https://signer.agentics.dk)")]
    public string? Signer { get; set; }

    [CommandOption("--owner <NAME>")]
    [Description("Signer owner (default: preferred_username from your login)")]
    public string? Owner { get; set; }
}

internal abstract class MachineCommand<T>(MachineSigner signer, IAnsiConsole console) : AsyncCommand<T> where T : MachineSettings
{
    protected MachineSigner Signer { get; } = signer;
    protected IAnsiConsole Output { get; } = console;

    public sealed override async Task<int> ExecuteAsync(CommandContext context, T settings)
    {
        try
        {
            if (context.Remaining.Parsed is { Count: > 0 } && context.Remaining.Raw.Count == 0)
                throw new ArgumentException("Unknown option: " + string.Join(", ", context.Remaining.Parsed.Select(option => option.Key)));
            Output.MarkupLine("[grey]Signing in to the signer…[/]");
            await Signer.LoginAsync(settings.Signer, settings.Owner);
            return await RunAsync(context, settings);
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex)
        {
            Output.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
            return 1;
        }
    }

    protected abstract Task<int> RunAsync(CommandContext context, T settings);
}

internal class MachineChangeSettings : MachineSettings
{
    [CommandOption("-y|--yes")]
    [Description("Apply the plan without prompting")]
    public bool Yes { get; set; }
}

internal abstract class MachineChangeCommand<T>(MachineSigner signer, IMachineHost host, IAnsiConsole console)
    : MachineCommand<T>(signer, console) where T : MachineChangeSettings
{
    protected MachineEnrollment Enrollment { get; } = new(host, signer);
    protected MachineLayout Layout => host.Layout;

    protected bool Live => Output.Profile.Capabilities.Interactive && !Console.IsOutputRedirected;

    // Runs the planning phase under a spinner that names the probe in flight;
    // without a live console each probe is printed as its own line instead.
    protected async Task<MachinePlan> PlanAsync(Func<Task<MachinePlan>> plan)
    {
        if (!Live)
        {
            Enrollment.Progress = text => Output.MarkupLine($"[grey]{text.EscapeMarkup()}…[/]");
            return await plan();
        }
        return await Output.Status().Spinner(Spinner.Known.Dots).StartAsync("Inspecting this machine…", async context =>
        {
            Enrollment.Progress = text => context.Status(text.EscapeMarkup() + "…");
            return await plan();
        });
    }

    // Interactive unless told otherwise: --yes or --dry-run, or no console to ask on.
    protected bool Guided(bool yes, bool dryRun) =>
        !yes && !dryRun && Live && !Console.IsInputRedirected;

    protected async Task<int> ReviewAsync(MachinePlan plan, bool yes, bool dryRun)
    {
        if (plan.Steps.Count == 0)
        {
            Output.WriteLine("Nothing to do.");
            return 0;
        }
        var table = new Table().Border(TableBorder.Rounded).AddColumn("#").AddColumn("Step").AddColumn("Current").AddColumn("Change");
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            table.AddRow((i + 1).ToString(), step.Step.EscapeMarkup(), step.Current.EscapeMarkup(), step.Change.EscapeMarkup());
        }
        Output.Write(table);
        if (!host.Layout.Windows) Output.WriteLine("Linux firewall unchanged. Restrict TCP 22 to Tailscale yourself.");
        var guided = Guided(yes, dryRun);
        if (dryRun || !yes && !guided)
        {
            Output.WriteLine(dryRun ? "Dry run: No changes applied." : "No changes applied. Run in a terminal, or pass --yes.");
            return 0;
        }
        if (guided && !Output.Confirm("Go through the steps? Each one asks before it runs, and saying no stops there.", defaultValue: true))
        {
            Output.WriteLine("No changes applied.");
            return 0;
        }

        var total = plan.Steps.Count;
        // Plain lines, not a live spinner: steps such as `tailscale up` print a
        // login URL the user must see, and a live display would paint over it.
        var finished = await plan.ApplyAsync(
            (index, step) =>
            {
                Output.MarkupLine($"[bold][[{index + 1}/{total}]][/] {step.Step.EscapeMarkup()}: {step.Change.EscapeMarkup()}");
                return !guided || Output.Confirm("      Run this step?", defaultValue: true);
            },
            (step, took) => Output.MarkupLine($"      [green]✓[/] {step.Step.EscapeMarkup()} [grey]({took.TotalSeconds:0.0}s)[/]"));
        if (!finished)
        {
            Output.MarkupLine("[yellow]Stopped. Steps already run stay in place; run the command again to continue from here.[/]");
            return 0;
        }
        foreach (var warning in plan.Warnings) Output.MarkupLine($"[yellow]{warning.EscapeMarkup()}[/]");
        Output.MarkupLine("[green]Done.[/]");
        return 0;
    }
}

internal sealed class MachineEnrollCommand(MachineSigner signer, IMachineHost host, IAnsiConsole console)
    : MachineChangeCommand<MachineEnrollCommand.Settings>(signer, host, console)
{
    public sealed class Settings : MachineChangeSettings
    {
        [CommandOption("--name <MACHINE>")]
        [Description("Machine name (default: sanitized hostname)")]
        public string? Name { get; set; }

        [CommandOption("--label <TEXT>")]
        [Description("Label shown on the phone")]
        public string? Label { get; set; }

        [CommandOption("--folder <PATH>")]
        [Description("Dedicated working folder (Linux /srv/pks, Windows %USERPROFILE%\\.pks)")]
        public string? Folder { get; set; }

        [CommandOption("--profiles <PROFILES>")]
        [Description("Comma-separated profiles: files (default), command, shell")]
        public string Profiles { get; set; } = "files";

        [CommandOption("--dry-run")]
        [Description("Only show the plan, even with --yes")]
        public bool DryRun { get; set; }
    }

    protected override async Task<int> RunAsync(CommandContext context, Settings settings)
    {
        if (Guided(settings.Yes, settings.DryRun))
        {
            Output.MarkupLine("[bold]pks machine enroll[/] lets you reach this machine over Tailscale + SSH, and only after you approve each connection on your phone.");
            Output.MarkupLine($"Connections log in as a separate non-admin account, [bold]{MachineLayout.Account}[/], that can only see one folder.");
            Output.MarkupLine("Check the values below ([grey]Enter keeps the suggestion[/]). Nothing changes until you say yes to each step.");
            Output.WriteLine();
            var layout = Layout;
            // A rerun continues the enrollment begun earlier: name and folder are
            // fixed by what was already created, the rest defaults to last time.
            var previous = Enrollment.Previous();
            var registered = previous == null ? null : (await Signer.ListAsync()).SingleOrDefault(item => item.Name == previous.Name);
            if (previous != null)
            {
                Output.MarkupLine($"Continuing the enrollment of [bold]{previous.Name.EscapeMarkup()}[/] in [bold]{previous.Folder.EscapeMarkup()}[/].");
                Output.MarkupLine("[grey]To change the name or folder, run pks machine unenroll first.[/]");
                settings.Name ??= previous.Name;
                settings.Folder ??= previous.Folder;
            }
            settings.Name ??= Output.Prompt(new TextPrompt<string>("Machine name:")
                .DefaultValue(MachineRegistration.Sanitize(Environment.MachineName)));
            settings.Label ??= Output.Prompt(new TextPrompt<string>("Label shown on your phone:")
                .DefaultValue(previous?.Label ?? registered?.Label ?? settings.Name));
            settings.Folder ??= Output.Prompt(new TextPrompt<string>($"Folder {MachineLayout.Account} can see:")
                .DefaultValue(layout.DefaultFolder));
            if (!Environment.GetCommandLineArgs().Any(argument => argument == "--profiles" || argument.StartsWith("--profiles=")))
            {
                var last = previous?.Profiles ?? registered?.Profiles;
                settings.Profiles = Output.Prompt(new TextPrompt<string>("Access (files, command, shell — comma-separated):")
                    .DefaultValue(last is { Length: > 0 } ? string.Join(',', last) : settings.Profiles));
            }
            Output.WriteLine();
        }
        return await ReviewAsync(await PlanAsync(() => Enrollment.EnrollAsync(settings.Name, settings.Label, settings.Folder, settings.Profiles)), settings.Yes, settings.DryRun);
    }
}

internal sealed class MachineUnenrollCommand(MachineSigner signer, IMachineHost host, IAnsiConsole console)
    : MachineChangeCommand<MachineUnenrollCommand.Settings>(signer, host, console)
{
    public sealed class Settings : MachineChangeSettings
    {
        [CommandOption("--keep-user")]
        [Description("Keep the sa-agentics account and its working folder")]
        public bool KeepUser { get; set; }

        [CommandOption("--keep-tailscale")]
        [Description("Leave this machine signed into Tailscale")]
        public bool KeepTailscale { get; set; }
    }

    protected override async Task<int> RunAsync(CommandContext context, Settings settings) =>
        await ReviewAsync(await PlanAsync(() => Enrollment.UnenrollAsync(settings.KeepTailscale, settings.KeepUser)), settings.Yes, false);
}
