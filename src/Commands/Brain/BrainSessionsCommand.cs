using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using PKS.Infrastructure.Services.Brain;
using PKS.Infrastructure.Services.Brain.Asf;
using PKS.Infrastructure.Services.Brain.Sessions;
using PKS.Infrastructure.Services.Brain.Sessions.Inbox;
using PKS.Infrastructure.Services.Brain.Wrapped;
using PKS.Infrastructure.Services.Discovery;
using PKS.Infrastructure.Services.Runner;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Brain;

// `pks brain sessions …` — Tråde: find and continue your coding-agent
// sessions from any browser. Contract: agentic-live-www docs/specs/sessions/README.md.
// Exit codes: 0 ok, 2 not connected, 3 credential refused, 4 server/quota error.

public class BrainSessionsSettings : BrainSettings
{
    [CommandOption("-e|--server <URL>")]
    [Description("Platform to upload to. Defaults to the server stored by `connect`, then https://agentics.dk.")]
    public string? Server { get; set; }

    [CommandOption("--token <TOKEN>")]
    [Description("Sessions token (`--token=-` reads it from stdin). Otherwise PKS_SESSIONS_TOKEN, then credentials.json. PKS_BRAIN_TOKEN is never used.")]
    public string? Token { get; set; }

    [CommandOption("--no-login")]
    [Description("Never fall back to an interactive Keycloak login (what the scheduled tick uses).")]
    public bool NoLogin { get; set; }

    [CommandOption("-q|--quiet")]
    [Description("Print only problems.")]
    public bool Quiet { get; set; }

    /// Testing aid: another cache folder instead of ~/.pks-cli/brain/sessions.
    [CommandOption("--state-dir <DIR>", IsHidden = true)]
    public string? StateDir { get; set; }
}

public class BrainSessionsPushSettings : BrainSessionsSettings
{
    [CommandOption("--images")]
    [Description("Draw thumbnails with Foundry gpt-image-2 for sessions that lack one.")]
    public bool Images { get; set; }

    [CommandOption("--no-images")]
    [Description("Draw no new thumbnails this tick, whatever `connect`/`install` stored.")]
    public bool NoImages { get; set; }

    [CommandOption("--recluster")]
    [Description("Re-cluster topics and areas now instead of at most once a day.")]
    public bool Recluster { get; set; }

    [CommandOption("--since <DAYS>")]
    [Description("Only sessions active in the last N days. Default 365.")]
    public int Since { get; set; } = 365;

    [CommandOption("--max-model-calls <N>")]
    [Description("Summaries per tick; the rest wait for the next tick. Default 40.")]
    public int MaxModelCalls { get; set; } = 40;

    [CommandOption("--dry-run")]
    [Description("Build the slice into <state>/dry-run/, print a field audit, upload nothing.")]
    public bool DryRun { get; set; }

    /// Testing aid: only the newest N transcripts are read.
    [CommandOption("--limit <N>", IsHidden = true)]
    public int? Limit { get; set; }
}

public sealed class BrainSessionsWatchSettings : BrainSessionsPushSettings
{
    [CommandOption("--interval <SPAN>")]
    [Description("Time between ticks, e.g. 5m. Default: the stored interval, else 5m.")]
    public string? Interval { get; set; }
}

public sealed class BrainSessionsConnectSettings : BrainSessionsSettings
{
    [CommandOption("--machine <ID>")]
    [Description("The machine id shown on the Tråde page when the token was made.")]
    public string Machine { get; set; } = "";

    [CommandOption("--label <LABEL>")]
    [Description("Display name for this machine (≤ 40 characters).")]
    public string? Label { get; set; }

    [CommandOption("--images")]
    [Description("Store `images: true`: scheduled ticks draw thumbnails.")]
    public bool Images { get; set; }
}

public sealed class BrainSessionsInstallSettings : BrainSessionsSettings
{
    [CommandOption("--interval <SPAN>")]
    [Description("Time between ticks. Default 5m.")]
    public string Interval { get; set; } = "5m";

    [CommandOption("--images")]
    [Description("Ticks draw thumbnails (stored in config.json).")]
    public bool Images { get; set; }

    [CommandOption("--exe <PATH>")]
    [Description("The pks executable the schedule runs. Default: this one, or `dotnet dnx pks-cli` when run through dotnet.")]
    public string? Exe { get; set; }

    [CommandOption("--dry-run")]
    [Description("Print the script, the unit files and every command; change nothing.")]
    public bool DryRun { get; set; }
}

public sealed class BrainSessionsStatusSettings : BrainSessionsSettings
{
    [CommandOption("--remote")]
    [Description("Also list your machines on the server (needs a Keycloak login, not the sessions token).")]
    public bool Remote { get; set; }
}

