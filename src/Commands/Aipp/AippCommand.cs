using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Aipp;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Aipp;

public sealed class AippSettings : CommandSettings
{
    [CommandArgument(0, "<platform>")]
    [Description("The platform to use, e.g. home.contextand.com")]
    public string Platform { get; set; } = "";

    [CommandOption("--use <ID>")]
    [Description("The project (at Home: the customer) that pays for the calls. Asked for when there are several")]
    public string? Use { get; set; }

    [CommandOption("--app <FILE>")]
    [Description("An HTML file to serve, so that it can call the endpoints")]
    public string? App { get; set; }

    [CommandOption("-m|--model <NAME>")]
    [Description("The model that \"default\" means. The platform chooses when this is left out")]
    public string? Model { get; set; }

    [CommandOption("--alias <NAME>")]
    [Description("One more model name that means the default, for an app that asks for a name of its own")]
    public string? Alias { get; set; }

    [CommandOption("-p|--port <PORT>")]
    [Description("The port on 127.0.0.1")]
    [DefaultValue(47831)]
    public int Port { get; set; } = 47831;

    [CommandOption("--meetings <FOLDER>")]
    [Description("A project folder with meetings. The app gets the tools of meeting-tracker for it, at /mcp")]
    public string? Meetings { get; set; }

    [CommandOption("--login")]
    [Description("Sign in again instead of using the sign-in from last time")]
    public bool ForceLogin { get; set; }

    [CommandOption("--trust <ORIGIN>")]
    [Description("Agree to a gateway on another address than the platform, without being asked")]
    public string? Trust { get; set; }
}

