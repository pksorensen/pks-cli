using System.ComponentModel;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Agentics.Runner;

/// <summary>Shows or changes how a runner's threads reach GitHub. See <see cref="ThreadGitHubAccess"/>.</summary>
[Description("Show or change how a runner's threads reach GitHub")]
public class AgenticsRunnerGitHubAccessCommand(IAgenticsRunnerConfigurationService configService, IAnsiConsole console, GitHub.GitHubAppGuide? guide = null)
    : AsyncCommand<AgenticsRunnerGitHubAccessCommand.Settings>
{
    public class Settings : AgenticsRunnerSettings
    {
        [CommandArgument(0, "[OWNER_PROJECT]")]
        [Description("owner/project (all of this machine's runners if omitted)")]
        public string? OwnerProject { get; set; }

        [CommandOption("--use <CHOICE>")]
        [Description("shared: the GitHub login the runner's jobs use. own-app: only a GitHub App of your own, one repository at a time")]
        public string? Use { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var choice = settings.Use is null ? null : ThreadGitHubAccess.Parse(settings.Use);
        if (settings.Use is not null && choice is null)
            return Fail($"'{settings.Use}' is not a choice. Use {ThreadGitHubAccess.Shared} or {ThreadGitHubAccess.OwnApp}.");
        if (choice is not null && settings.OwnerProject is null)
            return Fail("Name the project to change: pks agentics runner github-access owner/project --use " + choice);

        var registrations = (await configService.ListRegistrationsAsync())
            .Where(r => settings.OwnerProject is null || $"{r.Owner}/{r.Project}".Equals(settings.OwnerProject, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Owner).ThenBy(r => r.Project).ToList();
        if (registrations.Count == 0)
            return Fail(settings.OwnerProject is null
                ? "No runners registered on this machine."
                : $"No runner for {settings.OwnerProject} on this machine. Register it first: pks agentics runner register {settings.OwnerProject}");

        if (choice is not null)
        {
            var registration = registrations[0];
            await configService.SetThreadGitHubAccessAsync(registration.Owner, registration.Project, choice);
            registration.ThreadGitHubAccess = choice;
        }

        foreach (var registration in registrations) Show(registration);

        if (choice == ThreadGitHubAccess.OwnApp && guide is not null) await guide.OfferAsync(registrations[0]);

        if (choice is not null)
            console.MarkupLine($"[dim]A runner that is already running follows it after a restart: pks agentics runner start --project {settings.OwnerProject.EscapeMarkup()} --restart[/]");
        return 0;
    }

    private void Show(AgenticsRunnerRegistration registration)
    {
        var ownApp = ThreadGitHubAccess.IsOwnApp(registration);
        console.MarkupLine($"[cyan]{registration.Owner.EscapeMarkup()}/{registration.Project.EscapeMarkup()}[/]  {(ownApp ? ThreadGitHubAccess.OwnApp : ThreadGitHubAccess.Shared)}");
        console.MarkupLine($"  {ThreadGitHubAccess.Explain(ownApp).EscapeMarkup()}");
    }

    private int Fail(string message)
    {
        console.MarkupLine($"[red]{message.EscapeMarkup()}[/]");
        return 1;
    }
}