/// Shared plumbing: where things are, how a credential is found, one tick.
public sealed class SessionsRunner(
    IBrainPathResolver paths,
    IEnumerable<IAgentSessionSource> sources,
    IWrappedModelClient model,
    ISecretMasker masker,
    SessionsClient client,
    IBrainTokenResolver brainTokens,
    IAgenticPlatformDiscovery discovery)
{
    public const string DefaultServer = "https://agentics.dk";

    public string BrainRoot => paths.GlobalRoot;

    public SessionsStore Store(BrainSessionsSettings s) =>
        new(s.StateDir is { Length: > 0 } d ? Path.GetFullPath(d) : SessionsStore.DefaultRoot(paths.GlobalRoot));

    public async Task<BrainEndpoint> EndpointAsync(string server, CancellationToken ct)
    {
        try
        {
            return await discovery.BrainAsync(server, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or UriFormatException)
        {
            var origin = server.TrimEnd('/');
            return new BrainEndpoint(origin, origin + BrainEndpoint.ConventionalPath, "", "", null, null, false);
        }
    }

    public SessionsClient.TokenSource Tokens(SessionsStore store, BrainSessionsSettings s, BrainEndpoint endpoint)
    {
        var resolver = new SessionsCredentialResolver(store, interactiveLogin: (force, ct) => KeycloakLoginAsync(s, endpoint, force, ct));
        string? cached = null;
        return async (force, ct) =>
        {
            if (!force && cached is not null) return cached;
            cached = (await resolver.ResolveAsync(s.Token, allowLogin: !s.NoLogin, force, ct))?.Token;
            return cached;
        };
    }

    /// A Keycloak bearer only — never `--token`, `PKS_SESSIONS_TOKEN` or the stored
    /// sessions token. For the routes a write-only machine token cannot use
    /// (`GET …/sessions/machines`).
    public SessionsClient.TokenSource KeycloakTokens(BrainSessionsSettings s, BrainEndpoint endpoint)
    {
        string? cached = null;
        return async (force, ct) =>
        {
            if (!force && cached is not null) return cached;
            cached = await KeycloakLoginAsync(s, endpoint, force, ct);
            return cached;
        };
    }

    private async Task<string?> KeycloakLoginAsync(BrainSessionsSettings s, BrainEndpoint endpoint, bool force, CancellationToken ct) =>
        (await brainTokens.ResolveAsync(new BrainTokenRequest(
            null, endpoint,
            AllowInteractiveLogin: !s.NoLogin && AnsiConsole.Profile.Capabilities.Interactive,
            OnPrompt: BrainConnection.ShowDeviceCode,
            OnAuthorizeUrl: BrainConnection.ShowAuthorizeUrl,
            ForceRefresh: force,
            IgnoreEnvironment: true), ct))?.Value;

    /// The live push's way to the server. It uses the tick's credential but never starts a login.
    public ISessionsLiveApi LiveApi(BrainSessionsSettings s) => new LiveClient(this, client, s);

    private sealed class LiveClient(SessionsRunner runner, SessionsClient client, BrainSessionsSettings s) : ISessionsLiveApi
    {
        private readonly BrainSessionsSettings _silent = new()
        {
            Server = s.Server,
            Token = s.Token,
            StateDir = s.StateDir,
            NoLogin = true,
        };

        private (string Server, BrainEndpoint Endpoint, DateTimeOffset At)? _found;

        public async Task<bool> PutLiveAsync(SessionsLive live, CancellationToken ct)
        {
            var store = runner.Store(s);
            var cfg = store.LoadConfig() ?? throw new InvalidOperationException("not connected");
            var server = s.Server ?? (cfg.Server.Length > 0 ? cfg.Server : DefaultServer);
            if (_found is not { } f || f.Server != server || DateTimeOffset.UtcNow - f.At > TimeSpan.FromMinutes(10))
                _found = f = (server, await runner.EndpointAsync(server, ct), DateTimeOffset.UtcNow);
            var resolver = new SessionsCredentialResolver(store,
                interactiveLogin: (force, c) => runner.KeycloakLoginAsync(_silent, f.Endpoint, force, c));
            return await client.PutLiveAsync(f.Endpoint.ApiBase, cfg.Machine, JsonSerializer.Serialize(live, SessionsJson.Options),
                async (force, c) => (await resolver.ResolveAsync(s.Token, allowLogin: !s.NoLogin, force, c))?.Token, ct);
        }
    }

    /// One tick, with its exit code. Writes sessions.log and status.json.
    public async Task<int> TickAsync(BrainSessionsPushSettings s, CancellationToken ct = default)
    {
        var store = Store(s);
        using var lk = store.TryLock();
        if (lk is null)
        {
            if (!s.Quiet) AnsiConsole.MarkupLine("[grey]Another tick is running; nothing to do.[/]");
            return 0;
        }

        var config = store.LoadConfig();
        if (config is null && !s.DryRun)
        {
            AnsiConsole.MarkupLine("[yellow]This machine is not connected.[/] On your Tråde page, click [bold]Tilslut maskine[/], then run the "
                + "[bold]pks brain sessions connect …[/] line it shows.");
            return 2;
        }

        config ??= new SessionsConfig { Machine = "dry-run", Label = Environment.MachineName };
        var images = !s.NoImages && (s.Images || config.Images);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var status = store.LoadStatus();
        var started = DateTimeOffset.UtcNow;

        BrainEndpoint? endpoint = null;
        SessionsClient.TokenSource? tokens = null;
        if (!s.DryRun)
        {
            var server = s.Server ?? (config.Server.Length > 0 ? config.Server : DefaultServer);
            endpoint = await EndpointAsync(server, ct);
            tokens = Tokens(store, s, endpoint);
            if (await tokens(false, ct) is null)
            {
                Fail(store, status, "no credential");
                AnsiConsole.MarkupLine($"[red]No sessions credential.[/] Run [bold]pks brain sessions connect[/] (token in {Markup.Escape(store.CredentialsPath)}).");
                return 2;
            }
        }

        if (endpoint is not null && await CheckAsync(store, config, status, endpoint, tokens!, home, ct) is var code and not 0) return code;

        var tick = new SessionsTick(sources, model, masker, images ? new WrappedWebpConverter() : null, client);
        var log = s.Quiet ? null : new Progress<string>(l => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(l)}[/]"));
        SessionsTickResult r;
        try
        {
            r = await tick.RunAsync(new SessionsTickOptions
            {
                Store = store,
                Machine = config.Machine,
                Label = config.Label.Length > 0 ? config.Label : config.Machine,
                Home = home,
                SinceDays = s.Since,
                MaxModelCalls = Math.Max(0, s.MaxModelCalls),
                Images = images,
                Recluster = s.Recluster,
                Limit = s.Limit,
                DryRun = s.DryRun,
                ApiBase = endpoint?.ApiBase,
                Token = tokens,
            }, log, ct);
        }
        catch (Exception ex) when (IsUploadFailure(ex, ct)) { return UploadFailed(store, status, ex); }

        var took = DateTimeOffset.UtcNow - started;
        var line = $"tick {(s.DryRun ? "(dry run) " : "")}{took.TotalSeconds:0.0}s: {r.Discovered} found, {r.Read} read, {r.Slice.Sessions.Count} in slice, "
            + $"{r.Open} open, {r.ModelCalls} model call(s), {r.Summarised} summarised, {r.PendingSummaries} waiting, {r.ImagesMade} image(s), "
            + $"slice {(r.SliceUnchanged ? "unchanged" : r.SlicePut ? "uploaded" : "not uploaded")}, {r.ThumbsSent} thumb(s) sent, live {(r.LivePut ? "sent" : "not sent")}"
            + (r.ModelProblem is { } mp ? $"; model: {mp}" : "");
        store.Log(line);
        foreach (var p in r.Problems) store.Log("  " + p);

        status.LastTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (r.SlicePut || r.LivePut) status.LastPush = status.LastTick;
        status.LastError = r.Problems.FirstOrDefault();
        status.Sessions = r.Slice.Sessions.Count;
        status.Open = r.Open;
        status.ModelCalls = r.ModelCalls;
        status.PendingSummaries = r.PendingSummaries;
        if (!s.DryRun) store.SaveStatus(status);

        if (!s.Quiet)
        {
            AnsiConsole.MarkupLine(Markup.Escape(line));
            foreach (var p in r.Problems.Take(8)) AnsiConsole.MarkupLine($"  [yellow]{Markup.Escape(p)}[/]");
        }

        if (s.DryRun) PrintAudit(r);
        return 0;
    }

    /// Before `watch` starts its parts: 3 when the credential is still refused, so a restarted
    /// service neither redoes the tick nor registers its inbox just to leave again.
    public async Task<int> CheckCredentialAsync(BrainSessionsSettings s, CancellationToken ct)
    {
        var store = Store(s);
        var status = store.LoadStatus();
        if (!status.Refused || store.LoadConfig() is not { } config) return 0;
        var endpoint = await EndpointAsync(s.Server ?? (config.Server.Length > 0 ? config.Server : DefaultServer), ct);
        var tokens = Tokens(store, s, endpoint);
        if (await tokens(false, ct) is null) return 0; // the tick says so
        return await CheckAsync(store, config, status, endpoint, tokens, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ct);
    }

    /// Asks the server about the credential with one small live PUT, when it was refused last
    /// time or has never been used. Otherwise nothing is sent.
    private async Task<int> CheckAsync(SessionsStore store, SessionsConfig config, SessionsStatusFile status, BrainEndpoint endpoint,
        SessionsClient.TokenSource tokens, string home, CancellationToken ct)
    {
        if (!status.Refused && store.LoadServerState() is not null) return 0;
        try
        {
            using var lk = await store.UploadLockAsync(ct);
            var held = store.LoadServerState();
            var live = new SessionsLive { Last = held?.Live.Last ?? [] };
            live.Open.AddRange(new SessionLiveState(home).OpenSessions()
                .Where(id => held?.Slice.ContainsKey(id) ?? SessionsJson.IdPattern.IsMatch(id)).Order(StringComparer.Ordinal));
            // False = 404 `no_slice`: the credential is fine, and the tick sends the slice.
            var put = await client.PutLiveAsync(endpoint.ApiBase, config.Machine, JsonSerializer.Serialize(live, SessionsJson.Options), tokens, ct);
            if (put && held is not null)
            {
                held.Live = live;
                store.SaveServerState(held);
            }
        }
        catch (Exception ex) when (IsUploadFailure(ex, ct)) { return UploadFailed(store, status, ex); }

        if (status.Refused)
        {
            status.Refused = false;
            store.SaveStatus(status);
        }

        return 0;
    }

    private static bool IsUploadFailure(Exception ex, CancellationToken ct) =>
        ex is SessionsCredentialException or SessionsServerException or HttpRequestException or TimeoutException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    private static int UploadFailed(SessionsStore store, SessionsStatusFile status, Exception ex)
    {
        var refused = ex is SessionsCredentialException;
        status.Refused |= refused;
        Fail(store, status, ex.Message);
        AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
        return refused ? 3 : 4;
    }

    private static void Fail(SessionsStore store, SessionsStatusFile status, string error)
    {
        store.Log("error: " + error);
        status.LastTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        status.LastError = error;
        store.SaveStatus(status);
    }

    /// What would have left the machine, field by field.
    private static void PrintAudit(SessionsTickResult r)
    {
        var json = JsonSerializer.Serialize(r.Slice, SessionsJson.Options);
        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.GetProperty("sessions").EnumerateArray()
            .SelectMany(s => s.EnumerateObject().Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);
        var extra = keys.Except(SessionsJson.RecordFields).ToList();
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]Field audit[/] (what an upload would contain)");
        AnsiConsole.MarkupLine($"  slice keys   : {string.Join(", ", doc.RootElement.EnumerateObject().Select(p => p.Name))}");
        AnsiConsole.MarkupLine($"  record keys  : {string.Join(", ", SessionsJson.RecordFields.Where(keys.Contains))}");
        AnsiConsole.MarkupLine(extra.Count == 0 ? "  [green]no key outside the §2.1 allow-list[/]" : $"  [red]keys outside the allow-list: {string.Join(", ", extra)}[/]");
        AnsiConsole.MarkupLine($"  slice size   : {json.Length / 1024.0:0.0} KB, {r.Slice.Sessions.Count} session(s), "
            + $"{r.Slice.Sessions.Count(x => x.Summary.Length > 0)} with summary, {r.Slice.Sessions.Count(x => x.Topic.Length > 0)} with topic, "
            + $"{r.Slice.Sessions.Count(x => x.Thh is not null)} with picture, {r.Slice.Sessions.Count(x => x.Related.Count > 0)} with related");
        AnsiConsole.MarkupLine($"  by tool      : {string.Join(", ", r.Slice.Sessions.GroupBy(x => x.Tool).Select(g => $"{g.Key} {g.Count()}"))}");
        AnsiConsole.MarkupLine($"  live body    : {r.Live.Open.Count} open, {r.Live.Last.Count} last value(s)");
        AnsiConsole.MarkupLine($"  written to   : {Markup.Escape(r.DryRunDir ?? "")}");
    }
}

