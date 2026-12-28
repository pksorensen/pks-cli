using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using PKS.Infrastructure.Services.Brain;
using PKS.Infrastructure.Services.Brain.Asf;
using PKS.Infrastructure.Services.Brain.Wrapped;
using PKS.Infrastructure.Services.Discovery;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Brain;

public sealed class BrainWrappedSettings : BrainSettings
{
    [CommandArgument(0, "[from]")]
    [Description("First day, yyyy-MM-dd (for example 2026-01-01). Required unless --upload-only.")]
    public string From { get; set; } = "";

    [CommandArgument(1, "[to]")]
    [Description("Last day, yyyy-MM-dd, inclusive (for example 2026-12-31). Required unless --upload-only.")]
    public string To { get; set; } = "";

    [CommandOption("--upload-only <DIR>")]
    [Description("Generate nothing: upload an existing Wrapped folder (DIR/private/wrapped.json and DIR/public/wrapped.json, "
        + "whichever exist, with thumbnails from DIR/private/thumbs or DIR/thumbs, and DIR/public/thumbs). Each bundle is checked "
        + "locally first and the public one scanned for foreign names; a bundle that fails is not sent, and nothing on the "
        + "site is deleted or unpublished because of it. Never publishes. Takes no dates.")]
    public string? UploadOnly { get; set; }

    [CommandOption("-o|--out <DIR>")]
    [Description("Output folder. Defaults to ./wrapped-<year>.")]
    public string? Out { get; set; }

    [CommandOption("--upload")]
    [Description("Upload the private and public bundle to your profile. The public one stays hidden until you publish it on the site.")]
    public bool Upload { get; set; }

    [CommandOption("-e|--server <URL>")]
    [Description("Platform to upload to and to fetch the viewer from. Defaults to the brain's last endpoint, then https://agentics.dk.")]
    public string? Server { get; set; }

    [CommandOption("--no-images")]
    [Description("Make no new thumbnails. Existing ones are kept.")]
    public bool NoImages { get; set; }

    [CommandOption("-y|--yes")]
    [Description("Make the thumbnails without asking about the price.")]
    public bool Yes { get; set; }

    [CommandOption("--concurrency <N>")]
    [Description("Parallel model calls. Default 8.")]
    public int Concurrency { get; set; } = 8;

    [CommandOption("--token <TOKEN>")]
    [Description("Upload token. Otherwise PKS_BRAIN_TOKEN, then the credentials from `pks agentics init`.")]
    public string? Token { get; set; }

    [CommandOption("--no-login")]
    [Description("Never open an interactive login when uploading.")]
    public bool NoLogin { get; set; }

    /// Testing aid: only the newest N sessions. Keeps a smoke run cheap.
    [CommandOption("--limit <N>", IsHidden = true)]
    public int? Limit { get; set; }

    [CommandOption("--names <FILE>")]
    [Description("Names file to use instead of ~/.pks-cli/brain/wrapped.json (own/foreign names; the foreign patterns are what the public scan runs).")]
    public string? NamesFile { get; set; }
}

