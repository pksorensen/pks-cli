namespace PKS.Infrastructure.Services.Runner;

/// <summary>What a Linux runner host must do before it can install the devcontainer CLI.</summary>
public enum NodeSetupAction
{
    /// <summary>Node is new enough; npm can install the devcontainer CLI.</summary>
    Ready,
    /// <summary>Node is missing or too old, and this is root on an apt system: NodeSource can fix it.</summary>
    InstallWithApt,
    /// <summary>Node is missing or too old, and pks will not install it here: print the commands.</summary>
    Instructions,
}

/// <summary>
/// The Node.js the devcontainer CLI needs, and how a runner host gets it.
/// </summary>
/// <remarks>
/// <c>@devcontainers/cli</c> 0.93.0 declares <c>engines.node &gt;=22.12.0</c>. Ubuntu 24.04's own
/// <c>nodejs</c> package is 18.19, so "npm is on PATH" is not the same as "npm can install the CLI",
/// and the apt package is not an answer either. The old runner box runs NodeSource 22, which is
/// what <see cref="AptInstallScript"/> installs, and what the WSL path in <see cref="WslSetup"/>
/// already used.
/// </remarks>
public static class NodeRuntime
{
    public static readonly Version Minimum = new(22, 12, 0);

    public const string MinimumText = "22.12";

    /// <summary>Installs NodeSource's Node 22 unless a new enough node is already on PATH. Runs as root.</summary>
    public const string AptInstallScript =
        "if ! command -v node >/dev/null || ! node -e 'const [a,b]=process.versions.node.split(\".\").map(Number); process.exit(a > 22 || (a === 22 && b >= 12) ? 0 : 1)'; then " +
        "curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && apt-get install -y nodejs; fi";

    /// <summary>Whether the output of <c>node --version</c> names a Node the devcontainer CLI accepts.</summary>
    public static bool IsSufficient(string? nodeVersionOutput)
    {
        var text = nodeVersionOutput?.Trim().TrimStart('v', 'V');
        if (string.IsNullOrEmpty(text)) return false;
        var dash = text.IndexOf('-');
        if (dash > 0) text = text[..dash];
        return Version.TryParse(text, out var v) && v >= Minimum;
    }

    /// <param name="nodeVersionOutput">Output of <c>node --version</c>, or null when node is not on PATH.</param>
    public static NodeSetupAction Plan(string? nodeVersionOutput, bool isRoot, bool hasApt)
    {
        if (IsSufficient(nodeVersionOutput)) return NodeSetupAction.Ready;
        return isRoot && hasApt ? NodeSetupAction.InstallWithApt : NodeSetupAction.Instructions;
    }
}
