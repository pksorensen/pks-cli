using System.Text;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// The Codex side of <c>pks ai codex config</c>: the model catalogue and an
/// in-place edit of <c>config.toml</c>.
///
/// <para>
/// The edit is line based on purpose. Codex (and Codex Desktop) write tables this tool must leave
/// byte-identical, so the file is never rebuilt: every table that is not owned is kept, the owned
/// tables are removed and re-appended, and <c>[shell_environment_policy]</c> is edited in place.
/// </para>
/// </summary>
public static class AiCodexConfig
{
    public sealed record Edit(
        string ProviderId,
        string ProviderName,
        string BaseUrl,
        string EnvKey,
        string Model,
        string ReasoningEffort,
        string CatalogPath,
        bool MakeDefault,
        string? McpServer = null,
        string? McpUrl = null,
        bool McpApps = false)
    {
        /// <summary>The MCP table is written only with --default and when the platform offers one.</summary>
        public bool WritesMcp => MakeDefault && McpServer is not null && McpUrl is not null;
    }

    /// <summary>Top-level keys replaced when the provider becomes the default.</summary>
    public static readonly string[] DefaultKeys =
    [
        "model_catalog_json", "model_reasoning_effort", "model_provider", "model",
        "suppress_unstable_features_warning", "check_for_update_on_startup",
    ];

    public static string Apply(string existing, Edit e)
    {
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);

        var top = new List<string>();
        var sections = new List<(string Header, List<string> Body)>();
        foreach (var line in lines)
        {
            var header = HeaderName(line);
            if (header is not null) sections.Add((header, [line]));
            else if (sections.Count == 0) top.Add(line);
            else sections[^1].Body.Add(line);
        }

        var ownedList = new List<string> { $"model_providers.{e.ProviderId}", $"profiles.{e.ProviderId}" };
        // [mcp_servers.<name>] is owned only when this run writes it (--default). Otherwise an
        // existing one, ours from another project or the person's own, is left byte-identical.
        if (e.WritesMcp) ownedList.Add($"mcp_servers.{e.McpServer}");
        var owned = ownedList.ToArray();
        bool Owned(string h) => owned.Any(o => h == o || h.StartsWith(o + ".", StringComparison.Ordinal));
        sections = sections.Where(s => !Owned(s.Header)).ToList();

        var catalog = e.CatalogPath.Replace('\\', '/');

        if (e.MakeDefault)
        {
            top = top.Where(l => !DefaultKeys.Contains(KeyName(l))).ToList();
            top.InsertRange(0,
            [
                $"model_catalog_json = {Q(catalog)}",
                $"model_reasoning_effort = {Q(e.ReasoningEffort)}",
                $"model_provider = {Q(e.ProviderId)}",
                $"model = {Q(e.Model)}",
                "suppress_unstable_features_warning = true",
                "check_for_update_on_startup = false",
            ]);
        }
        while (top.Count > 0 && string.IsNullOrWhiteSpace(top[^1])) top.RemoveAt(top.Count - 1);

        // Codex drops every variable named *KEY* from its shell unless the default excludes are off,
        // and the env_key below is exactly such a variable. That is a global setting, so it is only
        // changed when the person asked pks to make the provider their default (--default).
        if (e.MakeDefault) SetKey(sections, "shell_environment_policy", "ignore_default_excludes", "true");
        // MCP Apps (the project picker card) need the feature flag; only set when the server answered.
        if (e.WritesMcp && e.McpApps) SetKey(sections, "features", "enable_mcp_apps", "true");

        var appended = new List<string>
        {
            $"[model_providers.{e.ProviderId}]",
            $"name = {Q(e.ProviderName)}",
            $"base_url = {Q(e.BaseUrl)}",
            $"env_key = {Q(e.EnvKey)}",
            "wire_api = \"responses\"",
        };
        if (e.WritesMcp)
        {
            // Codex puts the env value into the header as is, and the env var holds the bare key, so
            // the header is api-key rather than Authorization (contract P§2, O-03).
            appended.Add("");
            appended.Add($"[mcp_servers.{e.McpServer}]");
            appended.Add($"url = {Q(e.McpUrl!)}");
            appended.Add($"env_http_headers = {{ \"api-key\" = {Q(e.EnvKey)} }}");
        }
        // The profile is its own file (ProfileFile). Codex 0.170 refuses `-p <name>` while a legacy
        // [profiles.<name>] table is in config.toml, so an old one is removed above and not rewritten.

