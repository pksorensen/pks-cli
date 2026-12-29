using System.Collections.Concurrent;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

public sealed class InboxListenerOptions
{
    /// How often a delivered message's transcript is checked for the id line.
    public TimeSpan WatchEvery { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);
    public int PollWait { get; init; } = InboxJson.PollWaitSeconds;
}

/// `pks brain sessions listen` (§5–§7, §9). At most once: a message is written to
/// a socket only straight after its own pull, only after `delivering` is on disk,
/// and never again — there is no retry path for a delivery, only for receipts.
public sealed class InboxListener(
    IInboxApi api,
    InboxStore store,
    InboxPolicyStore policy,
    ClaudeSessionTargets targets,
    ClaudeSocketDriver driver,
    Action<string>? log = null,
    InboxListenerOptions? options = null,
    string? listenerId = null)
{
    private readonly InboxListenerOptions _o = options ?? new InboxListenerOptions();
    private readonly ConcurrentDictionary<string, Task> _background = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private int _exitCode;
    private volatile bool _replaced;

    public string Id { get; } = listenerId ?? InboxJson.NewListenerId();

    private void Log(string line) => log?.Invoke(line);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// Sessions that may receive right now: valid live entry, sound socket, policy yes.
    public List<InboxAgent> ReachableAgents()
    {
        var entries = targets.Entries();
        var list = new List<InboxAgent>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (list.Count >= InboxJson.MaxAgents) break;
            if (!seen.Add(e.SessionId)) continue;
            if (targets.Find(e.SessionId, entries).Target is not { } t) continue;
            if (!policy.Check(t.Entry.SessionId, t.Entry.Cwd).Allowed) continue;
            list.Add(new InboxAgent { Session = t.Entry.SessionId, AgentKind = "claude", Delivery = "peer" });
        }

        return list.OrderBy(a => a.Session, StringComparer.Ordinal).ToList();
    }

    /// The loop. 0 = stopped or replaced, 3 = credential refused.
    public async Task<int> RunAsync(CancellationToken ct)
    {
        using var stopOnCancel = ct.Register(() => _stop.Cancel());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        var backoff = TimeSpan.FromSeconds(1);
        var pollWait = _o.PollWait;
        string? lastAgents = null;
        var lastRegister = DateTimeOffset.MinValue;
        var recovered = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var agents = ReachableAgents();
                    var key = string.Join(",", agents.Select(a => a.Session));
                    if (key != lastAgents || DateTimeOffset.UtcNow - lastRegister >= InboxJson.ReRegisterEvery)
                    {
                        var serverWait = await api.RegisterAsync(new InboxRegistration { Listener = Id, Agents = agents }, token);
                        if (serverWait > 0) pollWait = Math.Min(_o.PollWait, serverWait);
                        if (key != lastAgents) Log($"registered {agents.Count} reachable session(s)");
                        lastAgents = key;
                        lastRegister = DateTimeOffset.UtcNow;
                    }

                    if (!recovered) { Recover(token); recovered = true; }

                    var m = await api.PullAsync(Id, pollWait, token);
                    backoff = TimeSpan.FromSeconds(1);
                    if (m is not null) await HandleAsync(m, token);
                }
                catch (InboxConflictException ex) when (ex.Code == "listener_replaced")
                {
                    Log("another listener took over this machine; exiting");
                    _replaced = true;
                    _stop.Cancel();
                    return 0;
                }
                catch (InboxConflictException ex) when (ex.Code == "no_listener")
                {
                    lastAgents = null; // re-register on the next turn
                }
                catch (InboxCredentialException ex)
                {
                    Log(ex.Message);
                    return 3;
                }
                catch (Exception ex) when (ex is HttpRequestException or InboxServerException or InboxConflictException
                                               or TaskCanceledException && !token.IsCancellationRequested)
                {
                    Log($"server: {ex.Message}; retrying in {backoff.TotalSeconds:0}s");
                    try { await Task.Delay(backoff, token); } catch (OperationCanceledException) { break; }
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _o.MaxBackoff.Ticks));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            try { await Task.WhenAll(_background.Values).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { /* journal recovery handles anything left */ }

            _stop.Cancel();
            if (_exitCode == 0 && !_replaced)
            {
                try
                {
                    using var bye = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await api.UnregisterAsync(Id, bye.Token);
                }
                catch (Exception) { /* best effort; registration goes stale in 90 s */ }
            }
        }

        return _exitCode;
    }

    /// §7.4 steps 1–4 for one freshly leased message. Returns once the write is done;
    /// receipts and the transcript watch carry on in the background.
    public async Task HandleAsync(InboxMessage m, CancellationToken ct)
    {
        if (!InboxJson.MessageId.IsMatch(m.Id) || !InboxJson.LeaseNonce.IsMatch(m.LeaseNonce))
        {
            Log("refused a message with a malformed id or lease");
            return;
        }

        // A second offer of an id is never delivered again, whatever the server says.
        if (store.Load().ContainsKey(m.Id))
        {
            Log($"{m.Id}: already in the journal; not delivered again");
            return;
        }

        var entry = new InboxJournalEntry
        {
            Id = m.Id,
            Session = m.Session,
            Lease = m.LeaseNonce,
            ExpiresAt = m.ExpiresAt,
            State = InboxJournalState.Leased,
        };
        store.Append(entry);

        string? reason = ClaudeSocketDriver.Refuse(m);
        ClaudeTarget? target = null;
        if (reason is null)
        {
            var tv = targets.Find(m.Session);
            if (tv.Target is null) reason = tv.Reason ?? InboxReason.TargetInvalid;
            else target = tv.Target;
        }

        if (reason is null && target is not null)
        {
            var pv = policy.Check(target.Entry.SessionId, target.Entry.Cwd);
            if (!pv.Allowed) reason = pv.Reason ?? InboxReason.NotAllowed;
        }

        if (reason is not null || target is null)
        {
            Finish(entry, InboxStatus.Rejected, reason ?? InboxReason.ListenerError);
            Log($"{m.Id}: rejected ({reason})");
            return;
        }

        var transcript = ClaudeTranscript.Locate(targets.Home, target.Entry.SessionId, target.Entry.Cwd);
        var offset = Math.Max(0, ClaudeTranscript.Size(transcript));
        var line = ClaudeSocketDriver.Line(m.Id, m.Text);
        var outcome = await driver.WriteAsync(target.Entry.MessagingSocketPath, line, () =>
        {
            entry.State = InboxJournalState.Delivering;
            entry.Pid = target.Entry.Pid;
            entry.ProcStart = target.Entry.ProcStart;
            entry.TranscriptOffset = offset;
            store.Append(entry);
        }, ct);

        switch (outcome)
        {
            case SocketWriteOutcome.NotConnected:
                Finish(entry, InboxStatus.Rejected, InboxReason.SocketUnavailable);
                Log($"{m.Id}: rejected (socket_unavailable)");
                return;
            case SocketWriteOutcome.Partial:
                Finish(entry, InboxStatus.Uncertain, null);
                Log($"{m.Id}: write failed after connecting; uncertain");
                return;
        }

        entry.State = InboxStatus.Submitted;
        store.Append(entry);
        Log($"{m.Id}: submitted");
        Background(entry.Id, async bt =>
        {
            await PostAsync(entry, InboxStatus.Submitted, null, final: false, bt);
            await WatchAsync(entry, bt);
        });
    }

    /// §7.4 step 6.
    public void Recover(CancellationToken ct)
    {
        foreach (var e in store.Load().Values.Where(e => !e.Closed))
        {
            var entry = e.Copy();
            switch (entry.State)
            {
                case InboxJournalState.Leased:
                    Finish(entry, InboxStatus.Rejected, InboxReason.ListenerError);
                    break;
                case InboxJournalState.Delivering or InboxStatus.Submitted or InboxStatus.Held:
                    var still = targets.Find(entry.Session).Target is { } t && t.Entry.Pid == entry.Pid && t.Entry.ProcStart == entry.ProcStart;
                    if (still && Now < entry.ExpiresAt) Background(entry.Id, bt => WatchAsync(entry, bt));
                    else Finish(entry, InboxStatus.Uncertain, null);
                    break;
                default: // a final state whose receipt was not confirmed
                    Background(entry.Id, bt => PostAsync(entry, entry.State, entry.Reason, final: true, bt));
                    break;
            }
        }
    }

    /// Waits for running receipts and watches (tests).
    public Task DrainAsync() => Task.WhenAll(_background.Values);

    private async Task WatchAsync(InboxJournalEntry entry, CancellationToken ct)
    {
        var path = targets.Entries().FirstOrDefault(x => x.SessionId == entry.Session) is { } se
            ? ClaudeTranscript.Locate(targets.Home, se.SessionId, se.Cwd)
            : ClaudeTranscript.Locate(targets.Home, entry.Session, "");
        var offset = Math.Max(0, entry.TranscriptOffset);
        var heldPosted = entry.State == InboxStatus.Held;
        while (!ct.IsCancellationRequested && Now < entry.ExpiresAt)
        {
            path ??= ClaudeTranscript.Locate(targets.Home, entry.Session, "");
            if (path is not null)
            {
                var (ev, next) = ClaudeTranscript.Scan(path, offset, entry.Id);
                offset = next;
                if (ev == TranscriptEvidence.Accepted)
                {
                    entry.State = InboxStatus.Accepted;
                    store.Append(entry);
                    Log($"{entry.Id}: accepted");
                    await PostAsync(entry, InboxStatus.Accepted, null, final: true, ct);
                    return;
                }

                if (ev == TranscriptEvidence.Held && !heldPosted)
                {
                    heldPosted = true;
                    entry.State = InboxStatus.Held;
                    store.Append(entry);
                    Log($"{entry.Id}: held for approval at the terminal");
                    await PostAsync(entry, InboxStatus.Held, null, final: false, ct);
                }
            }

            try { await Task.Delay(_o.WatchEvery, ct); } catch (OperationCanceledException) { return; }
        }

        if (ct.IsCancellationRequested) return;

        // One last look, so a line written during the final poll interval still counts.
        if ((path ?? ClaudeTranscript.Locate(targets.Home, entry.Session, "")) is { } lastPath
            && ClaudeTranscript.Scan(lastPath, offset, entry.Id).Evidence == TranscriptEvidence.Accepted)
        {
            entry.State = InboxStatus.Accepted;
            store.Append(entry);
            Log($"{entry.Id}: accepted");
            await PostAsync(entry, InboxStatus.Accepted, null, final: true, ct);
            return;
        }

        entry.State = InboxStatus.Uncertain;
        store.Append(entry);
        Log($"{entry.Id}: no trace in the transcript before it expired; uncertain");
        await PostAsync(entry, InboxStatus.Uncertain, null, final: true, ct);
    }

    private void Finish(InboxJournalEntry entry, string status, string? reason)
    {
        entry.State = status;
        entry.Reason = reason;
        store.Append(entry);
        Background(entry.Id, bt => PostAsync(entry, status, reason, final: true, bt));
    }

    private void Background(string id, Func<CancellationToken, Task> work)
    {
        var token = _stop.Token;
        var prev = _background.TryGetValue(id, out var p) ? p : Task.CompletedTask;
        _background[id] = prev.ContinueWith(_ => work(token), TaskScheduler.Default).Unwrap();
    }

    /// §7.4 step 7: retried with backoff until 2xx, a 409, or `expiresAt + 5 min`.
    private async Task PostAsync(InboxJournalEntry entry, string status, string? reason, bool final, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        var giveUp = entry.ExpiresAt + (long)InboxJson.ReceiptGrace.TotalMilliseconds;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await api.ReceiptAsync(entry.Id, Id, entry.Lease, status, reason, ct);
                Close(entry, status, final);
                return;
            }
            catch (InboxConflictException ex) when (ex.Code == "listener_replaced")
            {
                Log("another listener took over this machine; exiting");
                _replaced = true;
                _stop.Cancel();
                return;
            }
            catch (InboxConflictException ex)
            {
                Log($"{entry.Id}: receipt {status} refused ({ex.Code})");
                Close(entry, status, final: ex.Code is "terminal" or "lease_mismatch" || final);
                return;
            }
            catch (InboxCredentialException ex)
            {
                Log(ex.Message);
                _exitCode = 3;
                _stop.Cancel();
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or InboxServerException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (ex is InboxServerException { Status: 404 })
                {
                    Close(entry, status, final: true);
                    return;
                }

                if (Now > giveUp)
                {
                    Close(entry, status, final: true);
                    return;
                }

                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _o.MaxBackoff.Ticks));
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Close(InboxJournalEntry entry, string status, bool final)
    {
        entry.Posted = status;
        if (final) entry.Closed = true;
        store.Append(entry);
    }
}
