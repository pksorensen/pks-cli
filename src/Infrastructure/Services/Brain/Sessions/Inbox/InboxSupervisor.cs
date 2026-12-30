namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

/// Who to listen as. Compared by value: any difference means a new listener.
public sealed record InboxTarget(string Token, string Machine, string Server)
{
    /// Redacted on purpose.
    public override string ToString() => $"inbox target {Machine}";
}

public enum InboxListenEnd
{
    Stopped,
    /// 409 `listener_replaced`: another listener took this machine over.
    Replaced,
    /// 401/403.
    Refused,
}

public sealed class InboxSupervisorOptions
{
    public TimeSpan CredentialEvery { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan LockRetry { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(60);
}

/// The inbox part of `watch` (inbox.md §0.2.3): a listener while there is a credential
/// for one. `.inbox.lock` is held only while a listener runs, so `inbox connect` can
/// always get in when this one is waiting.
public sealed class InboxSupervisor(
    Func<InboxTarget?> target,
    InboxStore store,
    Func<InboxTarget, CancellationToken, Task<InboxListenEnd>> listen,
    Action<string>? log = null,
    Action<string>? warn = null,
    InboxSupervisorOptions? options = null)
{
    private readonly InboxSupervisorOptions _o = options ?? new InboxSupervisorOptions();

    public async Task RunAsync(CancellationToken ct)
    {
        InboxTarget? parked = null; // refused or replaced: not used again until it changes
        var saidLocked = false;
        string? saidError = null;
        var backoff = _o.CredentialEvery;
        while (!ct.IsCancellationRequested)
        {
            var t = target();
            if (t is null || t == parked)
            {
                await Task.Delay(_o.CredentialEvery, ct);
                continue;
            }

            parked = null;
            InboxListenEnd end;
            var started = DateTimeOffset.UtcNow;
            var changed = false;
            using (var lk = store.TryLock())
            {
                if (lk is null)
                {
                    if (!saidLocked) log?.Invoke("messages: another program on this machine receives them; checking again every minute");
                    saidLocked = true;
                    await Task.Delay(_o.LockRetry, ct);
                    continue;
                }

                saidLocked = false;
                store.WriteHolder("watch");
                try
                {
                    (end, changed) = await ListenAsync(t, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (saidError != ex.Message) warn?.Invoke($"messages: {ex.Message}; trying again");
                    saidError = ex.Message;
                    end = InboxListenEnd.Stopped;
                }
                finally
                {
                    store.ClearHolder();
                }
            }

            if (ct.IsCancellationRequested) return;
            if (changed || DateTimeOffset.UtcNow - started > _o.MaxBackoff)
            {
                backoff = _o.CredentialEvery;
                saidError = null;
            }

            if (changed) continue;

            switch (end)
            {
                case InboxListenEnd.Refused:
                    parked = t;
                    warn?.Invoke("messages: the server refused the inbox token; waiting for a new one (pks brain sessions inbox connect)");
                    break;
                case InboxListenEnd.Replaced:
                    parked = t;
                    warn?.Invoke("messages: another listener took over this machine; restart watch to take it back");
                    break;
                default:
                    await Task.Delay(backoff, ct);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _o.MaxBackoff.Ticks));
                    break;
            }
        }
    }

    private async Task<(InboxListenEnd End, bool Changed)> ListenAsync(InboxTarget t, CancellationToken ct)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Task.Run(() => listen(t, run.Token), CancellationToken.None);
        var changed = false;
        while (!task.IsCompleted && !run.IsCancellationRequested)
        {
            await Task.WhenAny(task, Task.Delay(_o.CredentialEvery, run.Token));
            if (task.IsCompleted || run.IsCancellationRequested) break;
            bool same;
            try { same = target() == t; }
            catch (Exception) { same = true; } // unreadable right now is not a change
            if (same) continue;
            log?.Invoke("messages: the inbox token changed; starting again with the new one");
            changed = true;
            await run.CancelAsync();
        }

        try { return (await task, changed); }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { return (InboxListenEnd.Stopped, changed); }
    }
}