        var all = new List<string>(top);
        foreach (var s in sections)
        {
            if (all.Count > 0 && !string.IsNullOrWhiteSpace(all[^1]) && !string.IsNullOrWhiteSpace(s.Body[0])) all.Add("");
            all.AddRange(s.Body);
        }
        while (all.Count > 0 && string.IsNullOrWhiteSpace(all[^1])) all.RemoveAt(all.Count - 1);
        if (all.Count > 0) all.Add("");
        all.AddRange(appended);

        var sb = new StringBuilder();
        foreach (var l in all) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// <c>{CODEX_HOME}/{provider}.config.toml</c>, the profile <c>codex -p {provider}</c> loads
    /// (Codex 0.170 keeps each profile in its own file next to config.toml).
    /// </summary>
    public static string ProfileFile(Edit e) => string.Join('\n',
    [
        $"# Written by pks ai codex config; `pks ai logout` removes it. Use: codex -p {e.ProviderId}",
        $"model = {Q(e.Model)}",
        $"model_provider = {Q(e.ProviderId)}",
        $"model_catalog_json = {Q(e.CatalogPath.Replace('\\', '/'))}",
        $"model_reasoning_effort = {Q(e.ReasoningEffort)}",
        "",
    ]);

    /// <summary>The top-level lines <see cref="Apply"/> replaces when it makes the provider the default.</summary>
    public static List<string> DefaultLines(string existing) =>
        existing.Replace("\r\n", "\n").Split('\n')
            .TakeWhile(l => HeaderName(l) is null)
            .Where(l => DefaultKeys.Contains(KeyName(l)))
            .ToList();

