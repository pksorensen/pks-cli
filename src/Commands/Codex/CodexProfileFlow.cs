using System.Globalization;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;

namespace PKS.Commands.Codex;

/// <summary>
/// The steps <c>pks codex connect</c> and <c>pks codex open</c> share, and everything they ask the
/// person. Each step that fails has said why before it returns.
/// </summary>
internal sealed class CodexProfileFlow(IAgentSetupClient client, PlatformLoginStore logins, IAnsiConsole console)
{
    /// <summary>What the person has already said on the command line.</summary>
    internal sealed record Answers(IReadOnlyCollection<string> Trusted, string? Model, string? KeyFromEnv)
    {
        public static Answers From(string[]? trust, string? model, string? keyFromEnv) => new(
            (trust ?? []).Select(t => AiPlatformUrl.Canonicalize(t.Contains("://", StringComparison.Ordinal) ? t : "https://" + t) ?? t)
                .ToHashSet(StringComparer.Ordinal),
            model, keyFromEnv);
    }

    /// <param name="NewKey">A value the person just gave. Stored when the profile is written.</param>
    internal sealed record Ready(AspProfile Profile, AspCredentialPlan Plan, string? Model, SecretValue NewKey);

    private bool Interactive => console.Profile.Capabilities.Interactive;

    public AgentSetupCallbacks Callbacks => new(
        signIn =>
        {
            console.MarkupLine($"[dim]Signing in at[/] [bold]{Markup.Escape(signIn.Host)}[/][dim], "
                               + (signIn.Scopes.Count == 0
                                   ? "which decides what access to give: the platform names none.[/]"
                                   : "which will be asked for:[/] " + Markup.Escape(string.Join(", ", signIn.Scopes))));
            // A hostile platform can send the browser to a genuine page with a sign-in of its own waiting
            // there. Nothing in this flow can see that; the person can.
            console.MarkupLine("[yellow]No page should ask you to enter or confirm a device code. If one does, close it.[/]");
            console.MarkupLine("[dim]Opening your browser. If it does not open:[/]");
            // Past the console's own line breaking: a link that is cut at the edge of the window opens
            // something else, and this is the only way in for whoever has no browser here.
            console.Profile.Out.Writer.WriteLine(signIn.AuthorizeUrl);
        },
        notice => console.MarkupLine($"[dim]{Markup.Escape(notice)}[/]"));

    public void Error(string message) => console.MarkupLine($"[red]{Markup.Escape(message)}[/]");

    public void Dim(string message) => console.MarkupLine($"[dim]{Markup.Escape(message)}[/]");

    public void Warn(IEnumerable<string> warnings)
    {
        foreach (var warning in warnings.Distinct()) console.MarkupLine($"[yellow]{Markup.Escape(warning)}[/]");
    }

    /// <summary>
    /// Says where the sign-in goes, before anything is sent there. When that is not the address the
    /// person typed, they have to agree: whoever runs that address has chosen another one for them.
    /// </summary>
    public bool ConfirmPlatform(AgentSetupDiscovery disco, bool known, Answers answers)
    {
        var origin = disco.ProfilesOrigin!;
        if (known) return true;

        console.MarkupLine($"[dim]Your profiles come from[/] [bold]{Markup.Escape(origin)}[/][dim], and your sign-in goes there.[/]");
        if (string.Equals(AiPlatformUrl.Canonicalize(disco.Origin), origin, StringComparison.Ordinal)) return true;

        return Agree($"That is not {disco.Origin}, which you typed. Go on?", [origin], answers);
    }

