using System.Text;
using System.Text.Json;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Agent.Codex;

/// <summary>pks-side launch defaults for <c>pks codex</c>, persisted to <c>~/.pks-cli/codex.json</c>.</summary>
public sealed class CodexLaunchConfig
{
    public string Deployment { get; set; } = "gpt-5-codex";
    public int Port { get; set; } = 8788;
    public string ReasoningEffort { get; set; } = "medium";
}

/// <summary>
/// Reads/writes the Codex CLI config. We never parse the user's TOML: the Foundry provider lives in
/// an idempotent, clearly-delimited managed block in <c>~/.codex/config.toml</c> so we can re-write
/// only our block and leave everything else (including the user's default <c>model_provider</c> and
/// their ChatGPT login) untouched. pks-side defaults live in JSON under <c>~/.pks-cli/</c>.
/// </summary>
public static class CodexCliConfig
{
    public const string BeginMarker = "# >>> pks-codex (managed) — edit via `pks codex init`";
    public const string EndMarker = "# <<< pks-codex";

    public const string ProviderName = "pks-foundry";

    /// <summary>Inserts or replaces the managed block in an existing config.toml, preserving all other content.</summary>
    public static string UpsertManagedBlock(string? existing, string blockBody)
    {
        var managed = BeginMarker + "\n" + blockBody.Trim() + "\n" + EndMarker;

        if (string.IsNullOrWhiteSpace(existing))
            return managed + "\n";

        var beginIdx = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (beginIdx >= 0)
        {
            var endIdx = existing.IndexOf(EndMarker, beginIdx, StringComparison.Ordinal);
            if (endIdx >= 0)
            {
                var managedBodyStart = beginIdx + BeginMarker.Length;
                var displacedToml = FindDisplacedToml(existing[managedBodyStart..endIdx]);
                endIdx += EndMarker.Length;
                var before = existing[..beginIdx].TrimEnd();
                var after = existing[endIdx..].TrimStart('\r', '\n');
                var sb = new StringBuilder();
                if (before.Length > 0) sb.Append(before).Append("\n\n");
                sb.Append(managed).Append('\n');
                if (displacedToml.Length > 0)
                    sb.Append('\n').Append(displacedToml).Append('\n');
                if (after.Length > 0) sb.Append('\n').Append(after);
                return sb.ToString();
            }
        }

        // No existing managed block — append after the user's content.
        return existing.TrimEnd() + "\n\n" + managed + "\n";
    }

    /// <summary>
    /// Codex rewrites TOML structurally and can move our trailing end-marker comment below tables
    /// it adds later (for example <c>[projects]</c> and <c>[marketplaces]</c>). Those tables are not
    /// pks-owned even though they then appear between our markers, so retain everything beginning
    /// with the first table that is not part of the pks provider.
    /// </summary>
    private static string FindDisplacedToml(string managedRegion)
    {
        var lineStart = 0;
        while (lineStart < managedRegion.Length)
        {
            var lineEnd = managedRegion.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = managedRegion.Length;
            var line = managedRegion[lineStart..lineEnd].Trim();

            if (IsTomlTableHeader(line) && !IsPksProviderTable(line))
                return managedRegion[lineStart..].Trim();

            lineStart = lineEnd + 1;
        }

        return string.Empty;
    }

    private static bool IsTomlTableHeader(string line) =>
        line.Length >= 3 && line[0] == '[' && line[^1] == ']';

    private static bool IsPksProviderTable(string line) =>
        line.Equals($"[model_providers.{ProviderName}]", StringComparison.Ordinal) ||
        line.StartsWith($"[model_providers.{ProviderName}.", StringComparison.Ordinal);

    public const string ApiKeyEnvVar = "PKS_CODEX_FOUNDRY_API_KEY";

