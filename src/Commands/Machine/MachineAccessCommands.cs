using System.ComponentModel;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Machine;
using PKS.Infrastructure.Services.Runner;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Machine;

internal sealed class MachineListCommand(MachineSigner signer, IProcessRunner runner, IAnsiConsole console)
    : MachineCommand<MachineSettings>(signer, console)
{
    protected override async Task<int> RunAsync(CommandContext context, MachineSettings settings)
    {
        var machines = await Signer.ListAsync();
        var status = await TailscaleService.ReadStatusAsync(runner);
        var table = new Table().Border(TableBorder.Rounded).AddColumn("Name").AddColumn("Label").AddColumn("Profiles")
            .AddColumn("Online").AddColumn("Tailnet host").AddColumn("Source");
        void Row(MachineRegistration? machine, TailnetDevice? device) => table.AddRow(
            (machine?.Name ?? device!.Name).EscapeMarkup(), machine?.Label.EscapeMarkup() ?? "—",
            machine == null ? "—" : string.Join(',', machine.Profiles).EscapeMarkup(),
            device == null ? "—" : device.Online ? "yes" : "no", device?.Host.EscapeMarkup() ?? "—",
            device == null ? "[yellow]signer only[/]" : machine == null ? "[yellow]tailnet only[/]" : "both");
        foreach (var machine in machines.OrderBy(item => item.Name))
            foreach (var device in status.Devices.Where(item => item.Is(machine.Name)).DefaultIfEmpty()) Row(machine, device);
        foreach (var device in status.Devices.Where(item => !machines.Any(machine => item.Is(machine.Name)))) Row(null, device);
        Output.Write(table);
        return 0;
    }
}

internal class MachineAccessSettings : MachineSettings
{
    [CommandOption("--reason <TEXT>")]
    [Description("Reason for access shown on the phone")]
    public string Reason { get; set; } = "";

    [CommandOption("--timeout <SECONDS>")]
    [Description("Approval timeout, in seconds (default: 120)")]
    public int Timeout { get; set; } = 120;
}

internal abstract class MachineAccessCommand<T>(MachineSigner signer, IProcessRunner runner, IActionGuard guard, IAnsiConsole console)
    : MachineCommand<T>(signer, console) where T : MachineAccessSettings
{
    protected async Task<int> AccessAsync(MachineConnection connection, T settings)
    {
        using var cancel = new CancellationTokenSource();
        void Interrupt(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            cancel.Cancel();
        }
        Console.CancelKeyPress += Interrupt;
        try
        {
            var status = await TailscaleService.ReadStatusAsync(runner, cancel.Token);
            var machine = status.Identify(connection.Machine, await Signer.ListAsync());
            var host = status.Resolve(machine);
            await guard.RequireAsync(new ActionRequest(ActionIds.SshConnect, $"{connection.Profile} access to {PKS.Infrastructure.Services.Machine.MachineLayout.Account}@{host}"), cancel.Token);
            var client = new MachineCertificateClient(Signer, Output);
            return await client.RunAsync(machine, connection.Profile, settings.Reason, TimeSpan.FromSeconds(settings.Timeout),
                (key, ct) => ProcessRunner.RunInteractiveAsync(connection.Build(host, key), ct), cancel.Token);
        }
        finally { Console.CancelKeyPress -= Interrupt; }
    }
}

internal sealed class MachineConnectCommand(MachineSigner signer, IProcessRunner runner, IActionGuard guard, IAnsiConsole console)
    : MachineAccessCommand<MachineConnectCommand.Settings>(signer, runner, guard, console)
{
    public sealed class Settings : MachineAccessSettings
    {
        [CommandArgument(0, "<MACHINE>")]
        public string Machine { get; set; } = "";

        [CommandOption("--profile <PROFILE>")]
        [Description("files (default), command or shell")]
        public string Profile { get; set; } = "files";
    }

    protected override Task<int> RunAsync(CommandContext context, Settings settings) =>
        AccessAsync(MachineConnection.Connect(settings.Machine, settings.Profile, context.Remaining.Raw), settings);
}

internal sealed class MachineCopyCommand(MachineSigner signer, IProcessRunner runner, IActionGuard guard, IAnsiConsole console)
    : MachineAccessCommand<MachineCopyCommand.Settings>(signer, runner, guard, console)
{
    public sealed class Settings : MachineAccessSettings
    {
        [CommandArgument(0, "<SRC>")]
        public string Source { get; set; } = "";

        [CommandArgument(1, "<DST>")]
        public string Destination { get; set; } = "";
    }

    protected override Task<int> RunAsync(CommandContext context, Settings settings) =>
        AccessAsync(MachineConnection.Copy(settings.Source, settings.Destination), settings);
}
