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

    protected async Task<int> ReviewAsync(MachinePlan plan, bool yes, bool dryRun)
    {
        if (plan.Steps.Count == 0)
        {
            Output.WriteLine("Intet at gøre.");
            return 0;
        }
        var table = new Table().Border(TableBorder.Rounded).AddColumn("Step").AddColumn("Current").AddColumn("Change");
        foreach (var step in plan.Steps)
            table.AddRow(step.Step.EscapeMarkup(), step.Current.EscapeMarkup(), step.Change.EscapeMarkup());
        Output.Write(table);
        if (!host.Layout.Windows) Output.WriteLine("Linux firewall unchanged. Restrict TCP 22 to Tailscale yourself.");
        if (dryRun || !yes && (!Output.Profile.Capabilities.Interactive || Console.IsInputRedirected || Console.IsOutputRedirected ||
            !Output.Confirm("Apply these changes?", defaultValue: false)))
        {
            Output.WriteLine("No changes applied.");
            return 0;
        }
        await plan.ApplyAsync();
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
        [Description("Dedicated working folder (Linux /srv/pks, Windows C:\\pks)")]
        public string? Folder { get; set; }

        [CommandOption("--profiles <PROFILES>")]
        [Description("Comma-separated profiles: files (default), command, shell")]
        public string Profiles { get; set; } = "files";

        [CommandOption("--dry-run")]
        [Description("Only show the plan, even with --yes")]
        public bool DryRun { get; set; }
    }

    protected override async Task<int> RunAsync(CommandContext context, Settings settings) =>
        await ReviewAsync(await Enrollment.EnrollAsync(settings.Name, settings.Label, settings.Folder, settings.Profiles), settings.Yes, settings.DryRun);
}

internal sealed class MachineUnenrollCommand(MachineSigner signer, IMachineHost host, IAnsiConsole console)
    : MachineChangeCommand<MachineUnenrollCommand.Settings>(signer, host, console)
{
    public sealed class Settings : MachineChangeSettings
    {
        [CommandOption("--keep-user")]
        [Description("Keep the pks account and its working folder")]
        public bool KeepUser { get; set; }

        [CommandOption("--keep-tailscale")]
        [Description("Leave this machine signed into Tailscale")]
        public bool KeepTailscale { get; set; }
    }

    protected override async Task<int> RunAsync(CommandContext context, Settings settings) =>
        await ReviewAsync(await Enrollment.UnenrollAsync(settings.KeepTailscale, settings.KeepUser), settings.Yes, false);
}
