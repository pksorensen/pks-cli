using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

public sealed record InboxAllowEntry(string? Cwd, string? Session);

/// `inbox-policy.json` as read (§4). Only <see cref="InboxPolicyStore"/> builds it.
public sealed record InboxPolicy(bool Remote, IReadOnlyList<InboxAllowEntry> Allow);

/// Why a policy check said no, or null for yes.
public sealed record InboxPolicyVerdict(bool Allowed, string? Reason, string Detail)
{
    public static readonly InboxPolicyVerdict Yes = new(true, null, "allowed");
    public static InboxPolicyVerdict No(string reason, string detail) => new(false, reason, detail);
}

/// The local, default-deny opt-in (§4). Read from disk for every decision; the
/// platform has no way to write it. Missing, unreadable, malformed, writable by
/// others or owned by someone else all mean deny.
public sealed class InboxPolicyStore(string path, IUnixFs? fs = null, Func<string, string?>? realpath = null)
{
    private readonly IUnixFs _fs = fs ?? UnixFs.Instance;
    private readonly Func<string, string?> _realpath = realpath ?? RealPath;

    public string Path { get; } = path;

    /// The policy if it can be trusted, else null with the reason in <paramref name="why"/>.
    public InboxPolicy? Load(out string why)
    {
        why = "";
        var st = _fs.Lstat(Path);
        if (st is null) { why = "no policy file"; return null; }
        if (st.Kind != UnixFileKind.Regular) { why = "policy file is not a regular file"; return null; }
        var uid = _fs.CurrentUid();
        if (uid is null || st.Uid != uid) { why = "policy file is not owned by this user"; return null; }
        if (st.GroupOrOtherWritable) { why = "policy file is writable by group/other"; return null; }

        string text;
        try { text = File.ReadAllText(Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { why = "policy file is unreadable"; return null; }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject o) { why = "policy file is not a JSON object"; return null; }
            if (o.TryGetPropertyValue("v", out var v) && !(v is JsonValue vv && vv.TryGetValue<int>(out var n) && n == 1))
            {
                why = "policy file has an unknown version"; return null;
            }

            var remote = o.TryGetPropertyValue("remote", out var r) && r is JsonValue rv && rv.TryGetValue<bool>(out var b) && b;
            var allow = new List<InboxAllowEntry>();
            if (o.TryGetPropertyValue("allow", out var a) && a is JsonArray arr)
                foreach (var item in arr)
                {
                    if (item is not JsonObject e) continue;
                    var cwd = e.TryGetPropertyValue("cwd", out var c) && c is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : null;
                    var ses = e.TryGetPropertyValue("session", out var s) && s is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : null;
                    if (cwd is { Length: > 0 } && cwd.StartsWith('/')) allow.Add(new InboxAllowEntry(cwd, null));
                    else if (ses is { Length: > 0 } && SessionsJson.IdPattern.IsMatch(ses)) allow.Add(new InboxAllowEntry(null, ses));
                }

            return new InboxPolicy(remote, allow);
        }
        catch (JsonException) { why = "policy file is not valid JSON"; return null; }
    }

    /// Decide for one session, reading the file now.
    public InboxPolicyVerdict Check(string sessionId, string cwd)
    {
        var p = Load(out var why);
        if (p is null) return InboxPolicyVerdict.No(InboxReason.PolicyOff, why);
        if (!p.Remote) return InboxPolicyVerdict.No(InboxReason.PolicyOff, "remote is not true");
        return Matches(p, sessionId, cwd) ? InboxPolicyVerdict.Yes : InboxPolicyVerdict.No(InboxReason.NotAllowed, "no allow entry matches");
    }

    public bool Matches(InboxPolicy p, string sessionId, string cwd)
    {
        string? realCwd = null;
        foreach (var e in p.Allow)
        {
            if (e.Session is { } s && string.Equals(s, sessionId, StringComparison.Ordinal)) return true;
            if (e.Cwd is not { } allowed || cwd.Length == 0 || !cwd.StartsWith('/')) continue;
            realCwd ??= _realpath(cwd);
            var root = _realpath(allowed);
            if (realCwd is null || root is null) continue;
            if (IsAtOrBelow(realCwd, root)) return true;
        }

        return false;
    }

    /// On a path-segment boundary: `/a/app` covers `/a/app/x`, never `/a/app2`.
    public static bool IsAtOrBelow(string path, string root)
    {
        path = path.TrimEnd('/');
        root = root.TrimEnd('/');
        if (root.Length == 0) return path.StartsWith('/'); // "/" itself
        return path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// Every symlink resolved, including intermediate ones; null when the path does not exist.
    public static string? RealPath(string path)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cur = "/";
            for (var i = 0; i < parts.Length; i++)
            {
                var next = System.IO.Path.Combine(cur, parts[i]);
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (!info.Exists) return null;
                var hops = 0;
                while (info.LinkTarget is not null)
                {
                    if (++hops > 40) return null;
                    var target = info.ResolveLinkTarget(returnFinalTarget: false);
                    if (target is null) return null;
                    var abs = System.IO.Path.IsPathRooted(info.LinkTarget) ? info.LinkTarget : System.IO.Path.Combine(cur, info.LinkTarget);
                    var resolved = RealPath(abs);
                    if (resolved is null) return null;
                    next = resolved;
                    info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                }

                cur = next;
            }

            return cur;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // ── writes (CLI only) ────────────────────────────────────────────────────

    public InboxPolicy LoadForEdit()
    {
        if (!File.Exists(Path)) return new InboxPolicy(false, []);
        var p = Load(out var why);
        if (p is null) throw new InvalidOperationException($"{Path}: {why}. Fix or delete it, then try again.");
        return p;
    }

    public void Save(InboxPolicy p)
    {
        var o = new JsonObject
        {
            ["v"] = 1,
            ["remote"] = p.Remote,
            ["allow"] = new JsonArray(p.Allow.Select(a => (JsonNode)(a.Cwd is { } c
                ? new JsonObject { ["cwd"] = c }
                : new JsonObject { ["session"] = a.Session })).ToArray()),
        };
        InboxFiles.WritePrivate(Path, o.ToJsonString(new JsonSerializerOptions(InboxJson.Options) { WriteIndented = true }) + "\n");
    }

    public void EnsureDefault()
    {
        if (!File.Exists(Path)) Save(new InboxPolicy(false, []));
    }
}

public static class InboxFiles
{
    /// Mode 0600 from the first byte, then an atomic rename into place.
    public static void WritePrivate(string path, string content)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        if (!OperatingSystem.IsWindows())
        {
            using (File.Create(tmp)) { }
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