/// `pks brain sessions [push]` — one tick.
public sealed class BrainSessionsPushCommand(SessionsRunner runner) : AsyncCommand<BrainSessionsPushSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, BrainSessionsPushSettings settings) => runner.TickAsync(settings);
}

/// `pks brain sessions watch` — tick, live push and inbox in one process (inbox.md §0.2).
public sealed class BrainSessionsWatchCommand(SessionsRunner runner, InboxRunner inbox) : AsyncCommand<BrainSessionsWatchSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsWatchSettings settings)
    {
        if (settings.DryRun)
        {
            AnsiConsole.MarkupLine("[red]watch does not take --dry-run.[/]");
            return 1;
        }

        var store = runner.Store(settings);
        TimeSpan interval;
        try { interval = SessionsSchedule.ParseInterval(settings.Interval ?? store.LoadConfig()?.Interval ?? "5m"); }
        catch (FormatException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        // stdin holds the token once, and every tick asks for it.
        if (settings.Token == "-") settings.Token = (await Console.In.ReadLineAsync() ?? "").Trim();

        void Say(string line)
        {
            store.Log(line);
            if (!settings.Quiet) AnsiConsole.MarkupLine($"[grey]{DateTimeOffset.Now:HH:mm:ss}[/] {Markup.Escape(line)}");
        }

        void Warn(string line)
        {
            store.Log(line);
            AnsiConsole.MarkupLine($"[grey]{DateTimeOffset.Now:HH:mm:ss}[/] [yellow]{Markup.Escape(line)}[/]");
        }

        var early = EarlyTick(settings);
        var watch = new SessionsWatch(new SessionsWatchOptions { Interval = interval }, Warn)
        {
            Tick = (isEarly, ct) => runner.TickAsync(isEarly ? early : settings, ct),
        };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var push = new SessionsLivePush(store, home, runner.LiveApi(settings), watch.RequestEarlyTick, log: Warn);
        watch.Push = push.RoundAsync;

        var inboxSettings = new BrainSessionsInboxSettings { Server = settings.Server, StateDir = settings.StateDir, Quiet = settings.Quiet };
        var supported = !OperatingSystem.IsWindows();
        if (supported) watch.Inbox = inbox.Supervisor(inboxSettings, Say, Warn).RunAsync;

        if (store.LoadConfig() is not null)
        {
            var inboxStore = inbox.Store(inboxSettings);
            var line = SessionsWatch.StartLine(interval, supported,
                supported && new InboxCredentialResolver(inboxStore).Resolve(null) is not null, supported ? inboxStore.Policy().Load(out _) : null);
            store.Log("watch: " + line);
            if (!settings.Quiet) AnsiConsole.MarkupLine(Markup.Escape(line) + " [grey]Ctrl+C stops.[/]");
        }

        using var stop = new StopSignals();
        try
        {
            if (await runner.CheckCredentialAsync(settings, stop.Token) == 3) return 3;
        }
        catch (OperationCanceledException) when (stop.Token.IsCancellationRequested) { return 0; }

        return await watch.RunAsync(stop.Token);
    }

    /// A tick between two full ones: gets a new session into the slice, spends nothing on models.
    public static BrainSessionsPushSettings EarlyTick(BrainSessionsPushSettings s) => new()
    {
        Server = s.Server,
        Token = s.Token,
        NoLogin = s.NoLogin,
        Quiet = s.Quiet,
        StateDir = s.StateDir,
        Since = s.Since,
        Limit = s.Limit,
        NoImages = true,
        MaxModelCalls = 0,
    };
}

