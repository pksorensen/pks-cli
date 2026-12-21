namespace PKS.Infrastructure.Services.Agent.Codex;

/// <summary>What there is to start for Codex on this machine.</summary>
/// <param name="FileName">The program. Null when there is none, and then <paramref name="Problem"/> says why.</param>
/// <param name="Prefix">What comes before the person's own arguments.</param>
public sealed record CodexProgram(string? FileName, IReadOnlyList<string> Prefix, string? Problem)
{
    public const string Missing = "Could not find the codex CLI on PATH. Install it with `npm i -g @openai/codex`.";

    /// <summary>
    /// Finds it. Everywhere but Windows that is the name alone, and the system looks it up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Windows a process can only be started from an executable, and npm installs a script,
    /// <c>codex.cmd</c>. Running that means going through <c>cmd.exe</c>, which reads <c>&amp;</c>,
    /// <c>%</c> and quotes in the arguments its own way, so a prompt could become a command. All the
    /// script does is run Node on <c>codex.js</c>, so that is what is started here instead.
    /// </para>
    /// <para>
    /// The parts of the machine it depends on are arguments, because the rules are for Windows and
    /// have to be testable elsewhere. For the same reason paths are joined here with <c>\</c>.
    /// </para>
    /// </remarks>
    public static CodexProgram Find(bool windows, string? path, string? pathExt, Func<string, bool> fileExists)
    {
        if (!windows) return new CodexProgram("codex", [], null);

        // Only full paths: an entry such as `.` means whatever folder the person happens to be in.
        var folders = (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Trim('"').TrimEnd('\\', '/')).Where(IsFullPath).ToList();
        var extensions = (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.ToLowerInvariant()).ToList();

        string? problem = null;
        foreach (var folder in folders)
            foreach (var extension in extensions)
            {
                // The file npm puts beside it with no extension is a shell script, which Windows cannot run.
                var found = $@"{folder}\codex{extension}";
                if (extension is not (".exe" or ".com" or ".cmd" or ".bat") || !fileExists(found)) continue;
                if (extension is ".exe" or ".com") return new CodexProgram(found, [], null);

                // Beside a global install, and beside a `node_modules\.bin`.
                var script = new[] { $@"{folder}\node_modules\@openai\codex\bin\codex.js", $@"{Parent(folder)}\@openai\codex\bin\codex.js" }
                    .FirstOrDefault(fileExists);
                if (script is null)
                {
                    problem ??= $"Codex is installed as {found}, and I do not find the program that starts. "
                                + "Install it with `npm i -g @openai/codex`, or put the folder of codex.exe on PATH.";
                    continue;
                }

                // The same order as in npm's own script.
                var node = folders.Prepend(folder).Select(f => $@"{f}\node.exe").FirstOrDefault(fileExists);
                if (node is not null) return new CodexProgram(node, [script], null);

                problem ??= $"Codex is installed as {found}, and it needs Node.js. There is no node.exe on PATH.";
            }

        return new CodexProgram(null, [], problem ?? Missing);
    }

    private static bool IsFullPath(string path)
        => path.StartsWith(@"\\", StringComparison.Ordinal)
           || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] is '\\' or '/'));

    private static string Parent(string folder)
        => folder.LastIndexOfAny(['\\', '/']) is > 0 and var cut ? folder[..cut] : folder;
}
