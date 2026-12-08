using System.ComponentModel;
using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;
using PKS.Infrastructure.Services.Oidc;
using Spectre.Console;
using Spectre.Console.Cli;

namespace PKS.Commands.Ai;

/// <summary>What <c>env</c> and <c>codex config</c> both need: an active grant and a live key.</summary>
internal sealed record AiBinding(string Project, string App, string Stage, JsonObject Grant, JsonObject Credential,
    string OpenAiBaseUrl, IReadOnlyList<string> Roles)
{
    public string Key => Credential["key"]!.GetValue<string>();

    public static async Task<AiBinding> EnsureAsync(AiSession session, string? project, string app, string stage, string label,
        bool registerIfMissing = false)
    {
        project ??= session.Cache.Read(session.PlatformId)?["defaults"]?["project"]?.GetValue<string>()
                    ?? throw new AiCliException(AiExit.Usage,
                        "Which project? Pass --project, or create one first: pks ai project create \"<name>\"");
        foreach (var (what, value) in new[] { ("project id", project), ("app id", app), ("stage", stage) })
            if (!AiSlug.IsValidId(value))
                throw new AiCliException(AiExit.Usage, $"'{value}' is not a valid {what}.");

        var g = await session.GetAsync(AiSession.StagePath(project, app, stage), accept: [404]);
        if (g.Code == 404)
        {
            // The project may exist without this app, e.g. when it was started from the portal.
            var p = await session.GetAsync($"/projects/{Uri.EscapeDataString(project)}", accept: [403, 404]);
            var displayName = (p.Body as JsonObject)?["displayName"]?.GetValue<string>() ?? project;
            if (!p.Ok)
                throw new AiCliException(AiExit.Error, $"There is no project '{project}' you are a member of.",
                    $"Create it: pks ai project create \"{displayName}\" --id {project}");
            if (!registerIfMissing)
                throw new AiCliException(AiExit.Error, $"{project}/{app} has no registration at stage {stage}.",
                    $"Register it: pks ai project create \"{displayName}\" --id {project} --app {app} --stage {stage}");
            // Join the existing project with this app: the same PUT app and PUT stage as project create.
            var known = (session.Discovery.Raw["models"]?["wellKnownRoles"] as JsonArray)?.Select(n => n?.ToString()).ToHashSet();
            string[] joinRoles = known is null || known.Contains("code") ? ["chat", "code"] : ["chat"];
            await session.CallAsync(HttpMethod.Put, $"/projects/{Uri.EscapeDataString(project)}/apps/{Uri.EscapeDataString(app)}", new JsonObject
            {
                ["displayName"] = app.Length == 0 ? app : char.ToUpperInvariant(app[0]) + app[1..],
                ["source"] = new JsonObject { ["component"] = app },
            });
            g = await session.CallAsync(HttpMethod.Put, AiSession.StagePath(project, app, stage),
                AiProjectCreateCommand.RegistrationRequest(joinRoles, displayName, app));
        }
        var grant = g.Body as JsonObject ?? throw new AiCliException(AiExit.Error, "The platform sent an empty grant.");

        var status = grant["status"]?.GetValue<string>();
        if (status != "active")
            throw new AiCliException(AiExit.GrantNotActive, $"{project}/{app} ({stage}) is {status}.");
        if (grant["suspended"] is JsonValue s && s.TryGetValue<bool>(out var suspended) && suspended)
            throw new AiCliException(AiExit.GrantNotActive, $"{project}/{app} ({stage}) is suspended by a platform admin.");

        var (cred, _) = await session.EnsureKeyAsync(project, app, stage, label);

        var openai = (grant["inference"] as JsonObject)?["openai"]?.GetValue<string>() ?? session.Discovery.OpenAiBaseUrl
                     ?? throw new AiCliException(AiExit.Error, "The platform names no OpenAI base URL.");
        if (!AiPlatformUrl.IsSameOrigin(openai, session.PlatformId))
            throw new AiCliException(AiExit.Error, $"Refusing inference base {openai}: it is not on {session.PlatformId}.");

        var roles = (grant["roles"] as JsonObject)?.Select(kv => kv.Key).ToList() ?? [];
        return new AiBinding(project, app, stage, grant, cred, openai.TrimEnd('/'), roles);
    }
}