/// Ctrl+C and SIGTERM as a token. A second signal ends the process the usual way.
public sealed class StopSignals : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<PosixSignalRegistration> _signals = [];

    public CancellationToken Token => _cts.Token;

    public StopSignals()
    {
        foreach (var s in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM })
            _signals.Add(PosixSignalRegistration.Create(s, c =>
            {
                if (_cts.IsCancellationRequested) return;
                c.Cancel = true;
                _cts.Cancel();
            }));
    }

    public void Dispose()
    {
        foreach (var s in _signals) s.Dispose();
        _cts.Dispose();
    }
}

/// `pks brain sessions connect --machine <id>` — stores config + credentials.
public sealed class BrainSessionsConnectCommand(SessionsRunner runner) : AsyncCommand<BrainSessionsConnectSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsConnectSettings settings)
    {
        if (!SessionsJson.MachinePattern.IsMatch(settings.Machine))
        {
            AnsiConsole.MarkupLine("[red]--machine must be the id the Tråde page showed (a-z, 0-9, -).[/]");
            return 1;
        }

        string token;
        if (settings.Token is { Length: > 0 } t && t != "-") token = t.Trim();
        else
        {
            if (!Console.IsInputRedirected) AnsiConsole.MarkupLine("Paste the token from the Tråde page and press Enter:");
            token = (await Console.In.ReadLineAsync() ?? "").Trim();
        }

        if (!token.StartsWith("bkt_", StringComparison.Ordinal))
        {
            AnsiConsole.MarkupLine("[red]That is not a sessions token (it starts with bkt_).[/]");
            return 1;
        }

        var store = runner.Store(settings);
        var old = store.LoadConfig();
        store.SaveConfig(new SessionsConfig
        {
            Machine = settings.Machine,
            Label = SessionsRecords.Clean(settings.Label ?? old?.Label ?? Environment.MachineName, 40),
            Server = settings.Server ?? old?.Server ?? SessionsRunner.DefaultServer,
            Images = settings.Images || (old?.Images ?? false),
            Interval = old?.Interval ?? "5m",
        });
        if (old is not null && old.Machine != settings.Machine) store.ClearCursor();
        store.SaveToken(token);
        AnsiConsole.MarkupLine($"[green]Connected[/] as [bold]{Markup.Escape(settings.Machine)}[/]. Token in {Markup.Escape(store.CredentialsPath)} (mode 0600).");
        AnsiConsole.MarkupLine("Next: [bold]pks brain sessions[/] once, then [bold]pks brain sessions install[/] to keep it current.");
        return 0;
    }
}

