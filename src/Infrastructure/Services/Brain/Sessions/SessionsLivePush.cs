namespace PKS.Infrastructure.Services.Brain.Sessions;

/// The one server call the live push makes. False = 404 `no_slice`.
public interface ISessionsLiveApi
{
    Task<bool> PutLiveAsync(SessionsLive live, CancellationToken ct);
}

public sealed class SessionsLivePushOptions
{
    /// Only `last` moved: at most one PUT per this long.
    public TimeSpan LastEvery { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan EarlyTickEvery { get; init; } = TimeSpan.FromSeconds(60);

    /// A tick's own upload waits for a PUT in flight, so it gets far less than the client's own timeout.
    public TimeSpan PutTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// A session file caught half-written looks like a closed session; read again after this long.
    public TimeSpan ConfirmClosedAfter { get; init; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// Early ticks spent on one open session that stays out of the slice. After that the
    /// regular ticks are enough: they read it too, and may be dropping it for good.
    public int EarlyTicksPerSession { get; init; } = 3;
}

[Flags]
public enum LiveRound
{
    Nothing = 0,
    Sent = 1,
    EarlyTick = 2,
    /// A tick is uploading, here or in another process: nothing was done.
    Busy = 4,
    Failed = 8,
}

/// Open/closed and "last active" between two ticks (inbox.md §0.2.2). Reads
/// `~/.claude/sessions/*.json` and stats the open sessions' transcripts: no
/// transcript is opened and nothing is discovered.
public sealed class SessionsLivePush(
    SessionsStore store,
    string home,
    ISessionsLiveApi api,
    Action requestTick,
    Func<DateTimeOffset>? clock = null,
    Action<string>? log = null,
    SessionsLivePushOptions? options = null,
    string? procRoot = null)
{
    private readonly SessionsLivePushOptions _o = options ?? new SessionsLivePushOptions();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly SessionLiveState _state = new(home);
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _early = new(StringComparer.Ordinal);
    private (long Mtime, long Bytes) _serverStamp;
    private (long Mtime, long Bytes) _cursorStamp;
    private SessionsServerState? _server;
    private Dictionary<string, string> _cursorPaths = new(StringComparer.Ordinal);
    private SessionsLive _sent = new();
    private DateTimeOffset _lastPut = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEarly = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;
    private int _failures;
    private bool _sliceLost;

    /// One look, and at most one PUT. Throws only when <paramref name="ct"/> is cancelled.
    public async Task<LiveRound> RoundAsync(CancellationToken ct)
    {
        try
        {
            return await LookAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Failed(ex);
            return LiveRound.Failed;
        }
    }

    private async Task<LiveRound> LookAsync(CancellationToken ct)
    {
        var now = _clock();
        LoadServer();
        if (_server is null)
        {
            // No slice on the server that we know of: only a tick can change that.
            if (!_sliceLost || !EarlyAllowed(now)) return LiveRound.Nothing;
            _sliceLost = false;
            return RequestTick(now);
        }

        var open = Open();
        if (_sent.Open.Any(id => !open.ContainsKey(id)))
        {
            await Task.Delay(_o.ConfirmClosedAfter, ct);
            foreach (var (id, e) in Open()) open.TryAdd(id, e);
        }

        foreach (var id in _paths.Keys.Where(k => !open.ContainsKey(k)).ToList()) _paths.Remove(id);
        foreach (var id in _early.Keys.Where(k => !open.ContainsKey(k)).ToList()) _early.Remove(id);

        var missing = new List<string>();
        foreach (var (id, e) in open)
        {
            var path = TranscriptPath(e);
            var mtime = path is null ? 0 : SessionLiveState.Mtime(path);
            if (_server.Slice.ContainsKey(id)) _seen[id] = Math.Max(mtime, _seen.GetValueOrDefault(id));
            else if (mtime > 0 && MayEnterSlice(id, path!)) missing.Add(id);
        }

        var body = Body(open.Keys);
        var openChanged = !body.Open.ToHashSet(StringComparer.Ordinal).SetEquals(_sent.Open);
        var lastChanged = body.Last.Any(l => l.Value > Held(l.Key));
        var put = now >= _retryAt && (openChanged || (lastChanged && now - _lastPut >= _o.LastEvery));
        var early = missing.Count > 0 && EarlyAllowed(now);
        if (!put && !early) return LiveRound.Nothing;

        // A tick's live PUT must not cross ours, and what it just sent is newer than what we compared with.
        using var lk = store.TryUploadLock();
        if (lk is null || Stamp(store.ServerStatePath) != _serverStamp) return LiveRound.Busy;

        var res = LiveRound.Nothing;
        if (put) res |= await PutAsync(body, now, ct);
        if (_sliceLost && EarlyAllowed(now))
        {
            _sliceLost = false;
            res |= RequestTick(now);
        }
        else if (early && EarlyAllowed(now))
        {
            foreach (var id in missing) _early[id] = _early.GetValueOrDefault(id) + 1;
            res |= RequestTick(now);
        }

        return res;
    }

    private async Task<LiveRound> PutAsync(SessionsLive body, DateTimeOffset now, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_o.PutTimeout);
        try
        {
            _lastPut = now;
            if (!await api.PutLiveAsync(body, limit.Token))
            {
                // The server lost the slice; a tick re-sends it once the diff base is gone.
                store.ClearBundle();
                _server = null;
                _sliceLost = true;
                return LiveRound.Failed;
            }

            _sent = body;
            // For the next tick, which must not move `last` back, and for the next watch.
            _server!.Live = body;
            store.SaveServerState(_server);
            _serverStamp = Stamp(store.ServerStatePath);
            if (_failures > 0) log?.Invoke("live state: sent again");
            _failures = 0;
            return LiveRound.Sent;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Failed(ex);
            return LiveRound.Failed;
        }
    }

    private void Failed(Exception ex)
    {
        if (_failures++ == 0) log?.Invoke($"live state not sent: {(ex is OperationCanceledException ? "timed out" : ex.Message)}; retrying quietly");
        var wait = TimeSpan.FromSeconds(15 * Math.Pow(2, Math.Min(_failures - 1, 10)));
        _retryAt = _clock() + (wait < _o.MaxBackoff ? wait : _o.MaxBackoff);
    }

    /// The full live state (README §5.3). `last` also covers sessions seen open earlier,
    /// so closing one does not move its `last` back to what the slice says.
    private SessionsLive Body(IEnumerable<string> open)
    {
        var live = new SessionsLive();
        live.Open.AddRange(open.Where(_server!.Slice.ContainsKey).Order(StringComparer.Ordinal));
        foreach (var id in live.Open) live.Last[id] = Math.Max(_server.Slice[id], _seen.GetValueOrDefault(id));
        foreach (var (id, at) in _seen)
        {
            if (live.Last.Count >= 600) break;
            if (_server.Slice.TryGetValue(id, out var slice) && at > slice) live.Last.TryAdd(id, at);
        }

        return live;
    }

    /// What the server shows as `last` now: max(slice, live).
    private long Held(string id) => Math.Max(_server!.Slice.GetValueOrDefault(id), _sent.Last.GetValueOrDefault(id));

    private bool EarlyAllowed(DateTimeOffset now) => now - _lastEarly >= _o.EarlyTickEvery;

    private LiveRound RequestTick(DateTimeOffset now)
    {
        _lastEarly = now;
        requestTick();
        return LiveRound.EarlyTick;
    }

    /// The tick's own exclusions, so a session it always drops does not cost early ticks.
    private bool MayEnterSlice(string id, string path) =>
        SessionsJson.IdPattern.IsMatch(id)
        && !SessionLiveState.IsAgentId(id)
        && !SessionLiveState.AutoSlug.IsMatch(Path.GetFileName(Path.GetDirectoryName(path)) ?? "")
        && _early.GetValueOrDefault(id) < _o.EarlyTicksPerSession;

    private Dictionary<string, ClaudeSessionEntry> Open()
    {
        var map = new Dictionary<string, ClaudeSessionEntry>(StringComparer.Ordinal);
        foreach (var e in _state.OpenEntries(procRoot)) map.TryAdd(e.SessionId, e);
        return map;
    }

    /// Every tick, in any process, rewrites this file with what it sent. So does a push here.
    private void LoadServer()
    {
        var stamp = Stamp(store.ServerStatePath);
        if (stamp == _serverStamp) return;
        _serverStamp = stamp;
        _server = store.LoadServerState();
        if (_server is null) return;
        _sent = _server.Live;
        _sliceLost = false;
        foreach (var id in _seen.Keys.Where(k => !_server.Slice.ContainsKey(k)).ToList()) _seen.Remove(id);
    }

    private string? TranscriptPath(ClaudeSessionEntry e)
    {
        if (_paths.TryGetValue(e.SessionId, out var known) && File.Exists(known)) return known;
        var path = Inbox.ClaudeTranscript.SlugPath(home, e.SessionId, e.Cwd);
        if (path is null || !File.Exists(path)) path = CursorPath(e.SessionId);
        if (path is null) return null;
        _paths[e.SessionId] = path;
        return path;
    }

    /// Where the last tick found it, for a session whose cwd is not its project folder.
    private string? CursorPath(string id)
    {
        var stamp = Stamp(store.CursorPath);
        if (stamp != _cursorStamp)
        {
            _cursorStamp = stamp;
            var prefix = Asf.AsfSource.Claude + ":";
            _cursorPaths = store.LoadCursor().Where(c => c.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(c => c.Key[prefix.Length..], c => c.Value.Path, StringComparer.Ordinal);
        }

        return _cursorPaths.TryGetValue(id, out var p) && File.Exists(p) ? p : null;
    }

    private static (long Mtime, long Bytes) Stamp(string path)
    {
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? (new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds(), f.Length) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }
}