    /// <summary>The TOML body for direct Azure OpenAI / Foundry API-key auth.</summary>
    public static string BuildDirectProviderBlock(string endpoint) =>
$@"# Native Codex provider for Azure AI Foundry / Azure OpenAI. Select it per-run via
# `pks codex`; pks injects {ApiKeyEnvVar} into the launched codex process.
[model_providers.{ProviderName}]
name = ""PKS Foundry (Codex)""
base_url = ""{BuildOpenAiV1BaseUrl(endpoint)}""
env_key = ""{ApiKeyEnvVar}""
wire_api = ""responses""";

    /// <summary>The TOML body for the Foundry passthrough provider (loopback; Entra auth is handled by pks).</summary>
    public static string BuildProxyProviderBlock(int port) =>
$@"# Native Codex provider routed through the pks loopback passthrough, which injects
# Foundry Entra auth while forwarding Codex Responses requests unchanged.
[model_providers.{ProviderName}]
name = ""PKS Foundry (Codex)""
base_url = ""http://127.0.0.1:{port}/openai/v1""
env_key = ""PKS_CODEX_TOKEN""
wire_api = ""responses""
# The loopback proxy already performs up to four transparent, pre-output retries. Keep a
# small Codex-side fallback without multiplying a persistent failure into dozens of calls.
request_max_retries = 4
stream_max_retries = 3";

    public static string BuildOpenAiV1BaseUrl(string endpoint)
    {
        var baseUrl = endpoint.TrimEnd('/');
        if (baseUrl.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
            return baseUrl;
        if (baseUrl.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
            return baseUrl + "/v1";
        return baseUrl + "/openai/v1";
    }

    public static string ConfigTomlPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");

    /// <summary>True if the managed Foundry provider block is present and targets <paramref name="baseUrl"/>.</summary>
    public static bool HasManagedBlockForBaseUrl(string? existing, string baseUrl)
    {
        if (string.IsNullOrEmpty(existing)) return false;
        var beginIdx = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (beginIdx < 0) return false;
        var endIdx = existing.IndexOf(EndMarker, beginIdx, StringComparison.Ordinal);
        if (endIdx < 0) return false;
        return existing[beginIdx..endIdx].Contains($"base_url = \"{baseUrl}\"", StringComparison.Ordinal);
    }

    /// <summary>Writes the managed Foundry provider block into <c>~/.codex/config.toml</c>, creating the file if needed.</summary>
    public static void WriteProviderBlock(string blockBody)
    {
        var path = ConfigTomlPath();
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        File.WriteAllText(path, UpsertManagedBlock(existing, blockBody));
    }

    // ---- pks-side launch defaults (~/.pks-cli/codex.json) ----

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static CodexLaunchConfig LoadLaunchConfig()
    {
        var path = SecurityFiles.PathFor("codex.json");
        if (!File.Exists(path)) return new CodexLaunchConfig();
        try
        {
            return JsonSerializer.Deserialize<CodexLaunchConfig>(File.ReadAllText(path)) ?? new CodexLaunchConfig();
        }
        catch
        {
            return new CodexLaunchConfig();
        }
    }

    public static void SaveLaunchConfig(CodexLaunchConfig cfg)
    {
        var path = SecurityFiles.PathFor("codex.json");
        SecurityFiles.EnsureDirectory(path);
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOpts));
        SecurityFiles.Restrict(path);
    }

    /// <summary>
    /// Normalizes common human-entered deployment spellings, e.g. "gpt 5.6 sol" -> "gpt-5.6-sol".
    /// Also maps the early shorthand "gpt-6-sol" to the actual Foundry deployment name.
    /// Foundry still requires the resulting value to be an actual deployment name.
    /// </summary>
    public static string? NormalizeDeploymentName(string? deployment)
    {
        if (string.IsNullOrWhiteSpace(deployment)) return null;
        var trimmed = deployment.Trim();
        var normalized = trimmed.Any(char.IsWhiteSpace)
            ? string.Join('-', trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            : trimmed;
        return normalized.Equals("gpt-6-sol", StringComparison.OrdinalIgnoreCase)
            ? "gpt-5.6-sol"
            : normalized;
    }

    /// <summary>The efforts every model codex runs on takes.</summary>
    public static readonly IReadOnlyList<string> CommonEfforts = ["low", "medium", "high"];

    private static readonly string[] OtherKinds =
        ["image", "audio", "realtime", "transcribe", "tts", "whisper", "embedding", "gpt-3", "gpt-4", "gpt-oss", "gpt-chat"];

    /// <summary>
    /// The deployments chosen for a Foundry login that codex can run on, the default one first. By name,
    /// which is all there is to go by: models for pictures and speech are chosen in the same list.
    /// </summary>
    public static IReadOnlyList<string> FoundryModels(string? defaultModel, IEnumerable<string>? enabled) =>
        new[] { defaultModel }.Concat(enabled ?? [])
            .Select(m => m?.Trim())
            .Where(m => LooksLikeCodex(m) && !OtherKinds.Any(k => m!.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .Select(m => m!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The model to start codex with. A name that was asked for is used as it is. Claude's names are
    /// defaults of a line that was made for claude, so those and no name at all give the first of
    /// <paramref name="available"/>.
    /// </summary>
    public static string? ModelFor(string? model, string? tier, IReadOnlyList<string> available)
    {
        static bool IsClaude(string name) =>
            name.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            || name.ToLowerInvariant() is "fable" or "opus" or "sonnet" or "haiku";

        return new[] { model?.Trim(), tier?.Trim() }.FirstOrDefault(n => !string.IsNullOrEmpty(n) && !IsClaude(n))
            ?? (available.Count > 0 ? available[0] : null);
    }

    /// <summary>Heuristic: does this deployment name look like a Codex/GPT model worth defaulting to?</summary>
    public static bool LooksLikeCodex(string? model) =>
        !string.IsNullOrEmpty(model) &&
        (model.Contains("gpt", StringComparison.OrdinalIgnoreCase) ||
         model.Contains("codex", StringComparison.OrdinalIgnoreCase));
}