/// `pks brain sessions install` — `watch` as a user service, or the tick where only that fits (inbox.md §0.2).
public sealed class BrainSessionsInstallCommand(SessionsRunner runner, IProcessRunner processes) : AsyncCommand<BrainSessionsInstallSettings>
{
    /// What cron and Task Scheduler cannot do.
    public const string TickOnlyNote = "This scheduler can only run ticks: the page is up to an interval behind, and messages are not received. Both need `watch`:";

    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsInstallSettings settings)
    {
        TimeSpan interval;
        try { interval = SessionsSchedule.ParseInterval(settings.Interval); }
        catch (FormatException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 1; }

        var store = runner.Store(settings);
        var (exe, prefix) = SessionsSchedule.Launcher(settings.Exe, Environment.ProcessPath);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var scheduler = BrainDaemonService.DetectScheduler();
        var hint = OperatingSystem.IsWindows()
            ? $"{exe}{prefix} brain sessions watch"
            : SessionsSchedule.WatchHint(exe + prefix, interval);

        if (scheduler == DaemonScheduler.None)
        {
            AnsiConsole.MarkupLine("[yellow]No scheduler here (no user systemd bus, no cron); nothing was installed.[/] Run watch in tmux instead:");
            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(hint)}[/]");
            return 0;
        }

        var plan = SessionsSchedule.Plan(scheduler, runner.BrainRoot, home, exe, prefix, interval, store.LogPath);
        if (settings.DryRun)
        {
            AnsiConsole.MarkupLine($"[grey]Scheduler:[/] {scheduler}, runs {(plan.Watches ? "watch as a service" : $"a tick every {interval.TotalMinutes:0} min")}");
            foreach (var (c, a) in plan.Before) AnsiConsole.MarkupLine($"[grey]$[/] {Markup.Escape(c + " " + a)}");
            foreach (var p in plan.Remove) AnsiConsole.MarkupLine($"[grey]remove[/] {Markup.Escape(p)}");
            AnsiConsole.MarkupLine($"[grey]write[/] {Markup.Escape(plan.Script)}");
            AnsiConsole.WriteLine(plan.ScriptBody);
            foreach (var (p, b) in plan.Units) { AnsiConsole.MarkupLine($"[grey]write[/] {Markup.Escape(p)}"); AnsiConsole.WriteLine(b); }
            foreach (var (c, a) in plan.Commands) AnsiConsole.MarkupLine($"[grey]$[/] {Markup.Escape(c + " " + a)}");
            if (!plan.Watches) PrintTickOnly(hint);
            return 0;
        }

        if (store.LoadConfig() is { } cfg)
        {
            cfg.Interval = $"{(int)interval.TotalMinutes}m";
            cfg.Images = cfg.Images || settings.Images;
            store.SaveConfig(cfg);
        }
        else
        {
            AnsiConsole.MarkupLine("[yellow]Not connected yet: nothing is uploaded until `pks brain sessions connect` has run.[/]");
        }

        foreach (var (c, a) in plan.Before) await processes.RunAsync(c, a);
        foreach (var p in plan.Remove)
        {
            File.Delete(p);
            AnsiConsole.MarkupLine($"[grey]removed[/] {Markup.Escape(p)}");
        }

        SessionsSchedule.WriteExecutable(plan.Script, plan.ScriptBody);
        foreach (var (p, b) in plan.Units.Where(u => u.Path != "crontab"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            await File.WriteAllTextAsync(p, b);
            AnsiConsole.MarkupLine($"[grey]wrote[/] {Markup.Escape(p)}");
        }

        var ok = true;
        var commands = plan.Commands.ToList();
        if (scheduler == DaemonScheduler.Cron)
        {
            var existing = await processes.RunAsync("crontab", "-l");
            var lines = (existing.ExitCode == 0 ? existing.StandardOutput : "").Split('\n')
                .Where(l => !l.Contains(SessionsSchedule.CronMarker, StringComparison.Ordinal) && !l.Contains(plan.Script, StringComparison.Ordinal))
                .Where(l => l.Length > 0).ToList();
            lines.Add(SessionsSchedule.CronMarker);
            lines.Add(SessionsSchedule.CronLine(plan.Script, interval));
            var tmp = Path.Combine(Path.GetDirectoryName(plan.Script)!, "crontab.sessions.pending");
            await File.WriteAllTextAsync(tmp, string.Join('\n', lines) + "\n");
            commands.Add(("crontab", tmp));
        }

        foreach (var (c, a) in commands)
        {
            var run = await processes.RunAsync(c, a);
            var until = DateTimeOffset.UtcNow + SessionsSchedule.LaunchdRetryFor;
            for (; DateTimeOffset.UtcNow < until && run.ExitCode != 0 && c == "launchctl" && plan.Before.Count > 0;)
            {
                await Task.Delay(1000);
                run = await processes.RunAsync(c, a);
            }

            if (run.ExitCode != 0)
            {
                ok = false;
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(c + " " + a)} → exit {run.ExitCode}[/] {Markup.Escape(run.StandardError.Trim())}");
            }
        }

        if (!ok) AnsiConsole.MarkupLine("[yellow]Wrote the files; run the failed step by hand.[/]");
        else if (plan.Watches) AnsiConsole.MarkupLine($"[green]Running[/] as a service via {scheduler}: overview every {interval.TotalMinutes:0} min and live in between, and messages once they are turned on.");
        else AnsiConsole.MarkupLine($"[green]Scheduled[/] every {interval.TotalMinutes:0} min via {scheduler}.");
        if (!plan.Watches) PrintTickOnly(hint);
        return ok ? 0 : 1;
    }

    private static void PrintTickOnly(string hint)
    {
        AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(TickOnlyNote)}[/]");
        AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(hint)}[/]");
    }
}

