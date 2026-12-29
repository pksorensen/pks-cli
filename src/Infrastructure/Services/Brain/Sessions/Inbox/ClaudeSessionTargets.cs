using System.Globalization;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

/// A Claude Code session that passed every check of §9.2 and §9.3 (except the
/// connect itself, which only the delivery does).
public sealed record ClaudeTarget(ClaudeSessionEntry Entry);

public sealed record TargetVerdict(ClaudeTarget? Target, string? Reason, string Detail)
{
    public static TargetVerdict Ok(ClaudeTarget t) => new(t, null, "ok");
    public static TargetVerdict Fail(string reason, string detail) => new(null, reason, detail);
}

/// Finds and validates the live Claude Code session a message is for (§9.2, §9.3).
/// The socket path comes only from the session's own file; it is never built and
/// never taken from another process's environment.
public sealed class ClaudeSessionTargets(string home, IUnixFs? fs = null, string? procRoot = null)
{
    private readonly IUnixFs _fs = fs ?? UnixFs.Instance;
    private readonly string _procRoot = procRoot ?? "/proc";
    private readonly SessionLiveState _live = new(home);

    public string Home { get; } = home;

    public IReadOnlyList<ClaudeSessionEntry> Entries() => _live.SessionEntries();

    public TargetVerdict Find(string sessionId) => Find(sessionId, Entries());

    public TargetVerdict Find(string sessionId, IReadOnlyList<ClaudeSessionEntry> entries)
    {
        // Several files may name one session (a pid that was resumed); a live one wins.
        TargetVerdict? last = null;
        foreach (var e in entries.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal)))
        {
            var v = Validate(e);
            if (v.Target is not null) return v;
            if (last is null || last.Reason == InboxReason.SessionGone) last = v;
        }

        return last ?? TargetVerdict.Fail(InboxReason.SessionGone, "no session file");
    }

    public TargetVerdict Validate(ClaudeSessionEntry e)
    {
        if (!SessionsJson.IdPattern.IsMatch(e.SessionId)) return TargetVerdict.Fail(InboxReason.TargetInvalid, "bad session id");
        var procDir = Path.Combine(_procRoot, e.Pid.ToString(CultureInfo.InvariantCulture));
        var linuxLike = OperatingSystem.IsLinux() || _procRoot != "/proc";
        if (!linuxLike) return TargetVerdict.Fail(InboxReason.TargetInvalid, "process checks need Linux /proc");

        if (!Directory.Exists(procDir)) return TargetVerdict.Fail(InboxReason.SessionGone, "pid not running");
        // Fail closed: without a recorded procStart a reused pid could not be told apart.
        if (e.ProcStart.Length == 0) return TargetVerdict.Fail(InboxReason.TargetInvalid, "no procStart recorded");
        {
            string stat;
            try { stat = File.ReadAllText(Path.Combine(procDir, "stat")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return TargetVerdict.Fail(InboxReason.TargetInvalid, "procStart not verifiable");
            }

            if (SessionLiveState.ProcStart(stat) != e.ProcStart)
                return TargetVerdict.Fail(InboxReason.TargetInvalid, "procStart mismatch (pid reused)");
        }

        var me = _fs.CurrentUid();
        if (me is null || _fs.ProcessUid(e.Pid, _procRoot) != me)
            return TargetVerdict.Fail(InboxReason.TargetInvalid, "process belongs to another user");

        if (e.Kind == "bg") return TargetVerdict.Fail(InboxReason.DeliveryUnsupported, "background session");
        if (e.MessagingSocketPath.Length == 0) return TargetVerdict.Fail(InboxReason.SocketUnavailable, "no messagingSocketPath");
        return CheckSocket(e.MessagingSocketPath, me.Value) is { } bad
            ? TargetVerdict.Fail(InboxReason.TargetInvalid, bad)
            : TargetVerdict.Ok(new ClaudeTarget(e));
    }

    /// §9.3. Null when the path is acceptable, else why not.
    public string? CheckSocket(string socketPath, uint uid)
    {
        if (!socketPath.StartsWith('/')) return "socket path is not absolute";
        var st = _fs.Lstat(socketPath);
        if (st is null) return "socket missing";
        if (st.Kind == UnixFileKind.Symlink) return "socket is a symlink";
        if (st.Kind != UnixFileKind.Socket) return "not a socket";
        if (st.Uid != uid) return "socket owned by another user";
        var parent = Path.GetDirectoryName(socketPath);
        if (parent is null) return "socket has no parent directory";
        var ps = _fs.Lstat(parent);
        if (ps is null || ps.Kind != UnixFileKind.Directory) return "socket directory is not a directory";
        if (ps.Uid != uid) return "socket directory owned by another user";
        if (ps.GroupOrOtherWritable) return "socket directory is writable by group/other";
        return null;
    }
}
