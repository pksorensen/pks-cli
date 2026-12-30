using System.Text;
using PKS.Infrastructure.Services;
using PKS.Infrastructure.Services.Models;
using PKS.Infrastructure.Services.Oidc;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;

namespace PKS.Commands.GitHub;

/// <summary>Takes a person through making this machine's GitHub App and giving it a repository.</summary>
public sealed class GitHubAppGuide(IAnsiConsole console, MachineGitHubApps apps)
{
    internal static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(15);

    // Replaced in tests, which have no browser and nobody at the keyboard.
    internal Action<string> OpenBrowser { get; init; } = LoopbackAuthCodeLogin.TryOpenBrowser;
    internal Func<CancellationToken, Task<string?>>? ReadLine { get; init; }
    internal Action<GitHubAppCreation>? Started { get; init; }
    internal TimeSpan CheckEvery { get; init; } = TimeSpan.FromSeconds(3);

    public bool CanAsk => console.Profile.Capabilities.Interactive;

    /// <summary>
    /// Lets the runner's owner choose how threads reach GitHub, saves it, and starts the setup when it
    /// is their own App. Stopping halfway leaves the choice as it is: threads wait, the runner does not.
    /// </summary>
    public async Task ChooseAsync(
        IAgenticsRunnerConfigurationService config, AgenticsRunnerRegistration registration, string? gitUrl, CancellationToken ct = default)
    {
        if (!CanAsk || MachineGitHubApps.ParseRepository(gitUrl) is not { } repository) return;

        console.WriteLine();
        var choice = console.Prompt(new SelectionPrompt<string>()
            .Title($"[cyan]How may threads in {registration.Owner.EscapeMarkup()}/{registration.Project.EscapeMarkup()} reach GitHub?[/]")
            .UseConverter(c => (c == ThreadGitHubAccess.OwnApp
                ? "Your own GitHub App: set up in a few minutes, gives a thread an hour-long token for this repository only"
                : "This runner's GitHub login: nothing to set up, but a thread can use everything that login reaches").EscapeMarkup())
            .AddChoices(ThreadGitHubAccess.IsOwnApp(registration)
                ? [ThreadGitHubAccess.OwnApp, ThreadGitHubAccess.Shared]
                : [ThreadGitHubAccess.Shared, ThreadGitHubAccess.OwnApp]));
        await config.SetThreadGitHubAccessAsync(registration.Owner, registration.Project, choice);
        registration.ThreadGitHubAccess = choice;
        if (choice == ThreadGitHubAccess.OwnApp && !await RunAsync(repository.Owner, repository.Repo, replace: false, ct))
            Later(registration, repository.Owner, repository.Repo);
    }

    /// <summary>Sets the App up for a runner that already uses its own.</summary>
    public async Task OfferAsync(AgenticsRunnerRegistration registration, CancellationToken ct = default)
    {
        if (MachineGitHubApps.ParseRepository(registration.GitUrl) is not { } repository) return;
        try
        {
            if ((await apps.CheckAsync(repository.Owner, repository.Repo, ct)).Problem is null) return;
        }
        catch (HttpRequestException) { /* the guide says it better */ }
        if (!CanAsk || !console.Confirm("Set the GitHub App up now?") || !await RunAsync(repository.Owner, repository.Repo, replace: false, ct))
            Later(registration, repository.Owner, repository.Repo);
    }

    private void Later(AgenticsRunnerRegistration registration, string owner, string repo)
    {
        console.MarkupLine("[yellow]Threads in this project wait until the App is ready.[/] The runner's other jobs do not.");
        console.MarkupLine($"  Go on with it:        [cyan]pks github app {owner.EscapeMarkup()}/{repo.EscapeMarkup()}[/]");
        console.MarkupLine($"  Use the login instead: [cyan]pks agentics runner github-access {$"{registration.Owner}/{registration.Project}".EscapeMarkup()} --use {ThreadGitHubAccess.Shared}[/]");
    }

