using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Brain.Sessions;

/// What both Wrapped and Tråde need to know about sessions on this machine
/// right now: which are open, which VS Code tab each had, which prompts were
/// typed by a person, and which sessions a machine started on its own.
/// Extracted from WrappedSelector (Tråde contract §9.2).
public sealed class SessionLiveState(string? home = null)
{
    public const int MinPrompts = 3;

    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// Harness output that lands in the prompt stream without being typed.
    private static readonly Regex NotTyped = new(
        @"^\s*(This session is being continued|<task-notification|<command-|<local-command|Caveat:|"
      + @"\[Request interrupted|<system-reminder|<bash-|<user-prompt-submit-hook|<teammate-message|"
      + @"Base directory for this skill|<pasted_content[^>]*>\s*$)",
        RegexOptions.Compiled);

    /// Sessions that a machine started: runner jobs, scratch directories.
    public static readonly Regex AutoSlug = new(@"^-tmp-|pks-runner|runner-jobs|-scratchpad|claude-\d+", RegexOptions.Compiled);

    public static bool IsTyped(string? text) => !string.IsNullOrWhiteSpace(text) && !NotTyped.IsMatch(text);

    /// Subagent transcripts and other machine-made sessions.
    public static bool IsAgentId(string id) => id.StartsWith("agent-", StringComparison.Ordinal);

    /// Claude Code sessions whose process is alive right now, from
    /// `~/.claude/sessions/<pid>.json`. Background (`kind: "bg"`) sessions are not
    /// "open" in the sense the owner means, as in the prototype's `running()`.
    /// On Linux a recorded `procStart` must match field 22 of `/proc/<pid>/stat`,
    /// so a pid the kernel has since handed to another process is not "open".
    public HashSet<string> OpenSessions(string? procRoot = null) =>
        OpenEntries(procRoot).Select(e => e.SessionId).ToHashSet(StringComparer.Ordinal);

