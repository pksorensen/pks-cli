using System.Text;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>spec §15.1 and §15.2: the variables a workload reads, for one binding named <c>ai</c>.</summary>
public static class AiEnvironment
{
    /// <summary>
    /// Ordered, so <c>pks ai env</c> prints the same file every time. Anthropic variables are not
    /// written in slice 1 (spec §15.3: only when the grant includes <c>anthropic.messages</c>).
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Build(
        string platformId, string openAiBaseUrl, string key,
        string project, string app, string stage, IReadOnlyList<string> roles)
    {
        if (roles.Count == 0)
            throw new AiCliException(AiExit.GrantNotActive, $"{project}/{app} ({stage}) has no granted model role.");

        var defaultRole = roles.Contains("chat") ? "chat" : roles[0];
        var vars = new List<KeyValuePair<string, string>>
        {
            new("AI_URI", openAiBaseUrl),
            new("AI_ENDPOINT", openAiBaseUrl),
            new("AI_KEY", key),
            new("AI_MODELNAME", defaultRole),
            new("AI_MODELS", string.Join(',', roles)),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var name = "AI_MODELNAME_" + RoleSuffix(role);
            if (!seen.Add(name))
                throw new AiCliException(AiExit.Error, $"Two model roles encode to the same variable {name} (spec §15.1).");
            vars.Add(new(name, role));
        }

        vars.Add(new("AI_PLATFORMURL", platformId));
        vars.Add(new("AI_PROJECT", project));
        vars.Add(new("AI_APP", app));
        vars.Add(new("AI_STAGE", stage));
        vars.Add(new("OPENAI_BASE_URL", openAiBaseUrl));
        vars.Add(new("OPENAI_API_KEY", key));
        return vars;
    }

    /// <summary>Upper-cased, every non-alphanumeric character replaced by <c>_</c>.</summary>
    public static string RoleSuffix(string role)
    {
        var sb = new StringBuilder(role.Length);
        foreach (var c in role.ToUpperInvariant()) sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    /// <summary><c>AI_KEY_&lt;PROJECT&gt;</c>, the variable Codex's provider reads.</summary>
    public static string CodexKeyVar(string project) => "AI_KEY_" + project.ToUpperInvariant().Replace('-', '_');

    /// <summary>A POSIX single-quoted shell word.</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
