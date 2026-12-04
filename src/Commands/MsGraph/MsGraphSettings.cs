using System.ComponentModel;
using Spectre.Console.Cli;

namespace PKS.Commands.MsGraph;

public class MsGraphSettings : CommandSettings
{
    [CommandOption("-v|--verbose")]
    [Description("Show detailed output")]
    public bool Verbose { get; set; }

    [CommandOption("-p|--profile <NAME>")]
    [Description("Which Microsoft Graph sign-in to use (see 'pks ms-graph list'). Default: PKS_MSGRAPH_PROFILE, else the default sign-in")]
    public string? Profile { get; set; }
}