    /// <returns>Whether a token for the repository can be made now. Never throws for what went wrong at GitHub.</returns>
    public async Task<bool> RunAsync(string owner, string repo, bool replace, CancellationToken ct = default)
    {
        try
        {
            var before = await apps.FindAsync(owner);
            var app = before is not null && !replace ? before : await MakeAsync(owner, ct);
            if (app is null) return false;
            if (before is not null && app.Slug != before.Slug)
                console.MarkupLine($"The App [cyan]{before.Slug.EscapeMarkup()}[/] is not used any more. Delete it at {before.SettingsUrl.EscapeMarkup()}");
            return await InstallAsync(app, owner, repo, isNew: app != before, ct);
        }
        catch (InvalidOperationException ex)
        {
            console.MarkupLine($"[red]Not done: {ex.Message.EscapeMarkup()}[/]");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return false;
    }

    private async Task<MachineGitHubApp?> MakeAsync(string owner, CancellationToken ct)
    {
        var organization = await apps.IsOrganizationAsync(owner, ct)
            ?? console.Confirm($"Is {owner.EscapeMarkup()} an organisation on GitHub?", defaultValue: false);

        using var creation = new GitHubAppCreation(owner, organization);
        Started?.Invoke(creation);

        console.WriteLine();
        console.MarkupLine($"[bold]1. Make the App on {owner.EscapeMarkup()}[/]");
        console.MarkupLine("It is yours and private. Its key is kept on this machine, encrypted, and goes nowhere else.");
        console.MarkupLine(organization
            ? "GitHub must be signed in as someone who may make Apps for the organisation."
            : $"GitHub must be signed in as {owner.EscapeMarkup()}.");
        if (creation.LocalAddress is { } local)
        {
            console.MarkupLine("Open this address, press the button, and then [bold]Create GitHub App[/] on GitHub:");
            Raw(local);
            var port = new Uri(local).Port;
            console.MarkupLine($"[dim]Is your browser on another machine? Forward the port first (ssh -L {port}:localhost:{port} ...), or paste this whole line in the browser's address bar:[/]");
        }
        else
        {
            console.MarkupLine("Paste this whole line in a browser's address bar, press the button, and then [bold]Create GitHub App[/] on GitHub:");
        }
        Raw(creation.PortableAddress);
        console.MarkupLine("If the browser ends on a page that does not open, copy its address and paste it here, then Enter. It is not shown. Esc stops.");
        if (creation.LocalAddress is not null) OpenBrowser(creation.LocalAddress);

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? code = null;
        while (code is null)
        {
            var line = NextLineAsync(reading.Token);
            if (await Task.WhenAny((Task)line, creation.Code) == creation.Code)
            {
                code = await creation.Code;
                await StopAsync(line, reading);
            }
            else
            {
                if (await line is not { } pasted) return null;
                code = creation.TryRead(pasted, out var problem);
                if (code is null) console.MarkupLine($"[yellow]{problem!.EscapeMarkup()}[/]");
            }
        }

        var app = await apps.CreateAsync(owner, code);
        console.MarkupLine($"[green]The App {app.Slug.EscapeMarkup()} is made, and its key is saved.[/]");
        return app;
    }

    private async Task<bool> InstallAsync(MachineGitHubApp app, string owner, string repo, bool isNew, CancellationToken ct)
    {
        string? problem;
        try
        {
            (problem, var notInstalled) = await apps.CheckAsync(owner, repo, ct);
            if (problem is null) return Done(app, owner, repo);
            // A new App may not be known everywhere at GitHub in its first seconds.
            if (!notInstalled && !isNew) throw new InvalidOperationException(problem);
        }
        catch (HttpRequestException ex)
        {
            problem = ex.Message;
        }

        console.WriteLine();
        console.MarkupLine($"[bold]2. Give it {owner.EscapeMarkup()}/{repo.EscapeMarkup()}[/]");
        console.MarkupLine($"Open this, choose [bold]Only select repositories[/], pick [cyan]{repo.EscapeMarkup()}[/] and install:");
        Raw(app.InstallUrl);
        console.MarkupLine("This goes on by itself when it is done. Esc stops.");
        OpenBrowser(app.InstallUrl);

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var line = NextLineAsync(reading.Token);
        var until = DateTimeOffset.UtcNow + InstallTimeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (await Task.WhenAny(line, Task.Delay(CheckEvery, ct)) == line)
            {
                if (await line is null) return false;
                line = NextLineAsync(reading.Token);
            }
            ct.ThrowIfCancellationRequested();
            try
            {
                problem = (await apps.CheckAsync(owner, repo, ct)).Problem;
            }
            catch (HttpRequestException ex)
            {
                problem = ex.Message;
            }
            if (problem is null)
            {
                await StopAsync(line, reading);
                return Done(app, owner, repo);
            }
        }
        await StopAsync(line, reading);
        throw new InvalidOperationException(problem);
    }

    private bool Done(MachineGitHubApp app, string owner, string repo)
    {
        console.MarkupLine($"[green]Ready. {app.Slug.EscapeMarkup()} can make an hour-long token for {owner.EscapeMarkup()}/{repo.EscapeMarkup()}.[/]");
        return true;
    }

    /// <summary>On one line however long it is, so that all of it can be copied.</summary>
    private void Raw(string address) => console.Profile.Out.Writer.WriteLine(address);

    private Task<string?> NextLineAsync(CancellationToken ct) => ReadLine is null ? ReadKeysAsync(ct) : ReadLine(ct);

    private static async Task StopAsync(Task line, CancellationTokenSource reading)
    {
        reading.Cancel();
        try { await line; }
        catch (OperationCanceledException) { }
    }

    /// <summary>A line that is not echoed, because the code in it is a secret. Null when Esc was pressed.</summary>
    private async Task<string?> ReadKeysAsync(CancellationToken ct)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (await console.Input.ReadKeyAsync(intercept: true, ct) is not { } key) continue;
            if (key.Key == ConsoleKey.Escape) return null;
            if (key.Key == ConsoleKey.Enter) return line.ToString();
            if (key.Key == ConsoleKey.Backspace) line.Length = Math.Max(0, line.Length - 1);
            else if (!char.IsControl(key.KeyChar)) line.Append(key.KeyChar);
        }
    }
}
