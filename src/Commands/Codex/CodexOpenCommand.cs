using System.ComponentModel;
using PKS.Infrastructure.Services.Agent.Codex;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Security;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Codex;

/// <summary>
/// <c>pks codex open &lt;profile&gt;</c> — <c>codex -p &lt;profile&gt;</c>, with the profile's key.
///
/// <para>
/// A profile's files name a variable and never hold a value, so something has to set it. That is all
/// this does: a stored key when it has enough time left, otherwise a new one, given to that one
/// process. When there is no key nothing is started, because Codex would then fail on its first call
/// or use an account of the person's own.
/// </para>
/// </summary>
[Description("Start Codex with a connected profile, and with its key when it needs one")]
public sealed class CodexOpenCommand(
    IAgentSetupClient client, PlatformLoginStore logins, ICodexLauncher launcher, IAnsiConsole console)
    : AsyncCommand<CodexOpenCommand.Settings>
{
    public sealed class Settings : CodexBranchSettings
    {
        [CommandArgument(0, "<profile>")]
        [Description("The profile, as `pks codex profiles` shows it. What follows `--` goes to codex")]
        public string Profile { get; set; } = string.Empty;

        [CommandOption("--trust <ORIGIN>")]
        [Description("Agree to an origin that gets the key, without being asked. Can be repeated")]
        public string[]? Trust { get; set; }
    }

    private readonly CodexProfileFlow _flow = new(client, logins, console);

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) => OpenAsync(settings, context.Remaining.Raw);

    internal async Task<int> OpenAsync(Settings settings, IReadOnlyList<string> arguments)
    {
        var ledger = CodexProfileLedger.Load();
        var named = ledger.AllNamed(settings.Profile);
        if (named.Count > 1)
        {
            _flow.Error(CodexProfileWriter.SharedName(settings.Profile, named.Select(r => r.Source.Url ?? r.Origin).ToList()));

            return 1;
        }

        var (origin, source, entry) = named.FirstOrDefault();
        if (entry is null)
        {
            _flow.Error($"No connected profile called '{settings.Profile}'.");
            _flow.Dim("`pks codex profiles` lists them.");

            return 1;
        }

        var id = entry.Id;
        var now = DateTimeOffset.UtcNow;
        var variable = CodexProfileApplier.EnvVarFor(origin, id);

        // Usable as it is on disk: written by this version, not changed around since.
        var current = entry.NeedsCredential is { } needs
            && (!needs || entry.CredentialEnvVar == variable)
            && File.Exists(Path.Combine(CodexProfileWriter.CodexHome(), entry.LayerFile ?? ""))
            && CodexProfileWriter.Conflicts(entry, ledger).Count == 0;
        var (value, expires) = current ? Stored(origin, id, now) : (SecretValue.None, null);
        var canStart = current && (entry.NeedsCredential == false || value.HasValue);

        // Another model than the one in the file has to be checked against the profile and written.
        var otherModel = settings.Model is { } wanted && wanted != entry.ChosenModel;
        if (canStart && !otherModel && !(entry.RefreshAfter <= now)) return await StartAsync(entry, variable, value, expires, arguments);

        // ---- ask the platform ----

        var url = source.Url ?? origin;
        var disco = await client.DiscoverAsync(url);
        if (!disco.Ok)
        {
            _flow.Error(disco.Error ?? "Discovery failed.");

            return canStart && disco.Unreachable ? await StartAnywayAsync() : 1;
        }

        if (disco.ProfilesOrigin != origin)
        {
            _flow.Error($"The profiles of {url} are now on {disco.ProfilesOrigin}, not {origin}. Run `pks codex connect {url}` to agree to that.");

            return 1;
        }

        _flow.Warn(disco.Warnings);
        var result = await client.ProfilesAsync(disco, "codex", forceLogin: false, _flow.Callbacks);
        if (!result.Ok)
        {
            _flow.Error(result.Error ?? "Could not read profiles.");

            return canStart && result.Unreachable ? await StartAnywayAsync() : 1;
        }

        _flow.Warn(result.Warnings);
        if (_flow.Withdraw(result, ledger)) ledger.Save();
        _flow.ForgetIfNothingIsLeft(origin, ledger);
        if (CodexProfileFlow.SkippedAs(result, id) is { } reason)
        {
            _flow.Error($"{origin} still publishes '{id}', but I cannot use it: {reason} Nothing was started, and what is on this machine stays as it was.");

            return 1;
        }

        if (result.List!.Profiles.FirstOrDefault(p => p.Id == id) is not { } profile)
        {
            _flow.Error(result.List!.Skipped.Any(s => s.Id is null)
                ? $"I do not find '{id}' on the list from {origin}, and one entry there has no id I can read. Nothing was started or removed."
                : $"'{settings.Profile}' has been withdrawn, so there is nothing to start.");

            return 1;
        }

        var answers = CodexProfileFlow.Answers.From(settings.Trust, settings.Model, keyFromEnv: null);
        if (_flow.Prepare(profile, origin, entry, answers) is not { } ready) return 1;

        if (ready.Plan.Label is not null && profile.Credential is not null)
        {
            (value, expires) = logins.FindCredential(origin, id, now) is { } kept ? (kept.Value, kept.ExpiresAt) : (SecretValue.None, null);
            if (!value.HasValue)
            {
                if (await _flow.FetchKeyAsync(disco, result, profile, ledger) is not { } fetched)
                {
                    ledger.Save();
                    _flow.ForgetIfNothingIsLeft(origin, ledger);

                    return 1;
                }

                (value, expires) = (fetched.Value, fetched.ExpiresAt);
            }
        }

        _flow.Write(disco, result, ready, activate: false, ledger, expires);
        ledger.Save();
        entry = ledger.Sources[origin].Profiles[id];
        if (ready.Plan.Label is not null && profile.Credential is null) value = logins.FindSupplied(origin, id);

        return await StartAsync(entry, variable, value, expires, arguments);

        Task<int> StartAnywayAsync()
        {
            _flow.Dim("Starting with what is already on this machine." + (otherModel ? " That is not with the model you asked for." : ""));

            return StartAsync(entry, variable, value, expires, arguments);
        }
    }

    private (SecretValue Value, DateTimeOffset? Expires) Stored(string origin, string id, DateTimeOffset now)
        => logins.FindCredential(origin, id, now) is { } fetched
            ? (fetched.Value, fetched.ExpiresAt)
            : (logins.FindSupplied(origin, id), null);

    private async Task<int> StartAsync(
        CodexLedgerProfile entry, string variable, SecretValue value, DateTimeOffset? expires, IReadOnlyList<string> arguments)
    {
        if (entry.NeedsCredential == true && !value.HasValue)
        {
            _flow.Error($"There is no key for {entry.Namespace}, so I start nothing.");

            return 1;
        }

        if (expires is { } at) _flow.TellExpiry(at);

        var launched = await launcher.LaunchAsync(entry.Namespace, arguments, entry.NeedsCredential == true ? variable : null, value);
        if (launched.Problem is null) return launched.ExitCode;

        _flow.Error(launched.Problem);

        return 127;
    }
}
