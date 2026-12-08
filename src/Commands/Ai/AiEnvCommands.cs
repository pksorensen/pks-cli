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

    public static async Task<AiBinding> EnsureAsync(AiSession session, string? project, string app, string stage, string label)
    {
        project ??= session.Cache.Read(session.PlatformId)?["defaults"]?["project"]?.GetValue<string>()
                    ?? throw new AiCliException(AiExit.Usage,
                        "Which project? Pass --project, or create one first: pks ai project create \"<name>\"");
        foreach (var (what, value) in new[] { ("project id", project), ("app id", app), ("stage", stage) })
            if (!AiSlug.IsValidId(value))
                throw new AiCliException(AiExit.Usage, $"'{value}' is not a valid {what}.");

        var g = await session.GetAsync(AiSession.StagePath(project, app, stage), accept: [404]);
        if (g.Code == 404)
            throw new AiCliException(AiExit.Error, $"{project}/{app} has no registration at stage {stage}.",
                $"Register it: pks ai project create \"{project}\" --id {project} --app {app} --stage {stage}");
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
/// <c>pks ai codex config</c> (contracts C§10): a model catalogue, an in-place edit of Codex's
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

        [CommandOption("--no-default")]
        [Description("Only add the provider and profile; leave Codex's default model alone")]
        public bool NoDefault { get; set; }
    }

    protected override async Task<int> RunAsync(Settings settings)
    {
        var session = await OpenSessionAsync(settings);
        var b = await AiBinding.EnsureAsync(session, settings.Project, settings.App, "dev", "pks ai codex config");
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
        var updated = AiCodexConfig.Apply(existing, new AiCodexConfig.Edit(
            providerId,
            $"{session.Discovery.Name} · {b.Project}",
            b.OpenAiBaseUrl,
            envKey,
            settings.Model,
            "medium",
            Path.GetFullPath(catalogPath),
            !settings.NoDefault));
        var changed = updated != existing;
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
                ["default"] = !settings.NoDefault,
            });
            return AiExit.Ok;
        }

        Row("Codex", $"{providerId}  model {settings.Model}  {b.OpenAiBaseUrl}" + (settings.NoDefault ? "  (profile only)" : "  (default)"), 10);
        Row("Config", configPath + (changed ? "" : "  (unchanged)"), 10);
        Row("Catalogue", Path.GetFullPath(catalogPath), 10);
        Row("Key", $"{envKey} in {envPath}", 10);
        Line($"Run: source {envPath}");
        if (settings.NoDefault) Line($"Then: codex -p {providerId}");
        return AiExit.Ok;
    }
}