/// <summary><c>pks ai env</c>: the spec §15 variables as <c>export</c> lines (or one JSON object).</summary>
[Description("Print the AI_* / OPENAI_* variables for a registration (ensures a developer key)")]
public sealed class AiEnvCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiEnvCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandOption("--project <ID>")]
        [Description("Project id (default: the project you created last)")]
        public string? Project { get; set; }

        [CommandOption("--app <APP>")]
        [Description("App id (default: codex)")]
        public string App { get; set; } = "codex";

        [CommandOption("--stage <STAGE>")]
        [Description("Stage (default: dev)")]
        public string Stage { get; set; } = "dev";
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var session = await OpenSessionAsync(settings);
        var b = await AiBinding.EnsureAsync(session, settings.Project, settings.App, settings.Stage, "pks ai env");
        var vars = AiEnvironment.Build(session.PlatformId, b.OpenAiBaseUrl, b.Key, b.Project, b.App, b.Stage, b.Roles);

        if (settings.Json)
        {
            var o = new JsonObject();
            foreach (var (k, v) in vars) o[k] = v;
            PrintJson(o);
        }
        else
        {
            foreach (var (k, v) in vars) Line($"export {k}={AiEnvironment.ShellQuote(v)}");
        }
        return AiExit.Ok;
    }
}

/// <summary>
/// <c>pks ai codex config</c>: a model catalogue, an in-place edit of Codex's
/// <c>config.toml</c> pointing at <c>{platform}/openai/v1</c>, and the key in <c>env.sh</c>.
/// </summary>
[Description("Point Codex at the platform for a project (provider, profile, model catalogue, key in env.sh)")]
public sealed class AiCodexConfigCommand(IAnsiConsole console, IOidcDiscovery oidc, IDeviceCodeLogin device)
    : AiCommand<AiCodexConfigCommand.Settings>(console, oidc, device)
{
    public sealed class Settings : AiSettings
    {
        [CommandOption("--project <ID>")]
        [Description("Project id (default: the project you created last)")]
        public string? Project { get; set; }

        [CommandOption("--app <APP>")]
        [Description("App id whose key Codex uses (default: codex)")]
        public string App { get; set; } = "codex";

        [CommandOption("--model <ROLE>")]
        [Description("Model role Codex sends (default: code)")]
        public string Model { get; set; } = "code";

        [CommandOption("--default")]
        [Description("Also make the provider Codex's default model (changes your top-level Codex settings; pks ai logout puts them back)")]
        public bool Default { get; set; }

        [CommandOption("--no-default")]
        [Description("Only add the provider and profile (the default; kept for older scripts)")]
        public bool NoDefault { get; set; }

        public bool MakeDefault => Default && !NoDefault;
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var session = await OpenSessionAsync(settings);
        var b = await AiBinding.EnsureAsync(session, settings.Project, settings.App, "dev", "pks ai codex config", registerIfMissing: true);
        if (!b.Roles.Contains(settings.Model))
            throw new AiCliException(AiExit.GrantNotActive,
                $"The model role '{settings.Model}' is not granted to {b.Project}/{b.App} (granted: {string.Join(", ", b.Roles)}).",
                $"Ask for it: pks ai project create \"{b.Project}\" --id {b.Project} --app {b.App} --role chat --role {settings.Model}");

        var providerId = $"aip-{b.Project}";
        var envKey = AiEnvironment.CodexKeyVar(b.Project);

        // 2. catalogue
        AiTokenCache.EnsureDir(session.Cache.Home);
        AiTokenCache.EnsureDir(session.Cache.CodexDir);
        var catalogPath = Path.Combine(session.Cache.CodexDir, $"{providerId}.models.json");
        AiTokenCache.WriteAtomic(catalogPath, AiCodexConfig.Catalogue(settings.Model, b.OpenAiBaseUrl));

        // 3. config.toml in place, .bak first, untouched when nothing changes
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } ch
            ? ch
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        Directory.CreateDirectory(codexHome);
        var configPath = Path.Combine(codexHome, "config.toml");
        var existing = File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : "";
        if (settings.MakeDefault) AiCodexDefaults.SaveOnce(session.Cache, codexHome, existing);
        var edit = new AiCodexConfig.Edit(
            providerId,
            $"{session.Discovery.Name} · {b.Project}",
            b.OpenAiBaseUrl,
            envKey,
            settings.Model,
            "medium",
            Path.GetFullPath(catalogPath),
            settings.MakeDefault);
        var updated = AiCodexConfig.Apply(existing, edit);
        var changed = updated != existing;
        var profilePath = Path.Combine(codexHome, $"{providerId}.config.toml");
        var profileText = AiCodexConfig.ProfileFile(edit);
        if (!File.Exists(profilePath) || await File.ReadAllTextAsync(profilePath) != profileText)
        {
            var ptmp = profilePath + ".tmp";
            await File.WriteAllTextAsync(ptmp, profileText, new System.Text.UTF8Encoding(false));
            File.Move(ptmp, profilePath, overwrite: true);
            changed = true;
        }
        if (changed)
        {
            if (File.Exists(configPath)) File.Copy(configPath, configPath + ".bak", overwrite: true);
            var tmp = configPath + ".tmp";
            await File.WriteAllTextAsync(tmp, updated, new System.Text.UTF8Encoding(false));
            File.Move(tmp, configPath, overwrite: true);
        }

        // 4. env.sh (0600), the key replaced in place
        var envPath = session.Cache.EnvShPath;
        var envText = AiCodexConfig.UpsertExport(File.Exists(envPath) ? await File.ReadAllTextAsync(envPath) : null, envKey, b.Key);
        AiTokenCache.WriteTextAtomic(envPath, envText);

        if (settings.Json)
        {
            PrintJson(new JsonObject
            {
                ["provider"] = providerId,
                ["model"] = settings.Model,
                ["baseUrl"] = b.OpenAiBaseUrl,
                ["envKey"] = envKey,
                ["configPath"] = configPath,
                ["configChanged"] = changed,
                ["catalogPath"] = Path.GetFullPath(catalogPath),
                ["envPath"] = envPath,
                ["default"] = settings.MakeDefault,
                ["profile"] = providerId,
                ["profilePath"] = profilePath,
            });
            return AiExit.Ok;
        }

        Row("Codex", $"{providerId}  model {settings.Model}  {b.OpenAiBaseUrl}" + (settings.MakeDefault ? "  (default)" : "  (profile only)"), 10);
        Row("Config", configPath + (changed ? "" : "  (unchanged)"), 10);
        Row("Profile", profilePath, 10);
        Row("Catalogue", Path.GetFullPath(catalogPath), 10);
        Row("Key", $"{envKey} in {envPath}", 10);
        Line($"Run: source {envPath}");
        Line(settings.MakeDefault ? "Then: codex" : $"Then: codex -p {providerId}");
        return AiExit.Ok;
    }
}

