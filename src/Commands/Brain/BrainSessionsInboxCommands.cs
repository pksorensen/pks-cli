using System.ComponentModel;
using PKS.Infrastructure.Services.Brain.Sessions;
using PKS.Infrastructure.Services.Brain.Sessions.Inbox;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Brain;

// `pks brain sessions inbox …` — Tråde inbox: messages typed on the owner's Tråde
// page, delivered into a running Claude Code session on this machine by
// `pks brain sessions watch`. Contract: agentic-live-www docs/specs/sessions/inbox.md.
// Exit codes as the rest of `brain sessions`: 0 ok, 2 not connected, 3 credential refused, 4 server error.

public class BrainSessionsInboxSettings : BrainSettings
{
    [CommandOption("-e|--server <URL>")]
    [Description("Platform. Defaults to the server stored by `pks brain sessions connect`.")]
    public string? Server { get; set; }

    [CommandOption("--inbox-token <DASH>")]
    [Description("`--inbox-token=-` reads the inbox token from stdin. Otherwise PKS_SESSIONS_INBOX_TOKEN, then inbox-credentials.json. No other credential is ever used.")]
    public string? InboxToken { get; set; }

    [CommandOption("-q|--quiet")]
    [Description("Print only problems.")]
    public bool Quiet { get; set; }

    [CommandOption("--state-dir <DIR>", IsHidden = true)]
    public string? StateDir { get; set; }
}

public sealed class BrainSessionsInboxConnectSettings : BrainSessionsInboxSettings
{
    [CommandOption("--machine <ID>")]
    [Description("The machine id; must equal the one `pks brain sessions connect` stored.")]
    public string Machine { get; set; } = "";

    [CommandOption("--cwd <DIR>")]
    [Description("Also allow sessions in this directory or below it (repeatable), as `inbox enable --cwd` does.")]
    public string[] Cwd { get; set; } = [];
}

public class BrainSessionsInboxPolicySettings : BrainSessionsInboxSettings
{
    [CommandOption("--cwd <DIR>")]
    [Description("Allow sessions whose working directory is this directory or below it (repeatable).")]
    public string[] Cwd { get; set; } = [];

    [CommandOption("--session <ID>")]
    [Description("Allow this one Claude Code session id (repeatable).")]
    public string[] Session { get; set; } = [];
}

public sealed class BrainSessionsInboxEditSettings : BrainSessionsInboxPolicySettings
{
    public override ValidationResult Validate() =>
        Cwd.Length + Session.Length == 0 ? ValidationResult.Error("Give --cwd <dir> or --session <id>.") : ValidationResult.Success();
}

/// Paths and endpoint for the inbox commands; never touches the Tråde credential.
public sealed class InboxRunner(SessionsRunner sessions, IHttpClientFactory httpFactory)
{
    public const string HttpClientName = "pks-sessions-inbox";

    /// Test seams.
    public Func<string?> ReadLine { get; init; } = () => Console.In.ReadLine();

    /// A watch holding a token that was just replaced lets go when its long-poll (≤ 25 s) is refused.
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(40);

    public string Root(BrainSessionsInboxSettings s) =>
        s.StateDir is { Length: > 0 } d ? Path.GetFullPath(d) : SessionsStore.DefaultRoot(sessions.BrainRoot);

    public InboxStore Store(BrainSessionsInboxSettings s) => new(Root(s));
    public SessionsStore Sessions(BrainSessionsInboxSettings s) => new(Root(s));

    public async Task<InboxClient> ClientAsync(BrainSessionsInboxSettings s, SessionsConfig cfg, string token, CancellationToken ct)
    {
        var server = s.Server ?? (cfg.Server.Length > 0 ? cfg.Server : SessionsRunner.DefaultServer);
        var endpoint = await sessions.EndpointAsync(server, ct);
        return new InboxClient(httpFactory.CreateClient(HttpClientName), endpoint.ApiBase, cfg.Machine, token);
    }

