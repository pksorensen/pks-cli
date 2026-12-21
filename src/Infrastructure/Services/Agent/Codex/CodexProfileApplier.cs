using System.Security.Cryptography;
using System.Text;
using PKS.Infrastructure.Services.Agent.Setup;
using PKS.Infrastructure.Services.Ai;

namespace PKS.Infrastructure.Services.Agent.Codex;

/// <param name="Toml">The whole layer file.</param>
/// <param name="Tables">The tables in it, as they are named in TOML.</param>
/// <param name="Notes">What was left out, and why.</param>
internal sealed record CodexLayer(string Toml, List<string> Tables, List<string> Notes);

/// <summary>
/// Turns one ASP profile into Codex files, and takes them away again.
///
/// <para>
/// <b>What goes where, and why it is not a free choice</b> (all measured on codex-cli 0.163.0):
/// </para>
/// <list type="bullet">
/// <item><b>MCP servers → the layer file.</b> <c>-p</c> merges tables, so a layer can carry a
/// working context and not just a model.</item>
/// <item><b>Marketplaces → <c>config.toml</c>, always.</b> <c>codex plugin</c> refuses <c>-p</c>
/// outright — it names the runtime commands that accept it and <c>plugin</c> is not among them —
/// so a marketplace in a layer file is a marketplace Codex will never read.</item>
/// <item><b>Model keys → wherever the profile is being written.</b> In the layer for a
/// <c>-p</c> profile, in <c>config.toml</c> for the active one.</item>
/// </list>
///
/// <para>
/// <b>Never a credential value.</b> It goes into an environment variable and nowhere else. Only
/// the variable's name is written into a file or printed.
/// </para>
/// </summary>
public static class CodexProfileApplier
{
    /// <summary>The start of every variable this client sets. Nothing a platform says changes it.</summary>
    public const string EnvVarPrefix = "PKS_ASP_";

    /// <summary>Codex's setting for the web search the model service runs.</summary>
    internal const string WebSearchKey = "web_search";

    internal const string LayerMarker = "# Written by `pks codex connect`.";

    /// <summary>The layer file for a namespace: <c>$CODEX_HOME/&lt;ns&gt;.config.toml</c>.</summary>
    public static string LayerFileName(string ns) => $"{ns}.config.toml";

    /// <summary><c>&lt;source&gt;-&lt;profile&gt;</c>, the name given to <c>codex -p</c>.</summary>
    public static string NamespaceFor(string sourceId, string profileId) => $"{sourceId}-{profileId}";

    /// <summary>True for a name <c>codex -p</c> takes. It refuses a dot, for one.</summary>
    internal static bool IsNamespace(string? ns) => ns is { Length: > 0 } && ns.All(CodexToml.IsBare);

    /// <summary>
    /// The environment variable a profile's credential lives in: a fixed prefix and a hash of the
    /// origin and the profile id.
    ///
    /// <para>
    /// <b>Nothing in it can be chosen by the platform.</b> The variable used to be the document's
    /// <c>env</c> and the source id put together, so <c>GITHUB</c> and <c>token</c> gave
    /// <c>GITHUB_TOKEN</c>, beside an address the same document names. It is also why two platforms
    /// that claim the same names cannot get each other's value.
    /// </para>
    /// </summary>
    public static string EnvVarFor(string profilesOrigin, string profileId) =>
        EnvVarPrefix + Hash(profilesOrigin, profileId)[..16];

