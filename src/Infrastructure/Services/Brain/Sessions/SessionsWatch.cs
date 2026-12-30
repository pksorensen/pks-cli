using PKS.Infrastructure.Services.Brain.Sessions.Inbox;

namespace PKS.Infrastructure.Services.Brain.Sessions;

public sealed class SessionsWatchOptions
{
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan PushEvery { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan RestartAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// Longer than the listener needs to finish its receipts and unregister (2 s + 5 s).
    public TimeSpan ShutdownWait { get; init; } = TimeSpan.FromSeconds(10);
}

/// `pks brain sessions watch` (inbox.md §0.2): the tick, the live push and the
/// inbox in one process. Each runs on its own; what one throws is logged and
/// never reaches the others. Only a tick's exit code 2 or 3 ends the program.
public sealed class SessionsWatch(SessionsWatchOptions options, Action<string>? warn = null)
{
    private readonly SemaphoreSlim _early = new(0, 1);

    /// One tick; the argument is true for an early one (no model calls, no images).
    public required Func<bool, CancellationToken, Task<int>> Tick { get; init; }

    /// One round of the live push.
    public Func<CancellationToken, Task>? Push { get; set; }

    /// The inbox part; runs until cancelled.
    public Func<CancellationToken, Task>? Inbox { get; set; }

    public void RequestEarlyTick()
    {
        try { _early.Release(); }
        catch (SemaphoreFullException) { /* one is already waiting */ }
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        var tick = Task.Run(() => TickLoopAsync(token), CancellationToken.None);
        var parts = new List<Task> { tick };
        if (Push is { } push) parts.Add(Task.Run(() => PushLoopAsync(push, token), CancellationToken.None));
        if (Inbox is { } inbox) parts.Add(Task.Run(() => KeepAsync(inbox, token), CancellationToken.None));

        await Task.WhenAny(tick, Task.Delay(Timeout.Infinite, token));
        await stop.CancelAsync();
        try { await Task.WhenAll(parts).WaitAsync(options.ShutdownWait); }
        catch (TimeoutException) { /* a tick deep in a transcript; every file it writes is replaced atomically */ }
        return tick.IsCompletedSuccessfully ? tick.Result : 0;
    }

    private async Task<int> TickLoopAsync(CancellationToken ct)
    {
        var nextFull = DateTimeOffset.UtcNow;
        var early = false;
        try
        {
            while (true)
            {
                _early.Wait(0, ct); // this tick answers a request made before it
                int code;
                try
                {
                    code = await Tick(early, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    warn?.Invoke($"tick failed: {ex.Message}");
                    code = 4;
                }

                if (code is 2 or 3) return code; // not connected / refused: waiting will not fix it
                if (!early) nextFull = DateTimeOffset.UtcNow + options.Interval;
                var left = nextFull - DateTimeOffset.UtcNow;
                early = left > TimeSpan.Zero && await _early.WaitAsync(left, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { return 0; } // whatever a stopped part throws
    }

    private async Task PushLoopAsync(Func<CancellationToken, Task> push, CancellationToken ct)
    {
        string? said = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await push(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (said != ex.Message) warn?.Invoke($"live push failed: {ex.Message}");
                said = ex.Message;
            }
            catch (Exception) { return; } // stopping

            try { await Task.Delay(options.PushEvery, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task KeepAsync(Func<CancellationToken, Task> part, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await part(ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warn?.Invoke($"messages: {ex.Message}; starting again in {options.RestartAfter.TotalSeconds:0}s");
            }
            catch (Exception) { return; } // stopping

            try { await Task.Delay(options.RestartAfter, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// The one line `watch` starts with: what is running, and how to turn messages on.
    public static string StartLine(TimeSpan interval, bool inboxSupported, bool hasInboxToken, InboxPolicy? policy)
    {
        var overview = $"Overview: on (open/closed within seconds, the rest every {interval.TotalMinutes:0.#} min). ";
        if (!inboxSupported) return overview + "Messages: off (Linux and macOS only).";
        if (!hasInboxToken)
            return overview + "Messages: off. To turn them on, choose \"Modtag beskeder på denne maskine\" on your Tråde page and run the line it shows.";
        if (policy is not { Remote: true } p || p.Allow.Count == 0)
            return overview + "Messages: off, no folder is allowed. To turn them on: pks brain sessions inbox enable --cwd <dir>";
        var folders = p.Allow.Count(a => a.Cwd is not null);
        var sessions = p.Allow.Count - folders;
        var on = new List<string>();
        if (folders > 0) on.Add($"{folders} folder{(folders == 1 ? "" : "s")}");
        if (sessions > 0) on.Add($"{sessions} single session{(sessions == 1 ? "" : "s")}");
        return overview + $"Messages: on for {string.Join(" and ", on)}.";
    }
}