    /// The inbox part of `watch`.
    public InboxSupervisor Supervisor(BrainSessionsInboxSettings s, Action<string> say, Action<string> warn)
    {
        var store = Store(s);
        var resolver = new InboxCredentialResolver(store);
        return new InboxSupervisor(
            () => resolver.Resolve(null) is { } c && Sessions(s).LoadConfig() is { } cfg
                ? new InboxTarget(c.Token, cfg.Machine, s.Server ?? cfg.Server) : null,
            store,
            async (t, ct) =>
            {
                var cfg = new SessionsConfig { Machine = t.Machine, Server = t.Server };
                string? said = null;
                var listener = Listener(store, await ClientAsync(s, cfg, t.Token, ct), line =>
                {
                    if (line != said) say("messages: " + line); // an unreachable server repeats itself
                    said = line;
                });
                var code = await listener.RunAsync(ct);
                return code == 3 ? InboxListenEnd.Refused : listener.Replaced ? InboxListenEnd.Replaced : InboxListenEnd.Stopped;
            },
            say, warn);
    }

    public static InboxListener Listener(InboxStore store, IInboxApi client, Action<string>? log) =>
        new(client, store, store.Policy(), new ClaudeSessionTargets(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            new ClaudeSocketDriver(), log);

    public static bool Supported()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return true;
        AnsiConsole.MarkupLine("[yellow]The Tråde inbox works on Linux and macOS only.[/]");
        return false;
    }

    public static string? AbsoluteDir(string dir)
    {
        var full = Path.GetFullPath(dir);
        if (!Directory.Exists(full)) return null;
        var trimmed = full.TrimEnd('/');
        return trimmed.Length > 0 ? trimmed : "/";
    }
}

/// `pks brain sessions inbox connect --machine <id> [--cwd <dir>]…` (§0.3, §3.3 step 2).
public sealed class BrainSessionsInboxConnectCommand(InboxRunner runner) : AsyncCommand<BrainSessionsInboxConnectSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsInboxConnectSettings settings)
    {
        if (!InboxRunner.Supported()) return 1;
        var cfg = runner.Sessions(settings).LoadConfig();
        if (cfg is null || cfg.Machine != settings.Machine)
        {
            AnsiConsole.MarkupLine(cfg is null
                ? "[red]This machine is not connected to Tråde.[/] Connect Tråde first: [bold]pks brain sessions connect …[/]"
                : $"[red]--machine does not match this machine ({Markup.Escape(cfg.Machine)}).[/] Connect Tråde first, or use the id this machine has.");
            return 2;
        }

        if (settings.InboxToken is { } t && t != "-")
        {
            AnsiConsole.MarkupLine("[red]Only --inbox-token=- (stdin) is taken; a token on the command line ends up in shell history.[/]");
            return 1;
        }

        // Everything local is checked before the token is asked for.
        var store = runner.Store(settings);
        if (settings.Cwd.Length > 0 && InboxPolicyEdit.Next(store, settings.Cwd, [], remote: true, add: true) is null) return 1;

        if (!Console.IsInputRedirected) AnsiConsole.MarkupLine("Paste the inbox token from the Tråde page and press Enter:");
        var token = (runner.ReadLine() ?? "").Trim();
        if (!token.StartsWith("bkt_", StringComparison.Ordinal))
        {
            AnsiConsole.MarkupLine("[red]That is not an inbox token (it starts with bkt_).[/]");
            return 1;
        }

        // The same line run again, for one more folder: the token is already checked and in use.
        if (token != store.LoadToken())
        {
            var code = await StoreAsync(settings, cfg, store, token);
            if (code != 0) return code;
        }

        if (settings.Cwd.Length > 0)
        {
            var saved = InboxPolicyEdit.Apply(store, settings.Cwd, [], remote: true, add: true);
            if (saved != 0) return saved;
        }

        var p = store.Policy().Load(out _);
        if (p is null || !p.Remote || p.Allow.Count == 0)
            AnsiConsole.MarkupLine("[yellow]No session can be reached yet: no folder is allowed.[/] Next: [bold]pks brain sessions inbox enable --cwd <dir>[/]");
        AnsiConsole.MarkupLine("A running [bold]pks brain sessions watch[/] starts receiving by itself. If none is running: [bold]pks brain sessions install[/], or [bold]watch[/] in tmux.");
        return 0;
    }

    private async Task<int> StoreAsync(BrainSessionsInboxSettings settings, SessionsConfig cfg, InboxStore store, string token)
    {
        var lk = store.TryLock();
        if (lk is null)
        {
            AnsiConsole.MarkupLine("[grey]Waiting for the running watch to let go of the old token …[/]");
            var until = DateTimeOffset.UtcNow + runner.LockWait;
            while (lk is null && DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                lk = store.TryLock();
            }
        }

        if (lk is null)
        {
            AnsiConsole.MarkupLine("[red]Another program on this machine is still receiving messages with the old token.[/] Stop [bold]pks brain sessions watch[/], run this again, then start it.");
            return 1;
        }

        using (lk)
        {
            var client = await runner.ClientAsync(settings, cfg, token, default);
            var probe = InboxJson.NewListenerId();
            try
            {
                await client.RegisterAsync(new InboxRegistration { Listener = probe, Agents = [] }, default);
                await client.UnregisterAsync(probe, default);
            }
            catch (InboxCredentialException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 3; }
            catch (Exception ex) when (ex is InboxServerException or InboxConflictException or HttpRequestException or TaskCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]The server did not accept the check: {Markup.Escape(ex.Message)}[/]");
                return 4;
            }
        }

        // After the lock is free: a watch that sees the token takes the lock at once.
        store.SaveToken(token);
        AnsiConsole.MarkupLine($"[green]Inbox token stored[/] in {Markup.Escape(store.CredentialsPath)} (mode 0600).");
        return 0;
    }
}