    /// <summary>
    /// Everything that has to be settled before a profile is written: a model, a key where the
    /// platform hands out none, and who else gets the key.
    /// </summary>
    public Ready? Prepare(AspProfile profile, string origin, CodexLedgerProfile? connected, Answers answers)
    {
        var plan = AspCredentialPlan.For(profile);
        if (plan.Problem is { } problem)
        {
            Error($"I cannot use the profile '{profile.Id}': {problem}.");

            return null;
        }

        if (!ChooseModel(profile, connected, answers, out var model)) return null;
        if (plan.Label is null) return new Ready(profile, plan, model, SecretValue.None);

        var agreed = connected?.CredentialOrigins ?? [];
        var others = CodexProfileApplier.OtherOriginsGettingTheCredential(profile, origin);
        if (others.Except(agreed).Any())
        {
            console.MarkupLine($"[bold]{Markup.Escape(profile.Id)}[/] sends its key to more than {Markup.Escape(origin)}:");
            foreach (var other in others) console.MarkupLine($"  {Markup.Escape(other)}");
            if (!Agree("Is that right?", others.Except(agreed).ToList(), answers)) return null;
        }

        if (profile.Credential is not null) return new Ready(profile, plan, model, SecretValue.None);

        // The platform says that a key is needed and has none to give.
        var key = SecretValue.None;
        if (answers.KeyFromEnv is { Length: > 0 } variable)
        {
            key = SecretValue.From(Environment.GetEnvironmentVariable(variable)?.Trim());
            if (key is { HasValue: false } or { Length: 0 })
            {
                Error($"The variable {variable} is empty.");

                return null;
            }
        }
        else if (!logins.FindSupplied(origin, profile.Id).HasValue)
        {
            if (!Interactive)
            {
                Error($"'{profile.Id}' needs a key called {plan.Label}, and {origin} does not hand one out. "
                      + "Pass --key-from-env <NAME> with the name of a variable that has it.");

                return null;
            }

            key = SecretValue.From(console.Prompt(new TextPrompt<string>(
                Markup.Escape($"'{profile.Id}' needs a key called {plan.Label}. Paste it:")).Secret()).Trim());
        }

        return new Ready(profile, plan, model, key);
    }

    /// <summary>
    /// The model for the profile's own endpoint, or null for the profile's default. What the person
    /// chose wins, as long as the profile allows it.
    /// </summary>
    private bool ChooseModel(AspProfile profile, CodexLedgerProfile? connected, Answers answers, out string? model)
    {
        model = null;
        if (profile.Provider is null)
        {
            if (answers.Model is not null)
                Warn([$"'{profile.Id}' has no model endpoint, so --model changes nothing there. Codex uses your own model."]);

            return true;
        }

        var byDefault = profile.Model?.Default;
        model = answers.Model ?? connected?.ChosenModel;

        // Chosen in an earlier run and no longer on offer. That is no reason to stop when there is a default.
        if (answers.Model is null && model is not null && byDefault is not null
            && profile.Model?.Allow is { Count: > 0 } offered && !offered.Contains(model))
        {
            Warn([$"'{profile.Id}' no longer allows the model {model}, so it uses its default, {byDefault}."]);
            model = null;
        }

        if (model == byDefault) model = null;
        if (model is null && byDefault is not null) return true;

        if (model is null)
        {
            Error($"'{profile.Id}' has a model endpoint and names no model. Pass --model <name> to choose one."
                  + (profile.Model?.Allow is { Count: > 0 } allow ? $" It allows: {string.Join(", ", allow)}." : ""));

            return false;
        }

        if (!AspDocumentReader.IsModelName(model))
        {
            Error($"'{model}' is not a model name.");

            return false;
        }

        if (profile.Model?.Allow is { Count: > 0 } allowed && !allowed.Contains(model))
        {
            Error($"'{profile.Id}' does not allow the model {model}. It allows: {string.Join(", ", allowed)}.");

            return false;
        }

        return true;
    }

    private bool Agree(string question, IReadOnlyList<string> origins, Answers answers)
    {
        var missing = origins.Where(o => !answers.Trusted.Contains(o)).ToList();
        if (missing.Count == 0) return true;

        if (Interactive) return console.Prompt(new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = false });

        Error("There is nobody to ask, so I stop here. To agree, pass " + string.Join(" ", missing.Select(o => $"--trust {o}")));

