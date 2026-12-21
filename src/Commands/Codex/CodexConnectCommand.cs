using System.ComponentModel;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.Agent.Setup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Codex;

public sealed class CodexConnectSettings : CodexBranchSettings
{
    [CommandArgument(0, "[url]")]
    [Description("The platform to connect to, e.g. agentics.dk or http://localhost:3000")]
    public string? Url { get; set; }

    [CommandOption("--use <ID>")]
    [Description("Pick this profile without prompting (for scripts and re-runs)")]
    public string? Use { get; set; }

    [CommandOption("--all")]
    [Description("Re-run every source already connected on this machine")]
    public bool All { get; set; }

    [CommandOption("--prune")]
    [Description("Kept for scripts. Withdrawn profiles are now always removed")]
    public bool Prune { get; set; }

    [CommandOption("--login")]
    [Description("Force a fresh browser sign-in instead of reusing a cached token")]
    public bool ForceLogin { get; set; }

    [CommandOption("--activate")]
    [Description("Also make the chosen profile what a bare `codex` gets (see the note it prints)")]
    public bool Activate { get; set; }

    [CommandOption("--trust <ORIGIN>")]
    [Description("Agree to an origin that gets your sign-in or a key, without being asked. Can be repeated")]
    public string[]? Trust { get; set; }

    [CommandOption("--key-from-env <NAME>")]
    [Description("The variable that holds the key, for a profile whose platform hands out none")]
    public string? KeyFromEnv { get; set; }
}