/// `pks brain sessions inbox enable [--cwd <dir>]… [--session <id>]…` — `remote:true` plus allow entries.
public sealed class BrainSessionsInboxEnableCommand(InboxRunner runner) : Command<BrainSessionsInboxPolicySettings>
{
    public override int Execute(CommandContext context, BrainSessionsInboxPolicySettings settings)
    {
        if (!InboxRunner.Supported()) return 1;
        return InboxPolicyEdit.Apply(runner.Store(settings), settings.Cwd, settings.Session, remote: true, add: true);
    }
}

/// `pks brain sessions inbox allow (--cwd <dir> | --session <id>)`.
public sealed class BrainSessionsInboxAllowCommand(InboxRunner runner) : Command<BrainSessionsInboxEditSettings>
{
    public override int Execute(CommandContext context, BrainSessionsInboxEditSettings settings) =>
        InboxRunner.Supported() ? InboxPolicyEdit.Apply(runner.Store(settings), settings.Cwd, settings.Session, remote: null, add: true) : 1;
}

/// `pks brain sessions inbox disallow (--cwd <dir> | --session <id>)`.
public sealed class BrainSessionsInboxDisallowCommand(InboxRunner runner) : Command<BrainSessionsInboxEditSettings>
{
    public override int Execute(CommandContext context, BrainSessionsInboxEditSettings settings) =>
        InboxRunner.Supported() ? InboxPolicyEdit.Apply(runner.Store(settings), settings.Cwd, settings.Session, remote: null, add: false) : 1;
}

/// `pks brain sessions inbox disable` — `remote:false`, allow list kept. Effective on the next message.
public sealed class BrainSessionsInboxDisableCommand(InboxRunner runner) : Command<BrainSessionsInboxSettings>
{
    public override int Execute(CommandContext context, BrainSessionsInboxSettings settings)
    {
        var store = runner.Store(settings);
        InboxPolicy p;
        try { p = store.Policy().LoadForEdit(); }
        catch (InvalidOperationException)
        {
            // An untrusted file already means deny; replace it with an explicit off.
            p = new InboxPolicy(false, []);
        }

        store.Policy().Save(p with { Remote = false });
        AnsiConsole.MarkupLine($"[green]Receiving is off[/] on this machine ({Markup.Escape(store.PolicyPath)}). A running watch refuses the next message.");
        return 0;
    }
}

public static class InboxPolicyEdit
{
    /// The policy after the edit, unsaved; null when something is wrong, which is then printed.
    /// What a removal did not find goes into <paramref name="notFound"/>.
    public static InboxPolicy? Next(InboxStore store, IReadOnlyList<string> cwds, IReadOnlyList<string> sessions, bool? remote, bool add,
        List<string>? notFound = null)
    {
        InboxPolicy p;
        try { p = store.Policy().LoadForEdit(); }
        catch (InvalidOperationException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return null; }

        var allow = p.Allow.ToList();
        foreach (var dir in cwds)
        {
            // A folder that is gone can still be taken off the list.
            var abs = InboxRunner.AbsoluteDir(dir) ?? (add ? null : FullPath(dir));
            if (abs is null)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(dir)} is not an existing directory.[/]");
                return null;
            }