    /// <summary>
    /// Undoes <see cref="Apply"/> for every provider whose <c>base_url</c> is on <paramref name="platformId"/>:
    /// removes its provider and profile tables and, when one of them is the default, puts back the
    /// top-level lines that were there before (<paramref name="savedDefaults"/>). Everything else is kept.
    /// </summary>
    public static string Remove(string existing, string platformId, IReadOnlyList<string>? savedDefaults, out IReadOnlyList<string> removed,
        string? mcpServer = null, bool removeMcpApps = false)
    {
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var top = new List<string>();
        var sections = new List<(string Header, List<string> Body)>();
        foreach (var line in lines)
        {
            var header = HeaderName(line);
            if (header is not null) sections.Add((header, [line]));
            else if (sections.Count == 0) top.Add(line);
            else sections[^1].Body.Add(line);
        }

        var ours = sections
            .Where(sec => sec.Header.StartsWith("model_providers.aip-", StringComparison.Ordinal)
                          && sec.Body.Any(l => KeyName(l) == "base_url" && Value(l) is { } url
                                               && (url == platformId || url.StartsWith(platformId + "/", StringComparison.Ordinal))))
            .Select(sec => sec.Header["model_providers.".Length..])
            .ToHashSet(StringComparer.Ordinal);
        removed = ours.Order(StringComparer.Ordinal).ToList();

        // [mcp_servers.<name>] that pks wrote: only when its url is on this platform.
        var removeMcp = mcpServer is not null
                        && sections.Any(sec => sec.Header == $"mcp_servers.{mcpServer}"
                                               && sec.Body.Any(l => KeyName(l) == "url" && Value(l) is { } url
                                                                    && (url == platformId || url.StartsWith(platformId + "/", StringComparison.Ordinal))));
        if (ours.Count == 0 && !removeMcp) return existing;

        bool Owned(string h) => ours.Any(id =>
            h == $"model_providers.{id}" || h.StartsWith($"model_providers.{id}.", StringComparison.Ordinal)
            || h == $"profiles.{id}" || h.StartsWith($"profiles.{id}.", StringComparison.Ordinal))
            || (removeMcp && (h == $"mcp_servers.{mcpServer}" || h.StartsWith($"mcp_servers.{mcpServer}.", StringComparison.Ordinal)));
        sections = sections.Where(sec => !Owned(sec.Header)).ToList();
        if (removeMcp && removeMcpApps)
        {
            var f = sections.FindIndex(sec => sec.Header == "features");
            if (f >= 0)
            {
                sections[f].Body.RemoveAll(l => KeyName(l) == "enable_mcp_apps");
                if (sections[f].Body.Skip(1).All(string.IsNullOrWhiteSpace)) sections.RemoveAt(f);
            }
        }

        var defaultProvider = top.Where(l => KeyName(l) == "model_provider").Select(Value).FirstOrDefault();
        if (defaultProvider is not null && ours.Contains(defaultProvider))
        {
            top = top.Where(l => !DefaultKeys.Contains(KeyName(l))).ToList();
            if (savedDefaults is not null) top.InsertRange(0, savedDefaults);
        }
        while (top.Count > 0 && string.IsNullOrWhiteSpace(top[^1])) top.RemoveAt(top.Count - 1);

        var all = new List<string>(top);
        foreach (var sec in sections)
        {
            if (all.Count > 0 && !string.IsNullOrWhiteSpace(all[^1]) && !string.IsNullOrWhiteSpace(sec.Body[0])) all.Add("");
            all.AddRange(sec.Body);
        }
        while (all.Count > 0 && string.IsNullOrWhiteSpace(all[^1])) all.RemoveAt(all.Count - 1);
        var sb = new StringBuilder();
        foreach (var l in all) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private static string? Value(string line)
    {
        var eq = line.IndexOf('=');
        if (eq < 0) return null;
        var v = line[(eq + 1)..].Trim();
        return v.Length >= 2 && v[0] == '"' && v[^1] == '"' ? v[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\") : v;
    }

    /// <summary>The catalogue entry Codex 0.170 needs; <c>slug</c> is the exact <c>model</c> string sent.</summary>
    public static JsonObject Catalogue(string role, string baseUrl) => Catalogue([role], baseUrl);

    /// <summary>
    /// One entry per granted role (P§6.1), the default role first; <c>slug</c> is the exact
    /// <c>model</c> string sent.
    /// </summary>
    public static JsonObject Catalogue(IReadOnlyList<string> roles, string baseUrl) => new()
    {
        ["models"] = new JsonArray(roles.Distinct().Select((r, i) => (JsonNode)Entry(r, baseUrl, i + 1)).ToArray()),
    };

    private static JsonObject Entry(string role, string baseUrl, int priority) => new()
    {
        ["name"] = role,
        ["display_name"] = role,
        ["slug"] = role,
        ["endpoint"] = baseUrl,
        ["max_tokens"] = 4096,
        ["priority"] = priority,
        ["truncation_policy"] = new JsonObject { ["mode"] = "tokens", ["limit"] = 4096 },
        ["use_responses_lite"] = false,
        ["multi_agent_version"] = "v1",
        ["supported_reasoning_levels"] = new JsonArray(
            Level("low", "Fast"), Level("medium", "Balanced"), Level("high", "Thorough"),
            Level("xhigh", "Very thorough"), Level("max", "Maximum")),
        ["shell_type"] = "default",
        ["api_type"] = "azure",
        ["api_version"] = "2024-02-01",
        ["visibility"] = "list",
        ["supported_in_api"] = true,
        ["base_instructions"] = "",
        ["supports_reasoning_summaries"] = true,
        ["support_verbosity"] = true,
        ["supports_parallel_tool_calls"] = true,
        ["experimental_supported_tools"] = new JsonArray(),
    };

    /// <summary>Replaces or appends <c>export NAME='value'</c> in an env.sh text.</summary>
    public static string UpsertExport(string? existing, string name, string value)
    {
        var line = $"export {name}={AiEnvironment.ShellQuote(value)}";
        var lines = string.IsNullOrEmpty(existing)
            ? ["# AI platform keys, written by pks ai codex config. Source this file; do not commit it."]
            : existing.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        var at = lines.FindIndex(l => l.StartsWith($"export {name}=", StringComparison.Ordinal));
        if (at >= 0) lines[at] = line;
        else lines.Add(line);
        return string.Join('\n', lines) + "\n";
    }

    private static JsonObject Level(string effort, string description)
        => new() { ["effort"] = effort, ["description"] = description };

    private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static void SetKey(List<(string Header, List<string> Body)> sections, string table, string key, string value)
    {
        var i = sections.FindIndex(s => s.Header == table);
        if (i >= 0)
        {
            var body = sections[i].Body;
            body.RemoveAll(l => KeyName(l) == key);
            var insertAt = body.Count;
            while (insertAt > 1 && string.IsNullOrWhiteSpace(body[insertAt - 1])) insertAt--;
            body.Insert(insertAt, $"{key} = {value}");
        }
        else
        {
            // Placed before the owned tables, so a second run gives the same file.
            sections.Add((table, [$"[{table}]", $"{key} = {value}"]));
        }
    }

    /// <summary>True when <paramref name="table"/> sets <paramref name="key"/> in a config.toml text.</summary>
    public static bool HasKey(string existing, string table, string key)
    {
        string? current = null;
        foreach (var line in existing.Replace("\r\n", "\n").Split('\n'))
        {
            if (HeaderName(line) is { } h) current = h;
            else if (current == table && KeyName(line) == key) return true;
        }
        return false;
    }

    /// <summary>
    /// Sets a top-level key (<paramref name="valueLiteral"/> is already TOML), first in the file and
    /// before any table: a bare key written after a table header would belong to that table.
    /// </summary>
    public static string SetTopLevel(string existing, string key, string valueLiteral)
    {
        var lines = existing.Replace("\r\n", "\n").Split('\n').ToList();
        var firstTable = lines.FindIndex(l => HeaderName(l) is not null);
        if (firstTable < 0) firstTable = lines.Count;
        for (var i = firstTable - 1; i >= 0; i--)
            if (KeyName(lines[i]) == key) { lines.RemoveAt(i); firstTable--; }
        lines.Insert(0, $"{key} = {valueLiteral}");
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Adds <c>[projects."folder"] trust_level = "trusted"</c> unless a table for that folder is
    /// already there, however it is quoted: Codex writes trust entries itself, and a second table
    /// for the same path is a TOML parse error, which keeps the app from opening at all.
    /// </summary>
    public static string EnsureTrusted(string existing, string folder)
    {
        static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');
        var want = Norm(folder);
        foreach (var line in existing.Replace("\r\n", "\n").Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith("[projects.", StringComparison.Ordinal) || !t.EndsWith(']')) continue;
            var raw = t["[projects.".Length..^1].Trim();
            var path = raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'' ? raw[1..^1]
                : raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"' ? raw[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\")
                : raw;
            if (string.Equals(Norm(path), want, StringComparison.OrdinalIgnoreCase)) return existing;
        }
        var text = existing.Replace("\r\n", "\n").TrimEnd('\n');
        return (text.Length > 0 ? text + "\n\n" : "") + $"[projects.{Q(folder)}]\ntrust_level = \"trusted\"\n";
    }

    /// <summary>"[a.b]" or "[[a.b]]" → "a.b"; anything else → null.</summary>
    private static string? HeaderName(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("[[", StringComparison.Ordinal) && t.Contains("]]"))
            return t[2..t.IndexOf("]]", StringComparison.Ordinal)].Trim();
        if (t.StartsWith('[') && t.Contains(']'))
            return t[1..t.IndexOf(']')].Trim().Replace("\"", "");
        return null;
    }

    private static string KeyName(string line)
    {
        var t = line.TrimStart();
        if (t.StartsWith('#')) return "";
        var eq = t.IndexOf('=');
        return eq <= 0 ? "" : t[..eq].Trim().Trim('"');
    }
}