        return false;
    }

    /// <summary>
    /// Gets a key from the platform. Null when there is none, and then nothing may be written or
    /// started: running without it would fail on the first call, or fall back to another account.
    /// </summary>
    /// <param name="ledger">Changed when the profile turns out to be withdrawn.</param>
    public async Task<AspCredentialResult?> FetchKeyAsync(
        AgentSetupDiscovery disco, AgentSetupProfilesResult profiles, AspProfile profile, CodexProfileLedger ledger)
    {
        console.MarkupLine($"[dim]Asking {Markup.Escape(profiles.ProfilesOrigin!)} for a key. That can take a minute…[/]");
        var result = await client.CredentialAsync(profiles, profile, Callbacks);
        if (result.Status == AspCredentialStatus.Ready) return result;

        Error(result.Error ?? "The platform gave no key.");

        // 404 is also what a withdrawn profile looks like, and only the list can tell.
        if (result.Status == AspCredentialStatus.NotFound
            && await client.ProfilesAsync(disco, "codex", forceLogin: false, Callbacks) is { Ok: true } again)
        {
            Withdraw(again, ledger);
            if (again.List!.Profiles.All(p => p.Id != profile.Id) && SkippedAs(again, profile.Id) is null) Error($"{profiles.ProfilesOrigin} has withdrawn '{profile.Id}'.");
        }

        return null;
    }

    /// <summary>Takes away what the platform no longer publishes for this person. True when something went.</summary>
    public bool Withdraw(AgentSetupProfilesResult profiles, CodexProfileLedger ledger)
    {
        var origin = profiles.ProfilesOrigin!;
        var list = profiles.List!;

        // An entry that cannot be read may be any of the profiles here, so nothing is known to be gone.
        if (list.Skipped.Any(s => s.Id is null)) return false;

        var published = list.Profiles.Select(p => p.Id).Concat(list.Skipped.Select(s => s.Id!)).ToHashSet(StringComparer.Ordinal);
        var removed = CodexProfileWriter.Prune(origin, published, ledger);
        foreach (var (id, ns) in removed)
        {
            logins.DeleteCredential(origin, id);
            console.MarkupLine($"[yellow]{Markup.Escape(origin)} no longer offers[/] [bold]{Markup.Escape(ns)}[/][yellow], so I removed it from this machine.[/]");
        }

        if (removed.Count > 0) _withdrew.Add(origin);

        return removed.Count > 0;
    }

    private readonly HashSet<string> _withdrew = new(StringComparer.Ordinal);

    /// <summary>
    /// Deletes the sign-in of a platform whose last profile here was withdrawn. Nothing uses it any
    /// more, and with no profile left there is nothing to name to <c>pks codex remove</c>. Call it
    /// when the command is done with the platform.
    /// </summary>
    public void ForgetIfNothingIsLeft(string origin, CodexProfileLedger ledger)
    {
        if (!_withdrew.Contains(origin) || ledger.Sources.ContainsKey(origin)) return;

        logins.Forget(origin);
        Dim($"That was the last profile from {origin} here, so I deleted your sign-in for it as well.");
    }

    /// <summary>Why the profile is on the list and still cannot be used, or null when it is not one of those.</summary>
    public static string? SkippedAs(AgentSetupProfilesResult profiles, string id)
        => profiles.List!.Skipped.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal))?.Reason;

    /// <summary>Writes a profile whose questions have been answered, and prints what was done.</summary>
    public CodexApplyResult Write(
        AgentSetupDiscovery disco, AgentSetupProfilesResult profiles, Ready ready, bool activate, CodexProfileLedger ledger,
        DateTimeOffset? expiresAt)
    {
        var origin = profiles.ProfilesOrigin!;
        if (ready.NewKey.HasValue) logins.SaveSupplied(origin, ready.Profile.Id, ready.NewKey, DateTimeOffset.UtcNow);

        var source = profiles.List!.Source!;
        var applied = CodexProfileWriter.Apply(
            new CodexApplyRequest(
                Origin: origin,
                SourceId: source.Id,
                SourceDisplayName: source.DisplayName,
                Issuer: profiles.Issuer,
                ClientId: profiles.ClientId,
                Profile: ready.Profile,
                MakeActive: activate,
                Url: AiPlatformUrl.Canonicalize(disco.Origin),
                HasValue: ready.NewKey.HasValue || logins.FindSupplied(origin, ready.Profile.Id).HasValue,
                Model: ready.Model),
            ledger);

        ledger.Sources[origin].Profiles[ready.Profile.Id].CredentialExpiresAt = expiresAt;
        foreach (var note in applied.Notes) Dim(note);

        return applied;
    }

    /// <summary>A running Codex keeps the key it was started with, so the time it ends is the person's to know.</summary>
    public void TellExpiry(DateTimeOffset expires)
        => Dim($"The key works until {expires.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}. "
               + "A Codex that is still running then has to be started again.");
}
