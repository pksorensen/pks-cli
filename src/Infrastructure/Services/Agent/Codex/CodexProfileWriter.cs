using System.Text;
using PKS.Infrastructure.Services.Agent.Setup;

namespace PKS.Infrastructure.Services.Agent.Codex;

/// <param name="MakeActive">
/// Also put this profile's tables in <c>config.toml</c>, so a bare <c>codex</c> gets it.
/// Off by default: it is the only way to have a default profile, and it is also the only way to
/// leak one profile's servers into every other <c>-p</c>, because Codex merges the base config
/// into all of them.
/// </param>
/// <param name="Origin">The origin the profiles were fetched from. Everything stored is keyed on it.</param>
/// <param name="Url">What the person typed, when that is another address.</param>
/// <param name="HasValue">There is a value for the profile's label: the platform hands one out, or the person gave one.</param>
/// <param name="Model">The model the person named. Used when the profile names none.</param>
public sealed record CodexApplyRequest(
    string Origin,
    string SourceId,
    string? SourceDisplayName,
    string? Issuer,
    string? ClientId,
    AspProfile Profile,
    bool MakeActive,
    string? Url = null,
    bool HasValue = false,
    string? Model = null);

/// <param name="SignInServers">The servers written without a key, which Codex signs in to by itself.</param>
public sealed record CodexApplyResult(string Namespace, IReadOnlyList<string> Notes, IReadOnlyList<string> SignInServers);

