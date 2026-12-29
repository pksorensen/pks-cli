using System.Text;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Pure argv builder for <c>pks agentics runner claude-login</c> (docs/remote-runner-targets-plan.md
/// Phase 5, work item 2). Builds an interactive <c>docker run -it</c> that runs <c>claude auth login</c>
/// inside a one-off container, mounting the same <c>pks-claude-*</c> volume (see
/// <see cref="ClaudeCredentialVolumes"/>) a job spawn mounts at
/// <see cref="ClaudeCredentialVolumes.MountTarget"/> -- so a login here is exactly what a later
/// headless spawn needs to find. <see cref="Build"/> wraps it in <c>ssh -t</c> for a remote target;
/// <see cref="BuildLocal"/> runs the same container against the local Docker daemon, which is the
/// only seeding path available when the runner is the local process rather than an SSH handoff.
/// Kept as pure (target, volumeName, keyPath) -&gt; argv functions, separate from the interactive
/// <see cref="IInteractiveProcessLauncher"/> plumbing, so the exact argv is directly unit-testable
/// without actually launching an interactive session.
/// </summary>
public static class ClaudeLoginCommandBuilder
{
    // Node 20 pins npm to claude 2.1.197 -- see ClaudeRuntimeCheck. Slim, because this image is
    // downloaded while somebody waits: about a fifth of the size of node:22, and nothing here needs more.
    private const string RemoteImage = "node:22-bookworm-slim";
    private const string ConfigDir = ClaudeCredentialVolumes.MountTarget;

    /// <summary>
    /// <c>claude auth login</c> leaves this out, and without it an interactive claude opens on the
    /// theme picker even though it is signed in -- in a job that is a question nobody answers.
    /// Merged, so whatever else claude keeps in the file survives.
    /// </summary>
    private const string SeedOnboardingScript =
        "const fs=require('fs'),p='" + ConfigDir + "/.claude.json';" +
        "const j=fs.existsSync(p)?JSON.parse(fs.readFileSync(p,'utf8')):{};" +
        "j.hasCompletedOnboarding=true;" +
        "fs.writeFileSync(p,JSON.stringify(j,null,2),{mode:0o600});";

    /// <summary>
    /// Exits 0 when the volume holds a login claude can still use. Reads the file instead of asking
    /// <c>claude auth status</c>, which would mean installing claude on every check, and which
    /// rewrites the credential when the token has expired. It cannot see a login that was revoked on
    /// Anthropic's side; claude blanks the token the first time that is refused, and then this says no.
    /// </summary>
    private const string CheckScript =
        "const c=JSON.parse(require('fs').readFileSync('" + ConfigDir + "/.credentials.json','utf8')).claudeAiOauth||{};" +
        "const live=c.refreshToken?!(c.refreshTokenExpiresAt<Date.now()):c.expiresAt>Date.now();" +
        "process.exit(c.accessToken&&live?0:1);";

    /// <summary>
    /// What runs inside the one-off container. Two things it must not get wrong:
    /// npm's global prefix is root-owned, so the install has to happen as root -- but claude then has
    /// to run as **uid 1000**, because that is the user a job's agent pane runs as and claude rewrites
    /// its credential file on every OAuth refresh. A volume seeded by root comes back as
    /// <c>Permission denied</c> on refresh, which surfaces in the job as "OAuth session expired" and
    /// sends you chasing a stale token that is in fact perfectly good.
    /// The exit code is the answer to "is this volume logged in now", so a caller can trust 0.
    /// </summary>
    private static readonly string LoginScript =
        "echo 'Fetching Claude Code. This can take a few minutes.'; " +
        // Not redirected: npm shows that it is working only when both stdout and stderr are a terminal.
        "npm install -g @anthropic-ai/claude-code --no-fund --no-audit --no-update-notifier --loglevel=error || " +
        "{ echo 'Claude Code could not be installed. See the npm error above.' >&2; exit 1; }; " +
        "mkdir -p " + ConfigDir + " && chown -R node:node " + ConfigDir + " || exit 1; " +
        AsNode("claude auth login --claudeai") + " || exit 1; " +
        AsNode(NodeEval(SeedOnboardingScript)) + " || exit 1; " +
        AsNode("claude auth status") + " >/dev/null || " +
        "{ echo 'Claude is not logged in.' >&2; exit 1; }";

    private static string AsNode(string command) =>
        $"su node -c \"CLAUDE_CONFIG_DIR={ConfigDir} {command}\"";

    /// <summary>
    /// <c>node -e</c> for a script that has to get through several shells. Base64 has no spaces,
    /// quotes or dollar signs, so nothing on the way can take it apart.
    /// </summary>
    private static string NodeEval(string script) => $"node -e '{EvalFirstArgument}' {Encode(script)}";

    private const string EvalFirstArgument = "eval(atob(process.argv[1]))";

    private static string Encode(string script) => Convert.ToBase64String(Encoding.UTF8.GetBytes(script));

    /// <summary>
    /// The <c>docker</c> argv (without the executable name) that opens the login container for
    /// <paramref name="volumeName"/>. Single source of truth for both the local and the ssh form.
    /// </summary>
    public static IReadOnlyList<string> BuildDockerArgs(string volumeName)
    {
        ArgumentNullException.ThrowIfNull(volumeName);

        return new[]
        {
            "run", "-it", "--rm",
            "-v", $"{volumeName}:{ConfigDir}",
            "-e", $"CLAUDE_CONFIG_DIR={ConfigDir}",
            RemoteImage,
            "bash", "-c", LoginScript,
        };
    }

    /// <summary>Runs the login container against the local Docker daemon (no SSH target).</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) BuildLocal(string volumeName) =>
        ("docker", BuildDockerArgs(volumeName));

    /// <summary>
    /// Builds the ssh argv. <paramref name="keyPath"/> is the caller's already-resolved key path
    /// (either <see cref="SshTarget.KeyPath"/> directly, or a <c>MaterializedKey.Path</c> for a
    /// pks-held key) -- null/empty omits <c>-i</c> and lets ssh use its own default identity
    /// resolution, matching <c>SshConnectCommand</c>'s convention.
    /// </summary>
    public static (string FileName, IReadOnlyList<string> Arguments) Build(SshTarget target, string volumeName, string? keyPath)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(volumeName);

        var args = new List<string>
        {
            "-t",
            "-o", "StrictHostKeyChecking=no",
            "-p", target.Port.ToString(),
        };

        if (!string.IsNullOrEmpty(keyPath))
        {
            args.Add("-o");
            args.Add("IdentitiesOnly=yes");
            args.Add("-i");
            args.Add(keyPath);
        }

        args.Add($"{target.Username}@{target.Host}");
        args.Add(BuildRemoteCommand(volumeName));

        return ("ssh", args);
    }

    /// <summary>
    /// The <c>docker</c> argv behind <c>--check</c>. No terminal, no network and a read-only mount: it
    /// may run beside a job that is using the volume. No element holds a space or a quote.
    /// </summary>
    public static IReadOnlyList<string> BuildLocalCheck(string volumeName) =>
    [
        "run", "--rm", "--network", "none",
        "-v", $"{volumeName}:{ConfigDir}:ro",
        RemoteImage, "node", "-e", EvalFirstArgument, Encode(CheckScript),
    ];

    private static string BuildRemoteCommand(string volumeName) =>
        "docker " + string.Join(" ", BuildDockerArgs(volumeName).Select(ShellQuote));

    /// <summary>
    /// Quotes one argv element for the remote shell. ssh concatenates its command words and hands the
    /// result to a shell on the far side, so the login script -- which contains spaces and its own
    /// double quotes -- has to survive that trip as a single word.
    /// </summary>
    private static string ShellQuote(string arg) =>
        Regex.IsMatch(arg, @"^[A-Za-z0-9_@%+=:,./-]+$")
            ? arg
            : "'" + arg.Replace("'", "'\\''") + "'";
}