/// `pks brain sessions uninstall`.
public sealed class BrainSessionsUninstallCommand(SessionsRunner runner, IProcessRunner processes) : AsyncCommand<BrainSessionsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsSettings settings)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var script = SessionsSchedule.ScriptPath(runner.BrainRoot, OperatingSystem.IsWindows());
        switch (BrainDaemonService.DetectScheduler())
        {
            case DaemonScheduler.Systemd:
                foreach (var u in new[] { ".timer", ".service" })
                {
                    if (!File.Exists(SessionsSchedule.SystemdPath(home, SessionsSchedule.UnitName + u))) continue;
                    await processes.RunAsync("systemctl", $"--user disable --now {SessionsSchedule.UnitName}{u}");
                    File.Delete(SessionsSchedule.SystemdPath(home, SessionsSchedule.UnitName + u));
                }

                await processes.RunAsync("systemctl", "--user daemon-reload");
                break;
            case DaemonScheduler.Launchd:
                await processes.RunAsync("launchctl", $"bootout {SessionsSchedule.LaunchdDomain()}/{SessionsSchedule.LaunchdLabel}");
                if (File.Exists(SessionsSchedule.LaunchAgentPath(home))) File.Delete(SessionsSchedule.LaunchAgentPath(home));
                break;
            case DaemonScheduler.SchTasks:
                await processes.RunAsync("schtasks", $"/delete /tn \"{SessionsSchedule.TaskName}\" /f");
                break;
            case DaemonScheduler.Cron:
                var existing = await processes.RunAsync("crontab", "-l");
                if (existing.ExitCode == 0 && existing.StandardOutput.Contains(SessionsSchedule.CronMarker, StringComparison.Ordinal))
                {
                    var keep = existing.StandardOutput.Split('\n')
                        .Where(l => !l.Contains(SessionsSchedule.CronMarker, StringComparison.Ordinal) && !l.Contains(script, StringComparison.Ordinal));
                    var tmp = Path.Combine(Path.GetDirectoryName(script)!, "crontab.sessions.pending");
                    Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
                    await File.WriteAllTextAsync(tmp, string.Join('\n', keep).TrimEnd() + "\n");
                    await processes.RunAsync("crontab", tmp);
                }

                break;
        }

        foreach (var s in new[] { script, SessionsSchedule.WatchScriptPath(runner.BrainRoot) })
            if (File.Exists(s)) File.Delete(s);
        AnsiConsole.MarkupLine("[green]Removed from the scheduler.[/] The cache and the token stay; `forget` removes this machine's data on the server.");
        return 0;
    }
}

