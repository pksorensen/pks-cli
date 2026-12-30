using System.ComponentModel;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.GitHub;

[Description("Show this machine's GitHub Apps, or set one up for a repository")]
public class GitHubAppCommand(MachineGitHubApps apps, GitHubAppGuide guide, IAnsiConsole console) : AsyncCommand<GitHubAppCommand.Settings>
{
    public class Settings : GitHubSettings
    {
        [CommandArgument(0, "[OWNER_REPO]")]
        [Description("The repository the App must reach, as owner/repo or its address (lists the Apps if omitted)")]
        public string? Repository { get; set; }

        [CommandOption("--replace")]
        [Description("Make a new App even though this machine has one for the account")]
        public bool Replace { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        if (settings.Repository is null)
        {
            var all = await apps.ListAsync();
            foreach (var app in all)
            {
                console.MarkupLine($"[cyan]{app.Account.EscapeMarkup()}[/]  {app.Slug.EscapeMarkup()}");
                console.MarkupLine($"  Repositories: {app.InstallUrl.EscapeMarkup()}");
                console.MarkupLine($"  Settings:     {app.SettingsUrl.EscapeMarkup()}");
            }
            if (all.Count == 0) console.MarkupLine("This machine has no GitHub App. Set one up: [cyan]pks github app owner/repo[/]");
            return 0;
        }

        if (MachineGitHubApps.ParseRepository(settings.Repository) is not { } repository)
        {
            console.MarkupLine($"[red]'{settings.Repository.EscapeMarkup()}' is not a repository on GitHub. Write it as owner/repo.[/]");
            return 1;
        }
        if (!guide.CanAsk)
        {
            console.MarkupLine("[red]This needs a terminal somebody can answer in.[/]");
            return 1;
        }
        if (!await guide.RunAsync(repository.Owner, repository.Repo, settings.Replace))
        {
            console.MarkupLine($"Go on with it any time: [cyan]pks github app {repository.Owner}/{repository.Repo}[/]");
            return 1;
        }
        console.MarkupLine($"[dim]Threads use it when their runner is set to it: pks agentics runner github-access owner/project --use {ThreadGitHubAccess.OwnApp}[/]");
        return 0;
    }
}