/// <summary>
/// <c>pks aipp &lt;platform&gt;</c>: signs in as you, and runs an OpenAI-compatible service on this machine
/// that needs no key. It changes no file of any other program, Codex included.
/// </summary>
[Description("Run a local AI endpoint without keys, backed by your own access to a platform")]
public sealed class AippCommand(IAippConnector connector, IAnsiConsole console) : AsyncCommand<AippSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, AippSettings settings)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await RunAsync(settings, stop.Token);
        }
        catch (AippException ex)
        {
            return Fail(ex.Message);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    internal async Task<int> RunAsync(AippSettings settings, CancellationToken ct)
    {
        // Before the browser opens: nobody wants to sign in and then hear about a file name.
        var app = settings.App is { Length: > 0 } file ? Path.GetFullPath(file) : null;
        if (app is not null && !File.Exists(app)) return Fail($"There is no file {app}.");
        if (settings.Meetings is { Length: > 0 } && app is null) return Fail("--meetings is for an app. Name its HTML file with --app.");
        if (settings.Meetings is { Length: > 0 } && !Directory.Exists(settings.Meetings)) return Fail($"There is no folder {settings.Meetings}.");
        if (settings.Port is < 1 or > 65535) return Fail($"{settings.Port} is not a port.");
        if (!IsFree(settings.Port)) return Fail($"Port {settings.Port} is in use, perhaps by another pks aipp. Choose one with --port.");

        console.MarkupLine($"[dim]Connecting to[/] [bold]{Markup.Escape(settings.Platform)}[/][dim]…[/]");
        var upstream = await connector.ConnectAsync(settings.Platform, settings.ForceLogin, new AgentSetupCallbacks(
            signIn =>
            {
                console.MarkupLine($"Sign in at [bold]{Markup.Escape(signIn.Host)}[/] in the browser. If none opens, go to:");
                // Past the console's line wrapping, which would put breaks in an address that is to be copied.
                console.Profile.Out.Writer.WriteLine(signIn.AuthorizeUrl);
            },
            notice => console.MarkupLine($"[dim]{Markup.Escape(notice)}[/]")), ct);

        if (Choose(upstream, settings.Use) is not { } project) return 1;
        if (settings.Model is { Length: > 0 } wanted)
        {
            if (project.Models.FirstOrDefault(m => string.Equals(m, wanted, StringComparison.OrdinalIgnoreCase)) is not { } model)
                return Fail($"{project.DisplayName} has no model '{wanted}'. It has {string.Join(", ", project.Models)}");
            project = project with { DefaultModel = model };
        }

        if (!ConfirmGateway(upstream, project, settings.Trust)) return 1;

        await using var tools = settings.Meetings is { Length: > 0 } meetings
            ? await McpRelay.StartAsync(MeetingTracker(), ["mcp", "--root", Path.GetFullPath(meetings)], MeetingEnvironment(settings.Port), ct)
            : null;
        await using var server = new LocalAippServer(upstream, project, new LocalAippOptions(settings.Port, app, Show, settings.Alias, tools));
        await server.StartAsync(ct);

        console.WriteLine();
        console.MarkupLine($"[green]Ready.[/] Calls are paid by [bold]{Markup.Escape(project.DisplayName)}[/]{(project.Group is null ? "" : $" [dim]({Markup.Escape(project.Group)})[/]")}");
        if (app is not null) console.MarkupLine($"  App        [bold]{server.Address}/[/] [dim]({Markup.Escape(Path.GetFileName(app))})[/]");
        console.MarkupLine($"  Endpoint   [bold]{server.Address}/openai/v1[/] [dim](no key)[/]");
        if (tools is not null) console.MarkupLine($"  Tools      [bold]{server.Address}/mcp[/] [dim]({Markup.Escape(tools.Name)}, for the app only)[/]");
        console.MarkupLine($"  Models     {Markup.Escape(string.Join(", ", project.Models))}");
        if (project.DefaultModel is { } standard) console.MarkupLine($"  Default    {Markup.Escape(standard)} [dim](the model name \"default\")[/]");
        console.MarkupLine("[dim]Every program on this machine can use it while it runs. Stop with Ctrl+C.[/]");

        await server.WaitForShutdownAsync(ct);

        return 0;
    }

    /// <summary>On the PATH, or where its installer puts it: the PATH of a program that is already running is old.</summary>
    private static string MeetingTracker()
    {
        var name = OperatingSystem.IsWindows() ? "meeting-tracker.exe" : "meeting-tracker";
        var home = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agentics", "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(home)
            .Select(d => Path.Combine(d.Trim('"'), name)).FirstOrDefault(File.Exists)
            ?? throw new AippException("meeting-tracker is not installed on this computer. See https://agentics.dk/tools/meeting-tracker");
    }

    /// <summary>So that it transcribes with this pks and the person's own platform, on whatever port this is.</summary>
    private static Dictionary<string, string> MeetingEnvironment(int port)
    {
        var environment = new Dictionary<string, string> { ["MEETING_TRACKER_AIPP"] = $"http://127.0.0.1:{port}" };
        // Not when it runs as "dotnet pks-cli.dll": then the program is dotnet, which is not enough to start it.
        if (Environment.ProcessPath is { } me && !Path.GetFileNameWithoutExtension(me).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            environment["MEETING_TRACKER_PKS"] = me;

        return environment;
    }

    /// <summary>
    /// Never the first in a list. The wrong one gives no error: it gives the right answer, paid by the
    /// wrong customer.
    /// </summary>
    internal AippProject? Choose(IAippUpstream upstream, string? wanted)
    {
        var projects = upstream.Projects;
        if (projects.Count == 0)
        {
            Fail($"{upstream.Origin} has no project for you with a model that can be used here.");

            return null;
        }

        if (wanted is { Length: > 0 })
        {
            var match = projects.FirstOrDefault(p => string.Equals(p.Id, wanted, StringComparison.OrdinalIgnoreCase));
            if (match is null) Fail($"You have no project '{wanted}' there. These are yours: {Ids(projects)}");

            return match;
        }

        if (projects.Count == 1) return projects[0];
        if (!console.Profile.Capabilities.Interactive)
        {
            Fail($"You have several projects, and the one you choose pays. Name it with --use <id>: {Ids(projects)}");

            return null;
        }

        return console.Prompt(new SelectionPrompt<AippProject>
        {
            Title = "Who pays for the calls?",
            PageSize = 15,
            Converter = p => Markup.Escape(p.Group is null ? $"{p.DisplayName} [{p.Id}]" : $"{p.DisplayName}, {p.Group} [{p.Id}]"),
        }.AddChoices(projects));
    }

    /// <summary>What the app says is sent to the gateway, so one on another address is for the person to accept.</summary>
    internal bool ConfirmGateway(IAippUpstream upstream, AippProject project, string? trusted)
    {
        var gateway = new Uri(project.BaseUrl).GetLeftPart(UriPartial.Authority);
        if (AiPlatformUrl.IsSameOrigin(project.BaseUrl, upstream.Origin)
            || upstream.Origin == HomeUpstreamFactory.Origin
            || (trusted is { Length: > 0 } && AiPlatformUrl.IsSameOrigin(project.BaseUrl, trusted.TrimEnd('/')))) return true;

        if (!console.Profile.Capabilities.Interactive)
        {
            Fail($"The models of {upstream.Origin} are at {gateway}. If that is right, add --trust {gateway}");

            return false;
        }

        return console.Confirm($"The models of {Markup.Escape(upstream.Origin)} are at [bold]{Markup.Escape(gateway)}[/]. Use them?", defaultValue: false);
    }

    private void Show(LocalAippCall call)
        => console.MarkupLine($"[dim]{DateTime.Now:HH:mm:ss}[/] {Markup.Escape(call.Path)} {Markup.Escape(call.Model ?? "-")} "
            + $"[{(call.Status < 400 ? "green" : "red")}]{call.Status}[/] [dim]{call.Elapsed.TotalSeconds:0.0} s[/]");

    private int Fail(string message)
    {
        console.MarkupLine($"[red]{Markup.Escape(message)}[/]");

        return 1;
    }

    private static string Ids(IEnumerable<AippProject> projects) => string.Join(", ", projects.Select(p => p.Id));

    private static bool IsFree(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();

            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