/// `pks brain sessions status`.
public sealed class BrainSessionsStatusCommand(SessionsRunner runner, SessionsClient client) : AsyncCommand<BrainSessionsStatusSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsStatusSettings settings)
    {
        var store = runner.Store(settings);
        var cfg = store.LoadConfig();
        var st = store.LoadStatus();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string When(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "never";
        var token = new SessionsCredentialResolver(store);
        var cred = await token.ResolveAsync(settings.Token, allowLogin: false);
        var installed = BrainDaemonService.DetectScheduler() switch
        {
            DaemonScheduler.Systemd => File.Exists(SessionsSchedule.SystemdPath(home, SessionsSchedule.UnitName + ".service")),
            DaemonScheduler.Launchd => File.Exists(SessionsSchedule.LaunchAgentPath(home)),
            _ => File.Exists(SessionsSchedule.ScriptPath(runner.BrainRoot, OperatingSystem.IsWindows())),
        };

        var t = new Table().Border(TableBorder.MinimalHeavyHead).HideHeaders();
        t.AddColumn(""); t.AddColumn("");
        t.AddRow("[grey]Machine[/]", cfg is null ? "[yellow]not connected[/]" : $"{Markup.Escape(cfg.Machine)} [grey]({Markup.Escape(cfg.Label)})[/]");
        t.AddRow("[grey]Server[/]", Markup.Escape(cfg?.Server ?? "-"));
        t.AddRow("[grey]Token[/]", cred is null ? "[yellow]none[/]" : Markup.Escape(cred.Origin));
        var oldUnit = installed && !File.Exists(SessionsSchedule.WatchScriptPath(runner.BrainRoot))
            && BrainDaemonService.DetectScheduler() is (DaemonScheduler.Systemd or DaemonScheduler.Launchd);
        t.AddRow("[grey]Schedule[/]", installed
            ? $"installed ({BrainDaemonService.DetectScheduler()}), every {Markup.Escape(cfg?.Interval ?? "5m")}"
                + (oldUnit ? " [yellow]by an older pks: run `pks brain sessions install` again for live state and messages[/]" : "")
            : "[yellow]not installed[/]");
        t.AddRow("[grey]Last tick[/]", When(st.LastTick));
        t.AddRow("[grey]Last upload[/]", When(st.LastPush));
        t.AddRow("[grey]Last error[/]", st.LastError is { Length: > 0 } e ? $"[yellow]{Markup.Escape(e)}[/]" : "-");
        t.AddRow("[grey]Sessions[/]", $"{st.Sessions} ({st.Open} open, {st.PendingSummaries} waiting for a summary)");
        t.AddRow("[grey]Cache[/]", Markup.Escape(store.Root));
        AnsiConsole.Write(t);

        if (!settings.Remote) return cfg is null ? 2 : 0;
        var endpoint = await runner.EndpointAsync(settings.Server ?? cfg?.Server ?? SessionsRunner.DefaultServer, default);
        // The sessions token is write-only; listing needs a Keycloak login.
        var login = runner.KeycloakTokens(settings, endpoint);
        try
        {
            foreach (var m in await client.ListMachinesAsync(endpoint.ApiBase, login))
                AnsiConsole.MarkupLine($"  {Markup.Escape(m.Id)} [grey]{Markup.Escape(m.Label)}[/] {m.Count} session(s), live {When(m.LiveAt ?? 0)}");
        }
        catch (Exception ex) when (ex is SessionsCredentialException or SessionsServerException or HttpRequestException)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(ex.Message)}[/]");
            return 4;
        }

        return 0;
    }
}

/// `pks brain sessions forget` — DELETE this machine on the server, clear the cursor.
public sealed class BrainSessionsForgetCommand(SessionsRunner runner, SessionsClient client) : AsyncCommand<BrainSessionsSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainSessionsSettings settings)
    {
        var store = runner.Store(settings);
        var cfg = store.LoadConfig();
        if (cfg is null)
        {
            AnsiConsole.MarkupLine("[yellow]Not connected; nothing to forget.[/]");
            return 2;
        }

        var endpoint = await runner.EndpointAsync(settings.Server ?? (cfg.Server.Length > 0 ? cfg.Server : SessionsRunner.DefaultServer), default);
        try
        {
            await client.DeleteMachineAsync(endpoint.ApiBase, cfg.Machine, runner.Tokens(store, settings, endpoint));
        }
        catch (SessionsCredentialException ex) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 3; }
        catch (Exception ex) when (ex is SessionsServerException or HttpRequestException) { AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]"); return 4; }

        store.ClearCursor();
        AnsiConsole.MarkupLine($"[green]Removed[/] {Markup.Escape(cfg.Machine)}'s sessions from the server and cleared the local cursor.");
        return 0;
    }
}