    /// The session files behind <see cref="OpenSessions"/>.
    public IEnumerable<ClaudeSessionEntry> OpenEntries(string? procRoot = null)
    {
        foreach (var e in SessionEntries())
        {
            if (e.Kind == "bg") continue;
            bool alive;
            try { alive = Alive(e.Pid, e.ProcStart, procRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { alive = false; }
            if (alive) yield return e;
        }
    }

    /// When a transcript was last written, as `last` is sent; 0 when it is not there.
    public static long Mtime(string path)
    {
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds() : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// Every parseable `~/.claude/sessions/<pid>.json`, unvalidated: whether the pid
    /// is alive is the caller's question (the inbox asks it more strictly than
    /// <see cref="OpenSessions"/> does). Only `*.json` is enumerated; the
    /// `<pid>.<hex>.key` files beside them are never opened.
    public IReadOnlyList<ClaudeSessionEntry> SessionEntries()
    {
        var list = new List<ClaudeSessionEntry>();
        var dir = Path.Combine(_home, ".claude", "sessions");
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            if (!file.EndsWith(".json", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                if (!r.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out var pid) || pid <= 0) continue;
                var sid = Str(r, "sessionId");
                if (sid.Length == 0) continue;
                var peer = r.TryGetProperty("peerProtocol", out var pp)
                    ? pp.ValueKind switch
                    {
                        JsonValueKind.Number => pp.GetRawText(),
                        JsonValueKind.String => pp.GetString() ?? "",
                        _ => "",
                    }
                    : "";
                list.Add(new ClaudeSessionEntry(pid, sid, Str(r, "procStart"), Str(r, "cwd"), Str(r, "kind"),
                    Str(r, "messagingSocketPath"), peer));
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return list;
    }

    private static bool Alive(int pid, string procStart, string? procRoot)
    {
        if (procRoot is not null || OperatingSystem.IsLinux())
        {
            var root = procRoot ?? "/proc";
            var statPath = Path.Combine(root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "stat");
            if (!File.Exists(statPath)) return false;
            if (procStart.Length == 0) return true;
            return ProcStart(File.ReadAllText(statPath)) == procStart;
        }

        return ProcessAlive(pid);
    }

    /// Field 22 (starttime) of `/proc/<pid>/stat`. The command name in field 2
    /// may contain spaces and parentheses, so fields are counted after the last `)`.
    public static string ProcStart(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return "";
        var rest = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // rest[0] is field 3 (state); field 22 is rest[19].
        return rest.Length > 19 ? rest[19] : "";
    }

    private static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static readonly Regex GenericTab = new(
        @"^(zsh|bash|sh|fish|dash|ksh|tmux|node|python3?|pwsh|powershell|cmd|claude|terminal)( \(.*\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// The VS Code tab name each session last had, as the notch extension records
    /// it. Read-only: this never prunes the snapshot folder.
    public Dictionary<string, string> TabNames()
    {
        var best = new Dictionary<string, (string Name, string At)>(StringComparer.Ordinal);
        var dir = Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_SNAPDIR")
            ?? Path.Combine(_home, ".claude", "session-snapshots"), "vscode-terminals");
        if (!Directory.Exists(dir)) return [];
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (!doc.RootElement.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Object) continue;
                foreach (var s in sessions.EnumerateObject())
                {
                    if (s.Value.ValueKind != JsonValueKind.Object) continue;
                    var name = Str(s.Value, "name");
                    var at = s.Value.TryGetProperty("seenAt", out var a) ? a.ToString() : "";
                    if (name.Length == 0 || GenericTab.IsMatch(name)) continue;
                    if (!best.TryGetValue(s.Name, out var cur) || string.CompareOrdinal(at, cur.At) > 0)
                        best[s.Name] = (name, at);
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        return best.ToDictionary(b => b.Key, b => b.Value.Name, StringComparer.Ordinal);
    }

    /// Claude's last substantial reply, from the transcript's final 3 MB.
    /// Model input only: never stored, never uploaded.
    public static string LastReply(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
        try
        {
            using var fs = File.OpenRead(path);
            var start = Math.Max(0, fs.Length - 3_000_000);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            var lines = sr.ReadToEnd().Split('\n');
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (!line.Contains("\"type\":\"assistant\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True) continue;
                    if (!r.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var content)
                        || content.ValueKind != JsonValueKind.Array) continue;
                    var text = string.Join(" ", content.EnumerateArray()
                        .Where(c => c.ValueKind == JsonValueKind.Object && Str(c, "type") == "text")
                        .Select(c => Str(c, "text")));
                    if (text.Length > 80) return text.Length > 1500 ? text[..1500] : text;
                }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }

        return "";
    }

    /// The title Claude Code itself gave the session: the last `custom-title`
    /// (the owner's own rename) wins over the last `ai-title`.
    public static string ClaudeTitle(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
        string custom = "", ai = "";
        try
        {
            using var sr = new StreamReader(path);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!line.Contains("-title\"", StringComparison.Ordinal)) continue;
                if (!line.Contains("\"type\":\"custom-title\"", StringComparison.Ordinal)
                    && !line.Contains("\"type\":\"ai-title\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (Str(r, "type") == "custom-title" && Str(r, "customTitle") is { Length: > 0 } c) custom = c;
                    else if (Str(r, "type") == "ai-title" && Str(r, "aiTitle") is { Length: > 0 } a) ai = a;
                }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }

        return custom.Length > 0 ? custom : ai;
    }

    internal static string Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}

/// One `~/.claude/sessions/<pid>.json` as Claude Code wrote it. The `status`
/// field (busy/idle) is deliberately not read: nothing here may upload it.
public sealed record ClaudeSessionEntry(
    int Pid,
    string SessionId,
    string ProcStart,
    string Cwd,
    string Kind,
    string MessagingSocketPath,
    string PeerProtocol);