    internal static string Hash(string profilesOrigin, string profileId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profilesOrigin + "\n" + profileId)));

    /// <summary>
    /// The origins besides the platform's own that the profile's credential is sent to. The person
    /// signed in to one address, and this is every other one that gets something from it.
    /// </summary>
    public static List<string> OtherOriginsGettingTheCredential(AspProfile profile, string profilesOrigin)
    {
        if (AspCredentialPlan.For(profile).Label is not { } label) return [];

        var urls = (profile.McpServers ?? []).Where(s => s.Auth?.EnvVar == label).Select(s => s.Url);
        if (profile.Provider?.Auth?.EnvVar == label) urls = urls.Prepend(profile.Provider.BaseUrl);

        return urls.OfType<string>()
            .Select(u => new Uri(u))
            .Select(u => AiPlatformUrl.Canonicalize($"{u.Scheme}://{u.Authority}")!)
            .Where(o => o != profilesOrigin)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The TOML a profile contributes to a layer file: its MCP servers and its model keys.</summary>
    /// <param name="label">The label there is a value for. Entries that need another one are left out.</param>
    /// <param name="isTaken">True for a server name the person already uses for something of their own.</param>
    internal static CodexLayer BuildLayer(
        AspProfile profile, string ns, string? label, string envVar, string? model, Func<string, bool> isTaken)
    {
        var tables = new List<string>();
        var notes = new List<string>();
        var sb = new StringBuilder();

        sb.Append(LayerMarker).Append(" Select it with `codex -p ").Append(ns)
          .Append("`.\n# Edits here are replaced on the next connect; edit the profile on the platform instead.\n");

        // Model keys only together with a provider. Without one the reader keeps their own model
        // login, and a model name from the platform would send that login after a model it may not
        // have. And never a provider without a model: Codex would ask it for its own default.
        if (profile.Provider is { } provider)
        {
            if (model is null)
                notes.Add("Left out the model endpoint: the platform names no model. Pass --model to choose one.");
            else if (provider.Auth?.EnvVar is { } needed && needed != label)
                notes.Add("Left out the model endpoint: there is no key for it.");
            else
            {
                var table = CodexToml.Path("model_providers", ns);
                sb.Append("\nmodel_provider = ").Append(CodexToml.String(ns))
                  .Append("\nmodel = ").Append(CodexToml.String(model)).Append('\n');
                if (profile.Model?.ReasoningEffort is { Length: > 0 } effort)
                    sb.Append("model_reasoning_effort = ").Append(CodexToml.String(effort)).Append('\n');

                // Codex 0.170.0 asks every endpoint to run a web search tool, on every turn. An endpoint
                // that has none refuses the request whole, and one that has it may bill per search or run
                // it elsewhere. `-c web_search=live` on the command line still wins over this.
                sb.Append(WebSearchKey).Append(" = \"disabled\"\n");

                sb.Append("\n[").Append(table).Append("]\n");
                sb.Append("name = ").Append(CodexToml.String(provider.Name is { Length: > 0 } name ? name : ns)).Append('\n');
                sb.Append("base_url = ").Append(CodexToml.String(provider.BaseUrl!)).Append('\n');

                // `responses` or nothing. Codex speaks the Responses API; pointed at a
                // chat-completions endpoint it fails with "The requested operation is unsupported" and
                // no hint as to which setting caused it.
                sb.Append("wire_api = \"responses\"\n");
                AppendAuth(sb, provider.Auth, "env_key", envVar);
                tables.Add(table);
            }
        }

        foreach (var server in profile.McpServers ?? [])
        {
            if (isTaken(server.Name))
            {
                notes.Add($"Skipped the server '{server.Name}': your own config.toml already has one with that name, "
                          + "and Codex would mix the two. Rename yours to get this one.");
                continue;
            }

            if (server.Auth?.EnvVar is { } needed && needed != label)
            {
                notes.Add($"Skipped the server '{server.Name}': the platform gives no key for it.");
                continue;
            }

            // Streamable HTTP. Without `auth`, Codex performs its own OAuth per server and
            // `codex mcp login <name>` is what completes it.
            var table = CodexToml.Path("mcp_servers", server.Name);
            sb.Append("\n[").Append(table).Append("]\n");
            sb.Append("url = ").Append(CodexToml.String(server.Url!)).Append('\n');
            AppendAuth(sb, server.Auth, "bearer_token_env_var", envVar);
            tables.Add(table);
        }

        return new CodexLayer(sb.ToString(), tables, notes);
    }

    /// <summary>
    /// Where the value goes. A named header gets it raw: Azure API Management matches a subscription
    /// key in a header and cannot match one behind the "Bearer " that the other form puts in front,
    /// so that form gives a 401 on every call.
    /// </summary>
    private static void AppendAuth(StringBuilder sb, AspAuth? auth, string bearerKey, string envVar)
    {
        if (auth?.EnvVar is null) return;

        if (auth.Header is { } header)
            sb.Append("env_http_headers = { ").Append(CodexToml.String(header)).Append(" = ")
              .Append(CodexToml.String(envVar)).Append(" }\n");
        else
            sb.Append(bearerKey).Append(" = ").Append(CodexToml.String(envVar)).Append('\n');
    }

    /// <summary>The marketplace table for a profile, which must go in <c>config.toml</c>.</summary>
    public static string BuildMarketplaceToml(AspMarketplace marketplace, string sourceId, out string tableName)
    {
        tableName = CodexToml.Path("marketplaces", marketplace.Name);

        return $"""
            [{tableName}]
            source_type = "git"
            source = {CodexToml.String(marketplace.Url ?? string.Empty)}
            # from {CodexToml.Key(sourceId)}, via `pks codex connect`
            """;
    }

    /// <summary>
    /// Removes every table a ledger entry claims, from whichever file holds it.
    /// By name, so a table Codex has relocated is still found.
    /// </summary>
    public static string RemoveOwned(string? content, IEnumerable<string> tableNames)
    {
        var text = content ?? string.Empty;
        foreach (var name in tableNames)
            text = CodexTomlEditor.RemoveTable(text, name);

        return text;
    }
}