/// <summary>
/// <c>pks codex connect &lt;url&gt;</c> — discover a platform, sign in, pick a profile, write it.
///
/// <para>
/// <b>This is the update path too.</b> There is no separate refresh command, because a second
/// command is a second thing to remember and the work is identical: fetch, diff by name, rewrite.
/// Re-running is how a reader picks up a project that was added or a marketplace that was enabled.
/// </para>
///
/// <para>
/// Every successful run also takes away what the platform has withdrawn, an empty list included. A
/// run that could not read the list changes nothing.
/// </para>
///
/// <para>
/// Protocol: ASP v1, <c>docs/specs/agent-setup/</c> in the agentic-live-www workspace.
/// </para>
/// </summary>
[Description("Configure Codex from a platform that speaks the Agent Setup Protocol")]
public sealed class CodexConnectCommand(IAgentSetupClient client, PlatformLoginStore logins, IAnsiConsole console)
    : AsyncCommand<CodexConnectSettings>
{
    private readonly CodexProfileFlow _flow = new(client, logins, console);

    public override async Task<int> ExecuteAsync(CommandContext context, CodexConnectSettings settings)
    {
        var ledger = CodexProfileLedger.Load();

        var origins = settings.All
            ? ledger.Sources.Select(s => s.Value.Url ?? s.Key).ToList()
            : settings.Url is { Length: > 0 } ? [settings.Url] : [];

        if (origins.Count == 0)
        {
            if (settings.All)
            {
                console.MarkupLine("[yellow]No platforms connected yet.[/]");
                console.MarkupLine("[dim]Connect one with [bold]pks codex connect agentics.dk[/].[/]");

                return 0;
            }

            console.MarkupLine("[red]Which platform?[/] e.g. [bold]pks codex connect agentics.dk[/]");

            return 1;
        }

        var failures = 0;
        foreach (var origin in origins)
        {
            // One platform failing must not cost the others. Name it, carry on.
            int code;
            bool wrote;
            try
            {
                (code, wrote) = await ConnectOneAsync(origin, settings, ledger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing known gets here. Files may have been written before it, and the ledger is
                // the only record of whose they are.
                _flow.Error($"{origin}: {ex.Message}");
                (code, wrote) = (1, ledger.Sources.Count > 0);
            }

            if (code != 0) failures++;

            // Only persist when something changed. A run that failed at discovery — offline, wrong
            // URL, platform down — has nothing to record, and saving anyway is how an unparseable
            // ledger becomes an empty one: Load() returns empty, the run fails, and Save() writes
            // that emptiness back over the real thing. And per platform, so that stopping at the
            // second one does not leave the first one's files without an owner.
            if (wrote) ledger.Save();
        }

        return failures == 0 ? 0 : 1;
    }

    private async Task<(int Code, bool Wrote)> ConnectOneAsync(
        string url, CodexConnectSettings settings, CodexProfileLedger ledger)
    {
        var answers = CodexProfileFlow.Answers.From(settings.Trust, settings.Model, settings.KeyFromEnv);
        console.MarkupLine($"[dim]Looking for agent-setup on[/] [bold]{Markup.Escape(url)}[/][dim]…[/]");

        var disco = await client.DiscoverAsync(url);
        if (!disco.Ok)
        {
            _flow.Error(disco.Error ?? "Discovery failed.");

            return (1, false);
        }

        _flow.Warn(disco.Warnings);
        if (disco.Document!.PublishesProvider == false)
            console.MarkupLine(
                "[dim]This platform configures context (MCP servers, marketplaces, model policy) " +
                "and not the model — your own Codex model login is left alone.[/]");

        var origin = disco.ProfilesOrigin!;
        if (!_flow.ConfirmPlatform(disco, known: ledger.Sources.ContainsKey(origin), answers)) return (1, false);

        var result = await client.ProfilesAsync(disco, "codex", settings.ForceLogin, _flow.Callbacks);
        if (!result.Ok)
        {
            // Nothing is taken away here: a list that could not be read says nothing about what is in it.
            _flow.Error(result.Error ?? "Could not read profiles.");

            return (1, false);
        }

        _flow.Warn(result.Warnings);

        try
        {
            return await ApplyAsync(disco, result, settings, answers, ledger);
        }
        finally
        {
            _flow.ForgetIfNothingIsLeft(origin, ledger);
        }
    }

    private async Task<(int Code, bool Wrote)> ApplyAsync(
        AgentSetupDiscovery disco, AgentSetupProfilesResult result, CodexConnectSettings settings,
        CodexProfileFlow.Answers answers, CodexProfileLedger ledger)
    {
        var origin = disco.ProfilesOrigin!;
        var changed = false;
        if (CodexProfileWriter.AdoptOrigin(disco.Origin, origin, ledger) is { } old)
        {
            logins.Forget(old);
            changed = true;
        }

        var hadProfiles = ledger.Sources.TryGetValue(origin, out var before) && before.Profiles.Count > 0;
        changed |= _flow.Withdraw(result, ledger);

        var list = result.List!;
        var staleHere = 0;
        foreach (var skipped in list.Skipped)
        {
            var isHere = skipped.Id is not null && ledger.Sources.GetValueOrDefault(origin)?.Profiles.ContainsKey(skipped.Id) == true;
            if (isHere) staleHere++;
            console.MarkupLine(
                $"[yellow]Skipped the profile {Markup.Escape(skipped.Name)}: {Markup.Escape(skipped.Reason)}"
                + (isHere ? " What is on this machine for it stays as it was." : "") + "[/]");
        }

        if (list.Skipped.Any(s => s.Id is null) && hadProfiles)
            _flow.Dim("One of them has no id I can read, so I cannot tell whether anything was withdrawn, and I removed nothing.");

        if (list.Profiles.Count == 0)
        {
            console.MarkupLine($"[yellow]{Markup.Escape(origin)} published no profiles for you{(list.Skipped.Count > 0 ? " that I can use" : "")}.[/]");

            return (list.Skipped.Count > 0 ? 1 : 0, changed);
        }

        var who = list.Subject?.Handle ?? list.Subject?.DisplayName;
        console.MarkupLine(
            $"[green]Signed in[/]{(who is null ? "" : $" as [bold]{Markup.Escape(who)}[/]")}" +
            $" [dim]({list.Profiles.Count} profile(s) available)[/]");

        // Already-connected profiles are REFRESHED, not re-chosen. A re-run is an update, and a
        // reader who connected three projects expects all three to pick up a new marketplace —
        // not to be asked again and have the other two go stale.
        var connected = ledger.Sources.TryGetValue(origin, out var ledgered)
            ? new Dictionary<string, CodexLedgerProfile>(ledgered.Profiles, StringComparer.Ordinal)
            : [];

        var toApply = settings.Use is null or ""
            ? list.Profiles.Where(p => connected.ContainsKey(p.Id)).ToList()
            : [];

        if (toApply.Count > 0)
        {
            console.MarkupLine(
                $"[dim]Refreshing {toApply.Count} already-connected profile(s). " +
                "Add [bold]--use <id>[/] to connect another.[/]");
        }
        else if (settings.Use is null or "" && hadProfiles)
        {
            // This was a refresh of profiles that are gone. Another one is another project, and
            // connecting it can make a key, so that is for the person to say.
            console.MarkupLine($"[yellow]None of your connected profiles from {Markup.Escape(origin)} could be refreshed.[/]");
            console.MarkupLine($"[dim]To connect another, add [bold]--use <id>[/]. Available: {Markup.Escape(string.Join(", ", list.Profiles.Select(p => p.Id)))}[/]");

            return (staleHere > 0 ? 1 : 0, changed);
        }
        else
        {
            if (settings.Use is { Length: > 0 } wanted && CodexProfileFlow.SkippedAs(result, wanted) is not null)
            {
                _flow.Error($"'{wanted}' is there, but I cannot use it. The reason is above.");

                return (1, changed);
            }

            if (ChooseProfile(list, settings.Use) is not { } chosen) return (1, changed);
            toApply = [chosen];
        }

        if (settings.KeyFromEnv is not null && toApply.Count > 1)
        {
            _flow.Error("--key-from-env is for one profile. Name it with --use <id>.");

            return (1, changed);
        }

        var ready = new List<CodexProfileFlow.Ready>();
        var applied = new List<CodexApplyResult>();
        var withoutKey = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in toApply)
        {
            if (settings.Activate && AspCredentialPlan.For(profile).Label is not null)
            {
                _flow.Error($"'{profile.Id}' needs a key, and a bare `codex` has none. Leave out --activate and start it with `pks codex open`.");
                continue;
            }

            if (_flow.Prepare(profile, origin, connected.GetValueOrDefault(profile.Id), answers) is { } settled) ready.Add(settled);
        }

        foreach (var settled in ready)
        {
            // A connect is the person asking for a new start, so a key from before is not used
            // again. A new one is fetched here for one profile only: making a key for each of ten
            // is not what a refresh is for, and the others get theirs when they are opened.
            DateTimeOffset? expires = null;
            var fetches = settled.Profile.Credential is not null && settled.Plan.Label is not null;
            if (fetches) logins.DeleteCredential(origin, settled.Profile.Id);
            if (fetches && toApply.Count == 1)
            {
                if (await _flow.FetchKeyAsync(disco, result, settled.Profile, ledger) is not { } key) return (1, true);
                expires = key.ExpiresAt;
            }

            var written = _flow.Write(disco, result, settled, settings.Activate, ledger, expires);
            applied.Add(written);
            if (fetches && toApply.Count > 1) withoutKey.Add(written.Namespace);
            changed = true;
            if (expires is { } at) _flow.TellExpiry(at);
        }

        if (applied.Count == 0) return (1, changed);

        console.WriteLine();
        foreach (var one in applied)
        {
            if (withoutKey.Contains(one.Namespace))
            {
                console.MarkupLine($"[green]Updated.[/] Its key is fetched when you run [bold]pks codex open {Markup.Escape(one.Namespace)}[/]");
                continue;
            }

            var how = ledger.FindByNamespace(one.Namespace)?.NeedsCredential == true ? "pks codex open" : "codex -p";
            console.MarkupLine($"[green]Ready.[/] Use it with [bold]{how} {Markup.Escape(one.Namespace)}[/]");
        }

        // Codex authenticates each HTTP MCP server itself, on first use, and the reader has to
        // complete that once per server. Saying so here is the difference between "it works" and
        // "the tools are missing and I cannot see why".
        if (applied.LastOrDefault(a => a.SignInServers.Count > 0) is { } last)
        {
            console.MarkupLine(
                $"[dim]Each server without a key signs in on its own the first time. To do it now:[/] " +
                $"[bold]codex -p {Markup.Escape(last.Namespace)} mcp login {Markup.Escape(last.SignInServers[0])}[/]");
        }

        if (!settings.Activate)
            console.MarkupLine(
                "[dim]A bare [bold]codex[/] is untouched. [bold]pks codex use[/] changes that — " +
                "it also means this profile's servers appear under every other [bold]-p[/], " +
                "because Codex merges the base config into all of them.[/]");

        return (applied.Count == toApply.Count && (staleHere == 0 || settings.Use is { Length: > 0 }) ? 0 : 1, changed);
    }

    /// <summary>
    /// The picker. Preselects the platform's <c>default</c>, and skips the prompt when
    /// <c>--use</c> names a profile or there is only one.
    /// </summary>
    internal AspProfile? ChooseProfile(AspProfileList list, string? requested)
    {
        if (requested is { Length: > 0 })
        {
            var match = list.Profiles.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))
                ?? list.Profiles.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                console.MarkupLine($"[red]No profile '{Markup.Escape(requested)}' here.[/]");
                console.MarkupLine($"[dim]Available: {Markup.Escape(string.Join(", ", list.Profiles.Select(p => p.Id)))}[/]");

                return null;
            }

            return match;
        }

        if (list.Profiles.Count == 1) return list.Profiles[0];

        // Non-interactive: a prompt with nobody to answer it hangs a script forever.
        if (!console.Profile.Capabilities.Interactive)
        {
            // The platform's own default, or nothing. The first one in a list is not a choice
            // anybody made, and it can be somebody's wrong project.
            var fallback = list.Profiles.FirstOrDefault(p => string.Equals(p.Id, list.Default, StringComparison.OrdinalIgnoreCase));
            if (fallback is null)
            {
                console.MarkupLine("[red]There are several profiles and nobody to ask.[/] Pass [bold]--use <id>[/].");
                console.MarkupLine($"[dim]Available: {Markup.Escape(string.Join(", ", list.Profiles.Select(p => p.Id)))}[/]");

                return null;
            }

            console.MarkupLine(
                $"[yellow]Not a terminal, so taking the default:[/] [bold]{Markup.Escape(fallback.Id)}[/] " +
                "[dim](pass --use <id> to be explicit)[/]");

            return fallback;
        }

        var choices = BuildPickerChoices(list);
        var prompt = new SelectionPrompt<string> { Title = "Which profile?", PageSize = 15 };
        foreach (var (group, labels) in choices.Groups) prompt.AddChoiceGroup(group, labels);

        return choices.ByLabel[console.Prompt(prompt)];
    }

    /// <summary>
    /// Everything about the picker except the prompt itself: the grouping, the ordering, the
    /// "(default)" marker and the label-to-profile map.
    ///
    /// <para>
    /// Separate from <see cref="ChooseProfile"/> because a <c>SelectionPrompt</c> drives a live
    /// render loop that cannot be fed from a test console, and the decisions worth testing are
    /// all here rather than in Spectre.
    /// </para>
    /// </summary>
    internal static (List<(string Group, List<string> Labels)> Groups, Dictionary<string, AspProfile> ByLabel)
        BuildPickerChoices(AspProfileList list)
    {
        var byLabel = new Dictionary<string, AspProfile>(StringComparer.Ordinal);
        var groups = new List<(string, List<string>)>();

        foreach (var group in list.Profiles
                     .GroupBy(p => p.Group ?? "other")
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var labels = new List<string>();
            foreach (var profile in group.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                var isDefault = string.Equals(profile.Id, list.Default, StringComparison.OrdinalIgnoreCase);
                var label = $"{profile.DisplayName ?? profile.Id}{(isDefault ? " (default)" : "")}";

                // Two projects may legitimately share a display name across owners, and a
                // SelectionPrompt keyed by string would then map both rows to one profile.
                while (byLabel.ContainsKey(label)) label += " ";

                byLabel[label] = profile;
                labels.Add(label);
            }

            groups.Add((group.Key, labels));
        }

        return (groups, byLabel);
    }
}