/// <summary>
/// The person's own top-level Codex settings, saved the first time <c>--default</c> replaces them,
/// so <c>pks ai logout</c> can put them back. One file per CODEX_HOME.
/// </summary>
public static class AiCodexDefaults
{
    private static string PathFor(AiTokenCache cache, string codexHome)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(codexHome))), 0, 8).ToLowerInvariant();
        return Path.Combine(cache.CodexDir, $"defaults-{hash}.json");
    }

    public static void SaveOnce(AiTokenCache cache, string codexHome, string existing)
    {
        var path = PathFor(cache, codexHome);
        if (File.Exists(path)) return;
        var lines = AiCodexConfig.DefaultLines(existing);
        // Already ours (an earlier --default whose saved file is gone): nothing of the person's to keep.
        if (lines.Any(l => l.TrimStart().StartsWith("model_provider", StringComparison.Ordinal) && l.Contains("\"aip-", StringComparison.Ordinal))) return;
        AiTokenCache.EnsureDir(cache.CodexDir);
        AiTokenCache.WriteAtomic(path, new JsonObject
        {
            ["codexHome"] = Path.GetFullPath(codexHome),
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode)l).ToArray()),
        });
    }

    /// <summary>Removes this platform's providers and profiles from CODEX_HOME's config.toml.</summary>
    public static IReadOnlyList<string> Undo(AiTokenCache cache, string platformId)
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } ch
            ? ch
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var configPath = Path.Combine(codexHome, "config.toml");
        if (!File.Exists(configPath)) return [];
        var savedPath = PathFor(cache, codexHome);
        List<string>? saved = null;
        if (File.Exists(savedPath) && JsonNode.Parse(File.ReadAllText(savedPath))?["lines"] is JsonArray a)
            saved = a.Select(n => n?.ToString() ?? "").ToList();
        var existing = File.ReadAllText(configPath);
        var updated = AiCodexConfig.Remove(existing, platformId, saved, out var removed);
        foreach (var id in removed)
        {
            var profile = Path.Combine(codexHome, $"{id}.config.toml");
            if (File.Exists(profile)) File.Delete(profile);
        }
        if (updated != existing)
        {
            File.Copy(configPath, configPath + ".bak", overwrite: true);
            var tmp = configPath + ".tmp";
            File.WriteAllText(tmp, updated, new System.Text.UTF8Encoding(false));
            File.Move(tmp, configPath, overwrite: true);
            if (!updated.Contains("model_provider = \"aip-", StringComparison.Ordinal) && File.Exists(savedPath)) File.Delete(savedPath);
        }
        return removed;
    }
}