            var removed = allow.RemoveAll(a => a.Cwd is { } c && Same(c, abs));
            if (add) allow.Add(new InboxAllowEntry(abs, null));
            else if (removed == 0) notFound?.Add(abs);
        }

        foreach (var id in sessions)
        {
            if (!SessionsJson.IdPattern.IsMatch(id))
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(id)} is not a session id.[/]");
                return null;
            }

            var removed = allow.RemoveAll(a => a.Session == id);
            if (add) allow.Add(new InboxAllowEntry(null, id));
            else if (removed == 0) notFound?.Add(id);
        }

        return new InboxPolicy(remote ?? p.Remote, allow);
    }

    public static int Apply(InboxStore store, IReadOnlyList<string> cwds, IReadOnlyList<string> sessions, bool? remote, bool add)
    {
        var notFound = new List<string>();
        if (Next(store, cwds, sessions, remote, add, notFound) is not { } next) return 1;
        if (notFound.Count < cwds.Count + sessions.Count || add)
        {
            store.Policy().Save(next);
            AnsiConsole.MarkupLine($"[green]Policy saved[/] ({Markup.Escape(store.PolicyPath)}, 0600): receiving {(next.Remote ? "[green]on[/]" : "[yellow]off[/]")}, "
                + $"{next.Allow.Count} allow entr{(next.Allow.Count == 1 ? "y" : "ies")}.");
        }

        foreach (var x in notFound)
            AnsiConsole.MarkupLine($"[yellow]No allow entry for {Markup.Escape(x)}; nothing was removed for it.[/] See [bold]pks brain sessions inbox status[/].");
        if (!add)
            foreach (var dir in cwds.Select(FullPath))
                if (next.Allow.FirstOrDefault(a => a.Cwd is { } c && InboxPolicyStore.IsAtOrBelow(Real(dir), Real(c))) is { } above)
                    AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(dir)} is still allowed through {Markup.Escape(above.Cwd!)}.[/]");
        if (next.Remote && next.Allow.Count == 0)
            AnsiConsole.MarkupLine("[yellow]No allow entry: nothing is reachable.[/] Add [bold]--cwd <dir>[/] or [bold]--session <id>[/].");
        return notFound.Count > 0 ? 1 : 0;
    }

    /// The policy check compares real paths, so the edit does too.
    private static bool Same(string a, string b) => a == b || Real(a) == Real(b);

    private static string Real(string path) => InboxPolicyStore.RealPath(path) ?? path;

    private static string FullPath(string dir)
    {
        var full = Path.GetFullPath(dir).TrimEnd('/');
        return full.Length > 0 ? full : "/";
    }
}

