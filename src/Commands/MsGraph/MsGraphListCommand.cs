using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using PKS.Infrastructure;
using PKS.Infrastructure.Services;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.MsGraph;

[Description("List the Microsoft Graph sign-ins (profiles) pks holds")]
public class MsGraphListCommand : AsyncCommand<MsGraphSettings>
{
    private static readonly Regex ProfileConfigKey = new(@"^msgraph\.(?<p>[a-z0-9][a-z0-9-]{0,39})\.auth\.config$", RegexOptions.Compiled);

    private readonly IConfigurationService _configuration;
    private readonly IMsGraphAuthenticationService _auth;
    private readonly IAnsiConsole _console;

    public MsGraphListCommand(IConfigurationService configuration, IMsGraphAuthenticationService auth, IAnsiConsole console)
    {
        _configuration = configuration;
        _auth = auth;
        _console = console;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, MsGraphSettings settings)
    {
        var all = await _configuration.GetAllAsync();
        var profiles = new List<string?>();
        if (all.ContainsKey(MsGraphProfile.ConfigKey(null))) profiles.Add(null);
        profiles.AddRange(all.Keys
            .Select(k => ProfileConfigKey.Match(k))
            .Where(m => m.Success && m.Groups["p"].Value != "auth")
            .Select(m => (string?)m.Groups["p"].Value)
            .OrderBy(p => p));

        if (profiles.Count == 0)
        {
            _console.MarkupLine("[yellow]No Microsoft Graph sign-in yet.[/] Run [bold]pks ms-graph register --profile <name>[/].");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("Profile");
        table.AddColumn("Client ID");
        table.AddColumn("Tenant");
        table.AddColumn("Token");
        table.AddColumn("Secret");

        foreach (var profile in profiles)
        {
            var (clientId, tenantId) = ReadConfig(all.GetValueOrDefault(MsGraphProfile.ConfigKey(profile)));
            var token = await _configuration.HasSecretAsync(MsGraphProfile.TokenKey(profile)) ? "[green]stored[/]" : "[red]none[/]";
            var secret = await _configuration.HasSecretAsync(MsGraphProfile.ClientSecretKey(profile)) ? "stored" : "[dim]-[/]";
            table.AddRow(
                Markup.Escape(MsGraphProfile.Describe(profile)),
                Markup.Escape(clientId ?? "?"),
                Markup.Escape(tenantId ?? "common"),
                token,
                secret);
        }
        _console.Write(table);
        _console.MarkupLine("[dim]Use one with [bold]--profile <name>[/] on 'pks email export' / 'pks email draft', or set PKS_MSGRAPH_PROFILE.[/]");
        return 0;
    }

    private static (string? clientId, string? tenantId) ReadConfig(string? json)
    {
        if (string.IsNullOrEmpty(json)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            return (
                r.TryGetProperty("client_id", out var c) ? c.GetString() : null,
                r.TryGetProperty("tenant_id", out var t) ? t.GetString() : null);
        }
        catch
        {
            return (null, null);
        }
    }
}