/// `pks brain wrapped <from> <to>` — a year of coding-agent sessions as a folder
/// you can open in a browser, and optionally upload to your profile.
/// Contract: agentic-live-www docs/specs/wrapped/README.md.
public sealed class BrainWrappedCommand(
    IBrainPathResolver paths,
    IWrappedModelClient model,
    WrappedViewerAssets viewer,
    WrappedUploader uploader,
    ISecretMasker masker,
    IBrainTokenResolver tokens,
    IBrainExportService export,
    IAgenticPlatformDiscovery discovery) : AsyncCommand<BrainWrappedSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BrainWrappedSettings settings)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold magenta]pks brain wrapped[/]").RuleStyle("magenta dim"));
        AnsiConsole.WriteLine();

        if (settings.UploadOnly is not null)
        {
            if (settings.From.Length > 0 || settings.To.Length > 0 || settings.Upload)
            {
                AnsiConsole.MarkupLine("[red]--upload-only takes a folder and no dates (and no --upload).[/] Example: [bold]pks brain wrapped --upload-only wrapped-2026[/]");
                return 1;
            }

            return await UploadOnlyAsync(settings);
        }

        if (!DateOnly.TryParseExact(settings.From, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !DateOnly.TryParseExact(settings.To, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
            || to < from)
        {
            AnsiConsole.MarkupLine("[red]Give two dates, yyyy-MM-dd, the first not after the second.[/] Example: [bold]pks brain wrapped 2026-01-01 2026-12-31[/]");
            return 1;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var outDir = Path.GetFullPath(settings.Out ?? Path.Combine(Directory.GetCurrentDirectory(), $"wrapped-{from.Year}"));
        var store = new WrappedNamesStore(settings.NamesFile is { Length: > 0 } nf
            ? Path.GetFullPath(nf) : WrappedNamesStore.DefaultPath(paths.GlobalRoot));
        var selector = new WrappedSelector(paths.GlobalRoot, home);

        // Names first: nothing paid happens until the user has said whose names are whose.
        WrappedNames names;
        try
        {
            if (!store.Exists)
            {
                var candidates = await SeedCandidatesAsync(selector, from, to);
                names = store.Seed(candidates);
                PrintSortNames(store, names, created: true);
                return 2;
            }

            names = store.Load();
            if (names.Unsorted.Count > 0)
            {
                PrintSortNames(store, names, created: false);
                return 2;
            }

            names.CompileForeign();
            names.CompileReplace();
        }
        catch (WrappedNamesException ex)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var ready = await model.CheckReadyAsync();
        if (ready is not null)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ready)}[/]");
            return 1;
        }

        string server;
        try
        {
            var manifest = await export.LoadManifestAsync();
            server = settings.Server ?? manifest.Endpoint ?? PushOptions.DefaultEndpoint;
        }
        catch (Exception)
        {
            server = settings.Server ?? PushOptions.DefaultEndpoint;
        }

        var interactive = AnsiConsole.Profile.Capabilities.Interactive;
        var pipeline = new WrappedPipeline(model, selector, viewer, new WrappedTextCleaner(masker, names.CompileReplace()), new WrappedWebpConverter());
        var options = new WrappedRunOptions
        {
            From = from,
            To = to,
            OutDir = outDir,
            Names = names,
            Salt = store.Salt(),
            Images = !settings.NoImages,
            Concurrency = Math.Clamp(settings.Concurrency, 1, 32),
            Limit = settings.Limit,
            ViewerServer = server,
            Generator = "pks-cli " + Version(),
            Home = home,
            ConfirmImages = (count, usd) =>
            {
                AnsiConsole.MarkupLine(
                    $"[bold]{count:N0}[/] new thumbnail(s) with {FoundryWrappedModelClient.ImageModel}, about [bold]${usd:N2}[/] "
                  + $"[grey](estimate: ${WrappedPipeline.EstimatedImagePriceUsd:N2} each)[/]");
                if (settings.Yes) return Task.FromResult(true);
                if (!interactive)
                {
                    AnsiConsole.MarkupLine("[yellow]Not asking without a terminal: building without new thumbnails. Add --yes to make them.[/]");
                    return Task.FromResult(false);
                }

                return Task.FromResult(AnsiConsole.Confirm("Make them?", defaultValue: false));
            },
        };

        WrappedRunResult result;
        try
        {
            result = await pipeline.RunAsync(options, new Progress<string>(line => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(line)}[/]")));
        }
        catch (InvalidOperationException ex)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        // Progress<T> posts asynchronously; let the last lines land before the summary.
        await Task.Delay(100);
        AnsiConsole.WriteLine();
        var t = new Table().Border(TableBorder.MinimalHeavyHead).HideHeaders();
        t.AddColumn(""); t.AddColumn("");
        t.AddRow("[grey]Sessions[/]", $"{result.Sessions:N0}  [grey]({result.NewSummaries:N0} newly summarised"
            + (result.SummaryFailures > 0 ? $", [yellow]{result.SummaryFailures} failed[/]" : "") + ")[/]");
        t.AddRow("[grey]Thumbnails[/]", $"{result.PrivateThumbs:N0}  [grey]({result.ImagesMade:N0} made now"
            + (result.ImageFailures > 0 ? $", [yellow]{result.ImageFailures} failed[/]" : "") + ")[/]");
        t.AddRow("[grey]Public[/]", result.PublicAbort is null
            ? $"{result.PublicSessions:N0} sessions, {result.PublicThumbs:N0} thumbnails  [grey]({result.Masked} masked, {result.Dropped} dropped)[/]"
            : "[red]not built[/] — see review.html");
        t.AddRow("[grey]Viewer[/]", Markup.Escape(result.ViewerOrigin));
        if (result.InputTokens + result.OutputTokens > 0)
            t.AddRow("[grey]Tokens[/]", $"{result.InputTokens:N0} in, {result.OutputTokens:N0} out");
        AnsiConsole.Write(t);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine($"Open [bold]{Markup.Escape(Path.Combine(outDir, "index.html"))}[/] in a browser.");
        if (result.PublicAbort is null)
            AnsiConsole.MarkupLine($"What visitors would see: [bold]public.html[/]. What masking changed: [bold]review.html[/].");
        else
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(result.PublicAbort)}[/]");

        if (!settings.Upload) return 0;
        return await UploadAsync(settings, server, from.Year, outDir, result.PublicAbort is null);
    }

    private async Task<int> UploadAsync(BrainWrappedSettings settings, string server, int year, string outDir, bool withPublic)
    {
        AnsiConsole.WriteLine();
        var (endpoint, caps) = await BrainConnection.ResolveAsync(discovery, server);
        var request = new BrainTokenRequest(
            settings.Token, endpoint,
            AllowInteractiveLogin: !settings.NoLogin && AnsiConsole.Profile.Capabilities.Interactive,
            OnPrompt: BrainConnection.ShowDeviceCode,
            OnAuthorizeUrl: BrainConnection.ShowAuthorizeUrl);
        var token = await tokens.ResolveAsync(request);
        if (token is null)
        {
            BrainConnection.PrintNoCredential(endpoint, request.AllowInteractiveLogin);
            return 1;
        }

        BrainConnection.PrintTarget(endpoint, caps);
        var failed = false;

        // The public build was stopped: whatever public version an earlier run put
        // on the site may name what has since been listed as foreign. Take it down
        // before anything else, and say so.
        if (!withPublic)
        {
            try
            {
                var what = await uploader.TakeDownPublicAsync(endpoint.ApiBase, token.Value, year);
                AnsiConsole.MarkupLine($"[yellow]Public version not built[/] — {Markup.Escape(what)}.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException)
            {
                AnsiConsole.MarkupLine($"[red]Could not take the older public version down: {Markup.Escape(ex.Message)}[/]");
                AnsiConsole.MarkupLine("[red]Switch it to private on the site yourself.[/]");
                failed = true;
            }
        }

        foreach (var audience in withPublic ? new[] { "private", "public" } : new[] { "private" })
        {
            try
            {
                var r = await uploader.UploadAsync(endpoint.ApiBase, token.Value, year, audience, outDir,
                    reauthenticate: async ct => (await tokens.ResolveAsync(
                        request with { AllowInteractiveLogin = false, ForceRefresh = true }, ct))?.Value);
                AnsiConsole.MarkupLine($"[green]Uploaded[/] {audience} bundle, {r.ThumbsSent}/{r.ThumbsMissing} thumbnail(s) the server lacked.");
                foreach (var f in r.Failures.Take(5)) AnsiConsole.MarkupLine($"  [yellow]{Markup.Escape(f)}[/]");
                failed |= r.Failures.Count > 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                failed = true;
            }
        }

        AnsiConsole.MarkupLine($"Your Wrapped: [bold]{Markup.Escape(endpoint.Origin)}/u/[/][grey]<handle>[/][bold]/wrapped/{year}[/]");
        AnsiConsole.MarkupLine(withPublic
            ? "[grey]A new upload never publishes: switch the public version on there.[/]"
            : "[grey]Fix the names in review.html and run again to make a public version.[/]");
        return failed ? 1 : 0;
    }

    /// `--upload-only <DIR>`: everything local (read, check, scan, find thumbnails)
    /// is done and printed before the network is touched, so a refusal never
    /// depends on the server being reachable. A refused bundle is skipped; the
    /// server's copy of it is left exactly as it is.
    private async Task<int> UploadOnlyAsync(BrainWrappedSettings settings)
    {
        var folder = Path.GetFullPath(settings.UploadOnly!);
        if (!Directory.Exists(folder))
        {
            AnsiConsole.MarkupLine($"[red]No folder at {Markup.Escape(folder)}.[/]");
            return 1;
        }

        // Read the names; never create the file or the salt here.
        IReadOnlyList<(string Name, System.Text.RegularExpressions.Regex Pattern)>? foreign = null;
        string? namesProblem = null;
        var store = new WrappedNamesStore(settings.NamesFile is { Length: > 0 } nf
            ? Path.GetFullPath(nf) : WrappedNamesStore.DefaultPath(paths.GlobalRoot));
        if (File.Exists(Path.Combine(folder, "public", "wrapped.json")))
        {
            try
            {
                if (!store.Exists) namesProblem = $"no names file at {store.Path} to scan it with (give one with --names)";
                else
                {
                    var names = store.Load();
                    if (names.Unsorted.Count > 0) namesProblem = $"{names.Unsorted.Count} name(s) in {store.Path} are still unsorted";
                    else foreign = names.CompileForeign();
                }
            }
            catch (WrappedNamesException ex)
            {
                namesProblem = ex.Message;
            }
        }

        var bundles = WrappedFolder.Inspect(folder, foreign, namesProblem);
        if (bundles.Count == 0)
        {
            AnsiConsole.MarkupLine($"[red]Neither private/wrapped.json nor public/wrapped.json in {Markup.Escape(folder)}.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine($"[grey]Folder    [/] {Markup.Escape(folder)}");
        if (foreign is not null) AnsiConsole.MarkupLine($"[grey]Names     [/] {Markup.Escape(store.Path)} [grey]({foreign.Count} foreign pattern(s))[/]");
        foreach (var b in bundles)
        {
            var where = b.ThumbDirsUsed.Count > 0
                ? string.Join(", ", b.ThumbDirsUsed.Select(d => Path.GetRelativePath(folder, d)))
                : "no thumbnail folder";
            AnsiConsole.MarkupLine($"[bold]{b.Audience}[/]  {b.Year}, {b.Sessions:N0} sessions, "
                + $"{b.ThumbsFound:N0}/{b.ThumbIds.Count:N0} thumbnails found locally [grey]({Markup.Escape(where)})[/]");
            if (b.Refused is not null)
                AnsiConsole.MarkupLine($"  [red]Not uploading {b.Audience}:[/] {Markup.Escape(b.Refused)}");
            else if (b.Audience == "public")
                AnsiConsole.MarkupLine("  [green]Foreign-name scan passed.[/]");
        }

        var refused = bundles.Any(b => b.Refused is not null);
        var toSend = bundles.Where(b => b.Refused is null).ToList();
        if (bundles.Any(b => b.Audience == "public" && b.Refused is not null))
            AnsiConsole.MarkupLine("[grey]The public version on the site, if there is one, is left as it is.[/]");
        if (toSend.Count == 0) return 1;

        AnsiConsole.WriteLine();
        string server;
        try
        {
            var manifest = await export.LoadManifestAsync();
            server = settings.Server ?? manifest.Endpoint ?? PushOptions.DefaultEndpoint;
        }
        catch (Exception)
        {
            server = settings.Server ?? PushOptions.DefaultEndpoint;
        }

        BrainEndpoint endpoint;
        ReceiverCapabilities caps;
        try
        {
            (endpoint, caps) = await BrainConnection.ResolveAsync(discovery, server);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or UriFormatException or ArgumentException)
        {
            AnsiConsole.MarkupLine($"[red]Could not reach {Markup.Escape(server)}: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var request = new BrainTokenRequest(
            settings.Token, endpoint,
            AllowInteractiveLogin: !settings.NoLogin && AnsiConsole.Profile.Capabilities.Interactive,
            OnPrompt: BrainConnection.ShowDeviceCode,
            OnAuthorizeUrl: BrainConnection.ShowAuthorizeUrl);
        var token = await tokens.ResolveAsync(request);
        if (token is null)
        {
            BrainConnection.PrintNoCredential(endpoint, request.AllowInteractiveLogin);
            return 1;
        }

        BrainConnection.PrintTarget(endpoint, caps);
        var failed = refused;
        foreach (var b in toSend)
        {
            try
            {
                var r = await uploader.UploadJsonAsync(endpoint.ApiBase, token.Value, b.Year, b.Audience, b.Json!,
                    id => WrappedUploader.ThumbFile(folder, b.Audience, id),
                    reauthenticate: async ct => (await tokens.ResolveAsync(
                        request with { AllowInteractiveLogin = false, ForceRefresh = true }, ct))?.Value);
                AnsiConsole.MarkupLine($"[green]Uploaded[/] {b.Audience} bundle, {r.ThumbsSent}/{r.ThumbsMissing} thumbnail(s) the server lacked.");
                foreach (var f in r.Failures.Take(5)) AnsiConsole.MarkupLine($"  [yellow]{Markup.Escape(f)}[/]");
                failed |= r.Failures.Count > 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                failed = true;
            }
        }

        AnsiConsole.MarkupLine($"Your Wrapped: [bold]{Markup.Escape(endpoint.Origin)}/u/[/][grey]<handle>[/][bold]/wrapped/{toSend[0].Year}[/]");
        AnsiConsole.MarkupLine("[grey]A new upload never publishes: switch the public version on there.[/]");
        return failed ? 1 : 0;
    }

    private static async Task<IEnumerable<string>> SeedCandidatesAsync(WrappedSelector selector, DateOnly from, DateOnly to)
    {
        try
        {
            var sessions = await selector.SelectAsync(from, to);
            return WrappedNamesStore.DiscoverCandidates(sessions.Select(s => s.Cwd).Append(Directory.GetCurrentDirectory())).ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static void PrintSortNames(WrappedNamesStore store, WrappedNames names, bool created)
    {
        AnsiConsole.MarkupLine(created
            ? $"[yellow]Before anything is generated, sort the names in[/] [bold]{Markup.Escape(store.Path)}[/]"
            : $"[yellow]{names.Unsorted.Count} name(s) in[/] [bold]{Markup.Escape(store.Path)}[/] [yellow]are still unsorted.[/]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("Move every name out of [bold]unsorted[/]:");
        AnsiConsole.MarkupLine("  [bold]own[/]      yours — may be named in the public version");
        AnsiConsole.MarkupLine("  [bold]foreign[/]  customers, their projects, people, partners — always removed;");
        AnsiConsole.MarkupLine("           [grey]{ \"name\": \"…\", \"pattern\": \"regex, case-insensitive\" }[/]");
        AnsiConsole.MarkupLine("           [grey]The found names are folder names. Give each foreign one a pattern for how it is[/]");
        AnsiConsole.MarkupLine("           [grey]written in text too (e.g. with æ/ø/å, or as two words); without one, only the[/]");
        AnsiConsole.MarkupLine("           [grey]name itself is matched, with -, _ or a space between its parts.[/]");
        if (names.Unsorted.Count > 0)
            AnsiConsole.MarkupLine($"[grey]Found:[/] {Markup.Escape(string.Join(", ", names.Unsorted.Take(40)))}{(names.Unsorted.Count > 40 ? " …" : "")}");
        else
            AnsiConsole.MarkupLine("[grey]No folder names were found to suggest. Add any names you know of, then leave unsorted empty.[/]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("Then run the same command again.");
    }

    private static string Version() =>
        typeof(BrainWrappedCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(BrainWrappedCommand).Assembly.GetName().Version?.ToString() ?? "dev";
}