/// `pks brain sessions inbox status` — ids and statuses only, never any text.
public sealed class BrainSessionsInboxStatusCommand(InboxRunner runner) : Command<BrainSessionsInboxSettings>
{
    public override int Execute(CommandContext context, BrainSessionsInboxSettings settings)
    {
        var store = runner.Store(settings);
        var cfg = runner.Sessions(settings).LoadConfig();
        var policy = store.Policy().Load(out var why);
        var cred = new InboxCredentialResolver(store).Resolve(null);

        var t = new Table().Border(TableBorder.MinimalHeavyHead).HideHeaders();
        t.AddColumn(""); t.AddColumn("");
        t.AddRow("[grey]Machine[/]", cfg is null ? "[yellow]not connected to Tråde[/]" : Markup.Escape(cfg.Machine));
        t.AddRow("[grey]Inbox token[/]", cred is null ? "[yellow]none[/]" : Markup.Escape(cred.Origin));
        t.AddRow("[grey]Receiving[/]", policy is null ? $"[yellow]off[/] ({Markup.Escape(why)})" : policy.Remote ? "[green]on[/]" : "[yellow]off[/]");
        if (policy is not null)
            foreach (var a in policy.Allow)
                t.AddRow("[grey]  allow[/]", a.Cwd is { } c ? $"cwd {Markup.Escape(c)}" : $"session {Markup.Escape(a.Session ?? "")}");
        t.AddRow("[grey]Received by[/]", store.Holder() switch
        {
            null => "[yellow]nobody[/] [grey](no running `pks brain sessions watch` with a working inbox token)[/]",
            { Program: "watch" } h => $"[green]pks brain sessions watch[/] [grey](pid {h.Pid})[/]",
            _ => "[yellow]another program than watch[/]",
        });
        t.AddRow("[grey]Policy[/]", Markup.Escape(store.PolicyPath));
        AnsiConsole.Write(t);

        var recent = store.Load().Values.OrderByDescending(e => e.At).Take(10).ToList();
        foreach (var e in recent)
            AnsiConsole.MarkupLine($"  {Markup.Escape(e.Id)} [grey]{DateTimeOffset.FromUnixTimeMilliseconds(e.At).ToLocalTime():yyyy-MM-dd HH:mm:ss}[/] "
                + $"{Markup.Escape(e.State)}{(e.Reason is { } r ? $" ({Markup.Escape(r)})" : "")} [grey]server: {Markup.Escape(e.Posted ?? "-")}[/]");
        return cfg is null ? 2 : 0;
    }
}

/// `pks brain sessions listen` — the inbox part alone, in the foreground. Hidden: for debugging.
public sealed class BrainSessionsListenCommand(InboxRunner runner) : AsyncCommand<BrainSessionsInboxSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsInboxSettings settings)
    {
        if (!InboxRunner.Supported()) return 1;
        var cfg = runner.Sessions(settings).LoadConfig();
        if (cfg is null)
        {
            AnsiConsole.MarkupLine("[yellow]This machine is not connected to Tråde.[/] Run [bold]pks brain sessions connect …[/] first.");
            return 2;
        }

        if (settings.InboxToken is { } it && it != "-")
        {
            AnsiConsole.MarkupLine("[red]Only --inbox-token=- (stdin) is taken.[/]");
            return 1;
        }

        var store = runner.Store(settings);
        var cred = new InboxCredentialResolver(store).Resolve(settings.InboxToken);
        if (cred is null)
        {
            AnsiConsole.MarkupLine("[yellow]No inbox token.[/] On the Tråde page choose [bold]Modtag beskeder på denne maskine[/], then run the "
                + "[bold]pks brain sessions inbox connect …[/] line it shows.");
            return 2;
        }

        using var lk = store.TryLock();
        if (lk is null)
        {
            if (!settings.Quiet) AnsiConsole.MarkupLine("[grey]Another listener is running; nothing to do.[/]");
            return 0;
        }

        store.WriteHolder("listen");
        if (store.Policy().Load(out var why) is not { Remote: true } p)
            AnsiConsole.MarkupLine($"[yellow]Receiving is off ({Markup.Escape(why.Length > 0 ? why : "remote is false")}).[/] The listener runs, but every message is refused until "
                + "[bold]pks brain sessions inbox enable --cwd <dir>[/].");
        else if (p.Allow.Count == 0)
            AnsiConsole.MarkupLine("[yellow]No allow entry: nothing is reachable.[/]");

        using var stop = new StopSignals();
        var client = await runner.ClientAsync(settings, cfg, cred.Token, stop.Token);
        var listener = InboxRunner.Listener(store, client, settings.Quiet ? null : line => AnsiConsole.MarkupLine($"[grey]{DateTimeOffset.Now:HH:mm:ss}[/] {Markup.Escape(line)}"));
        if (!settings.Quiet) AnsiConsole.MarkupLine($"[grey]Listening as {Markup.Escape(listener.Id)} for {Markup.Escape(cfg.Machine)}. Ctrl+C stops.[/]");
        try
        {
            var code = await listener.RunAsync(stop.Token);
            if (code == 3) AnsiConsole.MarkupLine("[red]The server refused the inbox token.[/] Get a new one: [bold]pks brain sessions inbox connect[/].");
            else if (listener.Replaced) AnsiConsole.MarkupLine("[yellow]Another listener took over this machine.[/]");
            return code;
        }
        finally { store.ClearHolder(); }
    }
}
