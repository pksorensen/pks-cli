using System.Text.Json.Nodes;
using PKS.Infrastructure.Services.Ai;

namespace PKS.Commands.Ai;

/// <summary>What <see cref="AiCodexWriter.WriteAsync"/> wrote.</summary>
internal sealed record AiCodexWriteResult(
    string ProviderId,
    string EnvKey,
    string ConfigPath,
    bool Changed,
    string CatalogPath,
    string EnvPath,
    string ProfilePath,
    (string Name, string Url)? Mcp,
    bool McpApps);

/// <summary>
/// The file work of <c>pks ai codex config</c> against one CODEX_HOME: the catalogue, the in-place
/// <c>config.toml</c> edit, the profile file and the key in <c>env.sh</c>. Shared with
/// <c>pks ai codex open</c>, which points it at a home of its own.
/// </summary>
internal static class AiCodexWriter
{
    public static async Task<AiCodexWriteResult> WriteAsync(AiSession session, HttpClient http, AiBinding b,
        string model, bool makeDefault, bool noMcp, string codexHome)
    {
        var providerId = $"aip-{b.Project}";
        var envKey = AiEnvironment.CodexKeyVar(b.Project);

        // 2. catalogue
        AiTokenCache.EnsureDir(session.Cache.Home);
        AiTokenCache.EnsureDir(session.Cache.CodexDir);
        var catalogPath = Path.Combine(session.Cache.CodexDir, $"{providerId}.models.json");
        // Every granted role, the chosen one first (P§6.1).
        var catalogRoles = new List<string> { model };
        catalogRoles.AddRange(b.Roles.Where(r => r != model));
        AiTokenCache.WriteAtomic(catalogPath, AiCodexConfig.Catalogue(catalogRoles, b.OpenAiBaseUrl));

        // 2b. MCP: only with --default (the key bound to the server is the default project's), only
        // when discovery lists it, and the MCP Apps flag only when the server answers initialize.
        var mcp = makeDefault && !noMcp ? session.Discovery.Mcp : null;
        var mcpApps = mcp is { } m && await AiMcpProbe.InitializeAsync(http, m.Url, b.Key);

        // 3. config.toml in place, .bak first, untouched when nothing changes
        Directory.CreateDirectory(codexHome);
        var configPath = Path.Combine(codexHome, "config.toml");
        var existing = File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : "";
        if (makeDefault) AiCodexDefaults.SaveOnce(session.Cache, codexHome, existing);
        if (mcp is { } rec)
            AiCodexDefaults.RecordMcp(session.Cache, codexHome, rec.Name,
                mcpApps && !AiCodexConfig.HasKey(existing, "features", "enable_mcp_apps"));
        var edit = new AiCodexConfig.Edit(
            providerId,
            $"{session.Discovery.Name} · {b.Project}",
            b.OpenAiBaseUrl,
            envKey,
            model,
            "medium",
            Path.GetFullPath(catalogPath),
            makeDefault,
            mcp?.Name,
            mcp?.Url,
            mcpApps);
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

        return new AiCodexWriteResult(providerId, envKey, configPath, changed, Path.GetFullPath(catalogPath),
            envPath, profilePath, mcp, mcpApps);
    }
}
