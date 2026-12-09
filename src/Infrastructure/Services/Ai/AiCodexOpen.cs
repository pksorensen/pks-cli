using System.Text;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// Everything <c>pks ai codex open</c> would do, decided before anything is done. Pure: it touches no
/// disk and starts no process, so <c>--plan</c> can print it and a test can assert it.
/// </summary>
public sealed record AiCodexOpenPlan(
    string Project,
    string CodexHome,
    string UserDataDir,
    string Folder,
    string EnvKey,
    bool Windows,
    string Exe,
    IReadOnlyList<string> Args,
    string PackagesTarget,
    string PackagesLink)
{
    public string CommandLine => Args.Count == 0 ? Exe : Exe + " " + string.Join(" ", Args);
}

/// <summary>
/// One Codex Desktop per project, in a home of its own: the recipe pks-agent-notch measured on a
/// Windows laptop (13–15/11-2026, <c>src/Notch/CodexLaunch.cs</c> and <c>ChatGptProcesses.cs</c>).
///
/// <list type="number">
/// <item>Codex Desktop honours <c>CODEX_HOME</c>, so the person's own <c>~/.codex</c> is neither read nor touched.</item>
/// <item><c>CODEX_HOME</c> alone still gives one window: the app is single-instance. A differing
/// <c>--user-data-dir</c> gets its own process, so projects open side by side.</item>
/// <item>The <c>chatgpt-desktop.exe</c> alias keeps package identity (launching <c>ChatGPT.exe</c> out of
/// <c>WindowsApps</c> does not). An alias only runs through ShellExecute, which ignores a per-start
/// environment, so the variables are set on this process for the moment of the start.</item>
/// <item>A running process of the SAME user-data-dir receives the activation and its window keeps the
/// environment that process started with (a 401, or worse another project's key). So only those are
/// ended before a start, never another project's and never the person's own ChatGPT.</item>
/// </list>
/// </summary>
public static class AiCodexOpen
{
    public const string DesktopAlias = "chatgpt-desktop.exe";

    /// <summary>Top-level keys the home gets: no approval prompts, no sandbox (the demo's git push and downloads).</summary>
    public static readonly (string Key, string Value)[] HomeKeys =
    [
        ("approval_policy", "\"never\""),
        ("sandbox_mode", "\"danger-full-access\""),
    ];

    public static AiCodexOpenPlan Plan(string cacheHome, string userProfile, string platformName, string project,
        string? folder, bool fresh, DateTime now, bool windows)
    {
        var stamp = now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var homes = Path.Combine(cacheHome, "codex-homes");
        var codexHome = Path.Combine(homes, fresh ? $"{project}-{stamp}" : project);
        var userData = Path.Combine(homes, $"{project}.desktop");
        var work = string.IsNullOrWhiteSpace(folder)
            ? Path.Combine(userProfile, Slug(platformName), $"{project}-{stamp}")
            : Path.GetFullPath(folder);
        return new AiCodexOpenPlan(
            project,
            codexHome,
            userData,
            work,
            AiEnvironment.CodexKeyVar(project),
            windows,
            DesktopAlias,
            // The equals form is what was measured working.
            [$"--user-data-dir={userData}"],
            Path.Combine(userProfile, ".codex", "packages"),
            Path.Combine(codexHome, "packages"));
    }

    /// <summary>The home's config.toml after <c>codex config --default</c>: the home keys first, the folder trusted.</summary>
    public static string Harden(string toml, string folder)
    {
        var text = toml;
        foreach (var (key, value) in HomeKeys.Reverse()) text = AiCodexConfig.SetTopLevel(text, key, value);
        text = AiCodexConfig.EnsureTrusted(text, folder);
        return text.EndsWith('\n') ? text : text + "\n";
    }

    /// <summary>"Haarslev AI Platform" → "haarslev-ai-platform". Letters and digits survive, the rest is one dash.</summary>
    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length == 0 ? "ai-platform" : s;
    }

    /// <summary>What to run where there is no Desktop alias: the CLI in the same home.</summary>
    public static string PosixCommand(AiCodexOpenPlan p, string envPath) =>
        $"source {AiEnvironment.ShellQuote(envPath)} && cd {AiEnvironment.ShellQuote(p.Folder)} && " +
        $"CODEX_HOME={AiEnvironment.ShellQuote(p.CodexHome)} codex";
}