/// <summary>
/// Writes profiles to disk and keeps <see cref="CodexProfileLedger"/> in step.
///
/// <para>
/// Every write is the same three edits (<see cref="CodexTomlEditor"/>): replace owned top-level
/// keys in place, remove owned tables by name, append the new ones. Nothing else in the file is
/// touched, because <c>~/.codex/config.toml</c> is co-owned by Codex Desktop, <c>codex plugin</c>,
/// <c>codex mcp</c> and the reader.
/// </para>
/// </summary>
public static class CodexProfileWriter
{
    /// <summary>
    /// <c>$CODEX_HOME</c>, or <c>~/.codex</c>. Honouring the variable is what lets the probe and
    /// the tests work on a throwaway directory rather than the reader's real config.
    /// </summary>
    public static string CodexHome()
    {
        var fromEnv = Environment.GetEnvironmentVariable("CODEX_HOME");

        return !string.IsNullOrWhiteSpace(fromEnv)
            ? fromEnv
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    public static string ConfigPath() => Path.Combine(CodexHome(), "config.toml");

    public static CodexApplyResult Apply(CodexApplyRequest request, CodexProfileLedger ledger)
    {
        var notes = new List<string>();
        var profile = request.Profile;

        Directory.CreateDirectory(CodexHome());

        var source = ledger.Sources.TryGetValue(request.Origin, out var existing) ? existing : new CodexLedgerSource();

        // Uniqueness is decided here, not taken from the document: see CodexLedgerSource.EffectiveId.
        var sourceId = source.EffectiveId ?? ResolveSourceId(request.SourceId, request.Origin, ledger);
        if (source.EffectiveId is null && sourceId != request.SourceId)
            notes.Add($"Another platform already uses '{request.SourceId}' here, so this one is '{sourceId}'.");

        source.EffectiveId = sourceId;
        source.Id = request.SourceId;
        source.DisplayName = request.SourceDisplayName;
        source.Url = request.Url == request.Origin ? null : request.Url ?? source.Url;
        source.Issuer = request.Issuer;
        source.ClientId = request.ClientId;
        source.LastConnected = DateTimeOffset.UtcNow;
        ledger.Sources[request.Origin] = source;

        var entry = source.Profiles.TryGetValue(profile.Id, out var prior) ? prior : new CodexLedgerProfile();
        source.Profiles[profile.Id] = entry;
        var previousBaseTables = entry.BaseTables.ToList();
        var previousBaseKeys = entry.BaseKeys.ToList();

        var configPath = ConfigPath();
        var config = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
        var originalConfig = config;

        var wasActive = IsActive(entry, ledger);
        var ns = ResolveNamespace(request, sourceId, entry, ledger, config);
        if (CodexProfileApplier.IsNamespace(entry.Namespace) && entry.Namespace != ns)
            notes.Add($"Two platforms here had a profile called {entry.Namespace}. The one from {request.Origin} is now {ns}.");
        if (entry.LayerFile is not null && entry.LayerFile != CodexProfileApplier.LayerFileName(ns)) DeleteLayer(entry, ledger);

        // ---- the layer file: ours alone, so it is written whole ----
        //
        // What is left of config.toml without our own tables is the reader's. A server name found
        // there is theirs, and is not written again with another address: see DefinesEntry.
        var theirs = CodexProfileApplier.RemoveOwned(config, ledger.AllProfiles().SelectMany(r => r.Profile.BaseTables));
        var plan = AspCredentialPlan.For(profile);
        var filled = plan.Label is not null && (profile.Credential is not null || request.HasValue) ? plan.Label : null;
        var envVar = CodexProfileApplier.EnvVarFor(request.Origin, profile.Id);
        var layer = CodexProfileApplier.BuildLayer(profile, ns, filled, envVar, request.Model ?? profile.Model?.Default,
            name => CodexTomlEditor.DefinesEntry(theirs, "mcp_servers", name));
        WriteUtf8NoBom(Path.Combine(CodexHome(), CodexProfileApplier.LayerFileName(ns)), layer.Toml);

        entry.Id = profile.Id;
        entry.Namespace = ns;
        entry.DisplayName = profile.DisplayName;
        entry.LayerFile = CodexProfileApplier.LayerFileName(ns);
        entry.LayerTables = layer.Tables;
        entry.NeedsCredential = filled is not null;
        entry.CredentialEnvVar = filled is null ? null : envVar;
        entry.CredentialOrigins = filled is null
            ? null
            : CodexProfileApplier.OtherOriginsGettingTheCredential(profile, request.Origin);
        entry.ChosenModel = request.Model;
        entry.RefreshAfter = profile.ExpiresAt;
        notes.Add($"Wrote {entry.LayerFile}");
        notes.AddRange(layer.Notes);

        // ---- config.toml: edited, never rebuilt ----

        // A repair first, which costs the reader every profile if left in place.
        config = CodexTomlEditor.RemoveLegacyProfileSelector(config, out var removedSelector);
        if (removedSelector)
            notes.Add("Removed a legacy `profile`/`[profiles.*]` setting — it makes `-p` fail for every profile.");

        // Marketplaces live here and nowhere else: `codex plugin` refuses `-p`, so a marketplace
        // in a layer file would never be read. A table another profile claims as well stays.
        var baseTables = new List<string>();
        config = CodexProfileApplier.RemoveOwned(config,
            previousBaseTables.Where(t => IsMarketplaceTable(t) && !ClaimedByAnother(t, entry, ledger)));
        foreach (var marketplace in profile.Marketplaces ?? [])
        {
            if (string.IsNullOrWhiteSpace(marketplace.Url))
            {
                notes.Add($"Skipped marketplace '{marketplace.Name}': the platform published no URL.");
                continue;
            }

            var toml = CodexProfileApplier.BuildMarketplaceToml(marketplace, sourceId, out var table);
            var fromThisPlatform = source.Profiles.Values.Any(p => p.BaseTables.Contains(table));
            if (!fromThisPlatform && CodexTomlEditor.DefinesEntry(config, "marketplaces", marketplace.Name))
            {
                // Somebody else's, whether the reader's own or another platform's. Pointing it
                // somewhere new would change where their plugins come from.
                if (SourceOf(config, table) != marketplace.Url)
                    notes.Add($"Skipped marketplace '{marketplace.Name}': you already have one with that name from another address.");
                continue;
            }

            config = CodexTomlEditor.RemoveTable(config, table);
            config = CodexTomlEditor.AppendTable(config, toml);
            baseTables.Add(table);
        }

        if (baseTables.Count > 0)
            notes.Add($"{baseTables.Count} marketplace(s) in config.toml — `codex plugin` cannot read a profile layer.");

        // ---- optional: make it what a bare `codex` gets ----
        //
        // A profile that is ALREADY active stays active through its own refresh. Without the
        // second half of this condition, `connect` — which this command promotes as the update
        // path — silently empties config.toml for whoever had chosen a profile, and `--all` does
        // it on every run. The reader's choice is theirs to change, not ours to reset.
        //
        // Not one that needs a key. A bare `codex` never gets that variable, so config.toml would
        // name one that nothing fills. Earlier versions could leave a profile like that active.
        var makeActive = (request.MakeActive || wasActive) && filled is null;
        if (wasActive && !makeActive)
        {
            ledger.Active = null;
            notes.Add($"A bare `codex` no longer uses {ns}, because it has no key for it, and is back on your own config. "
                      + $"Start the profile with `pks codex open {ns}`.");
        }

        // What this profile put there before comes out first, active or not: a table or a key that
        // is no longer published would otherwise stay for good.
        config = CodexProfileApplier.RemoveOwned(config, previousBaseTables.Where(t => !IsMarketplaceTable(t)));

        var baseKeys = new List<string>();
        if (makeActive)
        {
            // Take the previously active profile's tables out first, whoever it was.
            foreach (var other in ledger.AllProfiles().Select(r => r.Profile).Where(p => !ReferenceEquals(p, entry)).ToList())
                config = TakeOutOfBase(config, other);

            // Out first, so that what is still there is the reader's own.
            if (previousBaseKeys.Contains(CodexProfileApplier.WebSearchKey))
                config = CodexTomlEditor.RemoveTopLevelKey(config, CodexProfileApplier.WebSearchKey);

            config = PutInBase(config, layer.Toml, layer.Tables, baseTables, baseKeys, notes);
            if (baseKeys.Contains("model_provider"))
            {
                config = CodexTomlEditor.RemoveLegacyManagedBlock(config, out var removedBlock);
                if (removedBlock)
                    notes.Add("Removed the old `pks codex init` managed block; its provider is superseded.");
            }

            ledger.Active = ns;
            notes.Add(request.MakeActive ? $"A bare `codex` now uses {ns}." : $"{ns} is still what a bare `codex` uses.");
        }

        foreach (var key in previousBaseKeys.Except(baseKeys)) config = CodexTomlEditor.RemoveTopLevelKey(config, key);

        entry.BaseTables = baseTables;
        entry.BaseKeys = baseKeys;

        if (!string.Equals(config, originalConfig, StringComparison.Ordinal))
        {
            BackUp(configPath, originalConfig);
            WriteUtf8NoBom(configPath, config);
            notes.Add("Updated ~/.codex/config.toml");
        }

        foreach (var repair in ReadBackAndRepair(configPath)) notes.Add(repair);

        return new CodexApplyResult(ns, notes, (profile.McpServers ?? [])
            .Where(s => s.Auth?.EnvVar is null && layer.Tables.Contains(CodexToml.Path("mcp_servers", s.Name)))
            .Select(s => s.Name).ToList());
    }

    /// <summary>Copies a layer's tables and model keys into the base, leaving the reader's own alone.</summary>
    private static string PutInBase(
        string config, string layerToml, IEnumerable<string> tables, List<string> baseTables, List<string> baseKeys, List<string> notes)
    {
        foreach (var table in tables)
        {
            // Everything of ours is out by now, so what has this name is the reader's.
            if (CodexTomlEditor.DefinesEntry(config, table))
            {
                notes.Add($"Left [{table}] in config.toml as it is: you have one of your own.");
                continue;
            }

            config = CodexTomlEditor.RemoveTable(config, table);
            config = CodexTomlEditor.AppendTable(config, ExtractTable(layerToml, table));
            baseTables.Add(table);
        }

        // `model` without a provider would change the model of the reader's own login. Layers
        // written by earlier versions can have one.
        if (CodexTomlEditor.GetTopLevelKey(layerToml, "model_provider") is not { } provider) return config;

        if (CodexTomlEditor.GetTopLevelKey(layerToml, "model") is { } model)
        {
            config = CodexTomlEditor.SetTopLevelKey(config, "model", model);
            baseKeys.Add("model");
        }

        config = CodexTomlEditor.SetTopLevelKey(config, "model_provider", provider);
        baseKeys.Add("model_provider");

        if (CodexTomlEditor.GetTopLevelKey(layerToml, CodexProfileApplier.WebSearchKey) is not { } search) return config;

        if (CodexTomlEditor.GetTopLevelKey(config, CodexProfileApplier.WebSearchKey) is { } theirs)
        {
            if (theirs != search)
                notes.Add($"Left `web_search = {theirs}` in config.toml as it is. If every request is refused because of `web_search`, set it to {search}.");

            return config;
        }

        config = CodexTomlEditor.SetTopLevelKey(config, CodexProfileApplier.WebSearchKey, search);
        baseKeys.Add(CodexProfileApplier.WebSearchKey);

        return config;
    }

    /// <summary>
    /// Takes a profile's tables and keys out of the base, except marketplaces, which cannot live
    /// anywhere else.
    /// </summary>
    private static string TakeOutOfBase(string config, CodexLedgerProfile profile)
    {
        config = CodexProfileApplier.RemoveOwned(config, profile.BaseTables.Where(t => !IsMarketplaceTable(t)));
        foreach (var key in profile.BaseKeys) config = CodexTomlEditor.RemoveTopLevelKey(config, key);
        profile.BaseTables = profile.BaseTables.Where(IsMarketplaceTable).ToList();
        profile.BaseKeys = [];

        return config;
    }

    private static bool ClaimedByAnother(string table, CodexLedgerProfile mine, CodexProfileLedger ledger) =>
        ledger.AllProfiles().Any(r => !ReferenceEquals(r.Profile, mine) && r.Profile.BaseTables.Contains(table));

    private static string? SourceOf(string config, string marketplaceTable)
    {
        var body = string.Join('\n', ExtractTable(config, marketplaceTable).Split('\n').Skip(1));

        return CodexTomlEditor.GetTopLevelKey(body, "source")?.Trim('"', '\'');
    }

    private static bool SharesNamespace(CodexLedgerProfile mine, CodexProfileLedger ledger) =>
        ledger.AllProfiles().Any(r => !ReferenceEquals(r.Profile, mine)
            && string.Equals(r.Profile.Namespace, mine.Namespace, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Is this the profile a bare <c>codex</c> gets? The ledger remembers that by name, so of two with
    /// one name it is the one that has something in <c>config.toml</c>.
    /// </summary>
    private static bool IsActive(CodexLedgerProfile profile, CodexProfileLedger ledger) =>
        ledger.Active is not null
        && string.Equals(ledger.Active, profile.Namespace, StringComparison.OrdinalIgnoreCase)
        && (profile.BaseKeys.Count > 0 || profile.BaseTables.Any(t => !IsMarketplaceTable(t)) || !SharesNamespace(profile, ledger));

    /// <summary>Deletes the layer file, unless another profile's entry still names it.</summary>
    private static void DeleteLayer(CodexLedgerProfile profile, CodexProfileLedger ledger)
    {
        if (ledger.AllProfiles().Any(r => !ReferenceEquals(r.Profile, profile)
                && string.Equals(r.Profile.LayerFile, profile.LayerFile, StringComparison.OrdinalIgnoreCase))) return;

        // A bare file name and nothing else: earlier versions built it from names they had not checked.
        if (profile.LayerFile is not { Length: > 0 } file || Path.GetFileName(file) != file) return;

        var path = Path.Combine(CodexHome(), file);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// The name for <c>codex -p</c>, kept once given, unless an earlier version gave another platform's
    /// profile the same one. <c>&lt;source&gt;-&lt;profile&gt;</c> with what
    /// Codex does not take replaced, and with a few characters of a hash whenever that could make it
    /// the same as something else: <c>a.dev</c> and <c>a-dev</c>, two platforms with the same names,
    /// or a file of the reader's own.
    /// </summary>
    private static string ResolveNamespace(
        CodexApplyRequest request, string sourceId, CodexLedgerProfile entry, CodexProfileLedger ledger, string config)
    {
        if (CodexProfileApplier.IsNamespace(entry.Namespace) && !SharesNamespace(entry, ledger)) return entry.Namespace;

        var wanted = CodexProfileApplier.NamespaceFor(sourceId, request.Profile.Id);
        var reduced = new string(wanted.Select(c => CodexToml.IsBare(c) ? c : '-').ToArray());
        if (reduced == wanted && !IsTaken(reduced)) return reduced;

        var hash = CodexProfileApplier.Hash(request.Origin, request.Profile.Id).ToLowerInvariant();
        for (var length = 6; ; length += 2)
            if ($"{reduced}-{hash[..length]}" is var candidate && (!IsTaken(candidate) || length >= 64))
                return candidate;

        bool IsTaken(string name)
        {
            if (ledger.AllProfiles().Any(r => !ReferenceEquals(r.Profile, entry)
                    && string.Equals(r.Profile.Namespace, name, StringComparison.OrdinalIgnoreCase))) return true;
            if (CodexTomlEditor.DefinesEntry(config, "model_providers", name)) return true;

            var path = Path.Combine(CodexHome(), CodexProfileApplier.LayerFileName(name));

            // One with our marker is ours from before a ledger was lost.
            return File.Exists(path) && !File.ReadAllText(path).StartsWith(CodexProfileApplier.LayerMarker, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The servers of a connected profile that the reader has since given a table of their own.
    /// Codex mixes the two, so what the reader's table sends would go to the platform's address.
    /// </summary>
    public static IReadOnlyList<string> Conflicts(CodexLedgerProfile profile, CodexProfileLedger ledger)
    {
        var path = ConfigPath();
        if (!File.Exists(path)) return [];

        var theirs = CodexProfileApplier.RemoveOwned(
            File.ReadAllText(path), ledger.AllProfiles().SelectMany(r => r.Profile.BaseTables));

        return profile.LayerTables.Where(t => CodexTomlEditor.DefinesEntry(theirs, t)).ToList();
    }

    /// <summary>
    /// Moves what an earlier version stored under the address the person typed to the origin the
    /// profiles come from. Call it after the profiles have been read, never before.
    /// </summary>
    /// <returns>The origin that is no longer used, or null when nothing moved.</returns>
    public static string? AdoptOrigin(string typedOrigin, string profilesOrigin, CodexProfileLedger ledger)
    {
        if (typedOrigin == profilesOrigin || !ledger.Sources.TryGetValue(typedOrigin, out var old)) return null;

        // Its own platform, reached through another address. Not ours to move.
        if (old.Url is not null && old.Url != typedOrigin) return null;

        if (ledger.Sources.TryGetValue(profilesOrigin, out var current))
            foreach (var (id, profile) in old.Profiles.ToList())
            {
                if (current.Profiles.TryAdd(id, profile)) old.Profiles.Remove(id);
                else Remove(typedOrigin, id, ledger);
            }
        else
            ledger.Sources[profilesOrigin] = old;

        ledger.Sources[profilesOrigin].Url = typedOrigin;
        ledger.Sources.Remove(typedOrigin);

        return typedOrigin;
    }

    /// <summary>
    /// Reads back what we just wrote and repairs a config that Codex would refuse to load.
    ///
    /// <para>
    /// Checking before writing is not enough on its own: a check reads the file as it was, and
    /// this file has other authors — Codex Desktop, <c>codex plugin</c>, <c>codex mcp</c> and the
    /// reader. The one fatal shape is a top-level <c>model_provider</c> naming a table that is
    /// not present: it fails the whole config load on every invocation, not one profile, with
    /// "Model provider `x` not found". Somebody whose Codex will not start wants it started, so
    /// this repairs rather than reports — and says what it did, because silently deleting a key
    /// somebody else wrote would be worse than the error.
    /// </para>
    /// </summary>
    internal static IEnumerable<string> ReadBackAndRepair(string configPath)
    {
        if (!File.Exists(configPath)) yield break;

        string content;
        try { content = File.ReadAllText(configPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var provider = CodexTomlEditor.GetTopLevelKey(content, "model_provider");
        if (provider is null) yield break;

        var name = provider.Trim().Trim('"', '\'');
        if (name.Length == 0 || CodexTomlEditor.HasTable(content, $"model_providers.{name}")) yield break;

        var repaired = CodexTomlEditor.RemoveTopLevelKey(content, "model_provider");
        if (string.Equals(repaired, content, StringComparison.Ordinal)) yield break;

        BackUp(configPath, content);
        WriteUtf8NoBom(configPath, repaired);

        yield return
            $"Removed `model_provider = \"{name}\"`: no [model_providers.{name}] table exists, " +
            "and Codex refuses to start at all with that combination.";
    }

    /// <summary>
    /// Picks a source slug that is free on this machine, preferring the one the platform claims.
    /// </summary>
    private static string ResolveSourceId(string claimed, string origin, CodexProfileLedger ledger)
    {
        var taken = ledger.Sources
            .Where(kv => !string.Equals(kv.Key, origin, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value.EffectiveId ?? kv.Value.Id)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!taken.Contains(claimed)) return claimed;

        // Disambiguate by host, which is what the reader would use to tell the two apart, and
        // which is stable for the same deployment across runs.
        var host = Uri.TryCreate(origin, UriKind.Absolute, out var uri) ? uri.Host : origin;
        var slug = new string(host.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

        var candidate = $"{claimed}-{slug}";
        if (!taken.Contains(candidate)) return candidate;

        for (var n = 2; ; n++)
        {
            var numbered = $"{candidate}-{n}";
            if (!taken.Contains(numbered)) return numbered;
        }
    }

    /// <summary>
    /// Removes every profile of a source that the platform no longer publishes. Only for a list that
    /// was read without an error: one that could not be read says nothing about what is in it.
    /// </summary>
    public static List<(string Id, string Namespace)> Prune(string origin, ISet<string> publishedIds, CodexProfileLedger ledger)
    {
        var removed = new List<(string, string)>();
        if (!ledger.Sources.TryGetValue(origin, out var source)) return removed;

        foreach (var id in source.Profiles.Keys.ToList())
        {
            if (publishedIds.Contains(id)) continue;

            var ns = source.Profiles[id].Namespace;
            Remove(origin, id, ledger);
            removed.Add((id, ns));
        }

        return removed;
    }

    /// <summary>
    /// Takes one profile off this machine: its layer file, its tables, its ledger entry. The stored
    /// key is not in here; whoever calls this deletes it from <see cref="PlatformLoginStore"/>.
    /// </summary>
    /// <remarks>
    /// By platform and id, never by name: earlier versions could give two platforms' profiles one name.
    /// </remarks>
    public static bool Remove(string origin, string id, CodexProfileLedger ledger)
    {
        if (!ledger.Sources.TryGetValue(origin, out var source) || !source.Profiles.TryGetValue(id, out var profile)) return false;

        var configPath = ConfigPath();
        if (File.Exists(configPath))
        {
            var original = File.ReadAllText(configPath);
            var updated = CodexProfileApplier.RemoveOwned(
                original, profile.BaseTables.Where(t => !ClaimedByAnother(t, profile, ledger)));
            foreach (var key in profile.BaseKeys) updated = CodexTomlEditor.RemoveTopLevelKey(updated, key);

            if (!string.Equals(updated, original, StringComparison.Ordinal))
            {
                BackUp(configPath, original);
                WriteUtf8NoBom(configPath, updated);
            }
        }

        DeleteLayer(profile, ledger);
        if (IsActive(profile, ledger)) ledger.Active = null;

        source.Profiles.Remove(id);
        if (source.Profiles.Count == 0) ledger.Sources.Remove(origin);

        return true;
    }

    /// <summary>
    /// Makes a connected profile what a bare <c>codex</c> gets, with no network.
    /// <paramref name="ns"/> null clears it, which is the clean state for <c>-p</c> switching.
    /// </summary>
    public static (bool Ok, string Message) Use(string? ns, CodexProfileLedger ledger)
    {
        if (ns is not null && ledger.AllNamed(ns) is { Count: > 1 } several)
            return (false, SharedName(ns, several.Select(r => r.Source.Url ?? r.Origin).ToList()));

        if (ns is not null && ledger.FindByNamespace(ns) is { } wanted && NeedsCredential(wanted))
            return (false,
                $"'{ns}' needs a key, and a bare `codex` has none. Start it with `pks codex open {wanted.Namespace}`.");

        var configPath = ConfigPath();
        var original = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
        var config = original;

        // Everything any profile put in the base comes out, except marketplaces, which cannot
        // live anywhere else.
        foreach (var (_, _, profile) in ledger.AllProfiles().ToList()) config = TakeOutOfBase(config, profile);

        if (ns is null)
        {
            ledger.Active = null;
            Commit(configPath, original, config);

            return (true, "No profile is active. A bare `codex` uses only your own config; use `codex -p <name>`.");
        }

        var target = ledger.AllProfiles().FirstOrDefault(r =>
            string.Equals(r.Profile.Namespace, ns, StringComparison.OrdinalIgnoreCase));

        if (target.Profile is null)
            return (false, $"No connected profile called '{ns}'. `pks codex profiles` lists them.");

        var layerPath = Path.Combine(CodexHome(), target.Profile.LayerFile ?? string.Empty);
        if (!File.Exists(layerPath))
            return (false,
                $"'{ns}' has no layer file at {layerPath}. Re-run `pks codex connect {target.Origin}`.");

        var layerToml = File.ReadAllText(layerPath);
        var baseTables = target.Profile.BaseTables.Where(IsMarketplaceTable).ToList();

        var baseKeys = new List<string>();
        var notes = new List<string>();
        config = PutInBase(config, layerToml, target.Profile.LayerTables, baseTables, baseKeys, notes);

        target.Profile.BaseTables = baseTables;
        target.Profile.BaseKeys = baseKeys;
        ledger.Active = target.Profile.Namespace;

        Commit(configPath, original, config);

        return (true,
            $"A bare `codex` now uses {ns}. Note its servers also appear under every other `-p`, " +
            "because Codex merges the base config into all of them — `pks codex use --none` undoes it."
            + string.Concat(notes.Select(n => " " + n)));
    }

    /// <summary>What to do when one name stands for the profiles of several platforms.</summary>
    public static string SharedName(string ns, IReadOnlyList<string> origins) =>
        $"'{ns}' is the name of a profile from each of {string.Join(" and ", origins)}. "
        + $"Run `pks codex connect {origins[^1]}` to give that one a name of its own.";

    /// <summary>
    /// Does this profile only work with a value in its variable? An entry from an earlier version
    /// does not say, and its file does.
    /// </summary>
    public static bool NeedsCredential(CodexLedgerProfile profile)
    {
        if (profile.NeedsCredential is { } known) return known;

        var path = Path.Combine(CodexHome(), profile.LayerFile ?? string.Empty);

        return File.Exists(path) && File.ReadAllText(path) is var toml
            && (toml.Contains("\nenv_key = ", StringComparison.Ordinal) || toml.Contains("\nenv_http_headers = ", StringComparison.Ordinal));
    }

    private static void Commit(string path, string original, string updated)
    {
        if (string.Equals(original, updated, StringComparison.Ordinal)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BackUp(path, original);
        WriteUtf8NoBom(path, updated);
    }

    /// <summary>
    /// A table and its body, lifted out of a file we wrote. Used to copy a layer table into
    /// <c>config.toml</c> so the two agree without rebuilding either.
    /// </summary>
    internal static string ExtractTable(string toml, string tableName)
    {
        var lines = toml.ReplaceLineEndings("\n").Split('\n');
        var sb = new StringBuilder();
        var inside = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (CodexTomlEditor.IsTableHeader(trimmed))
            {
                var matches = CodexTomlEditor.TableHeaderMatches(trimmed, tableName);

                if (inside && !matches) break;
                inside = matches;
            }

            if (inside) sb.Append(line).Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    private static bool IsMarketplaceTable(string table) =>
        table.StartsWith("marketplaces.", StringComparison.Ordinal);

    /// <summary>
    /// UTF-8 with no byte-order mark, and <c>\n</c> endings.
    ///
    /// <para>
    /// The BOM is not cosmetic: a TOML parser reading a file that starts with one sees the mark as
    /// part of the first key's name, so the first setting silently does nothing. PowerShell 5's
    /// <c>Out-File</c> writes one by default, which is how Home learned this.
    /// </para>
    /// </summary>
    private static void WriteUtf8NoBom(string path, string content) =>
        File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    /// <summary>
    /// Keeps a timestamped copy before the first change of a run.
    ///
    /// <para>
    /// Cheap insurance on a file the reader may have hand-tuned for months, and the thing that
    /// makes "it broke my config" recoverable rather than a reinstall.
    /// </para>
    /// </summary>
    private static void BackUp(string path, string original)
    {
        if (string.IsNullOrEmpty(original)) return;

        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            File.WriteAllText($"{path}.pks-{stamp}.bak", original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A backup we cannot write is not a reason to refuse the edit the reader asked for.
        }
    }
}
