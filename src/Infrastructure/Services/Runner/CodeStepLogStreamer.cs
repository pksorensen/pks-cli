using System.Text;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// Forwards a running code step's output to the job's build log while it runs. Output is buffered
/// and handed to <c>post</c> by one pump, serially (the server appends each chunk to a file, so
/// overlapping POSTs could interleave): every <c>flushInterval</c>, or sooner once
/// <c>flushChars</c> are waiting.
///
/// <see cref="Append"/> is called from the exec read loop, so it never waits: it takes a lock,
/// appends and signals. The total is capped at append time, so a hanging POST can never make the
/// buffer grow past the cap either; past it one <see cref="TruncatedMarker"/> is added and the
/// rest dropped. A failed or timed-out POST drops its chunk and the step goes on.
/// </summary>
internal sealed class CodeStepLogStreamer : IAsyncDisposable
{
    internal const int DefaultFlushChars = 4 * 1024;
    internal const int DefaultMaxTotalChars = 1024 * 1024;
    internal static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan DefaultPostTimeout = TimeSpan.FromSeconds(10);
    internal const string TruncatedMarker = "\n[log truncated]\n";

    private readonly Func<string, CancellationToken, Task> _post;
    private readonly Action<string>? _onPostFailed;
    private readonly int _flushChars;
    private readonly int _maxTotalChars;
    private readonly TimeSpan _flushInterval;
    private readonly TimeSpan _postTimeout;

    private readonly object _lock = new();
    private readonly StringBuilder _pending = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private int _accepted;
    private bool _truncated;
    private Task? _pump;

    public CodeStepLogStreamer(
        Func<string, CancellationToken, Task> post,
        Action<string>? onPostFailed = null,
        int flushChars = DefaultFlushChars,
        int maxTotalChars = DefaultMaxTotalChars,
        TimeSpan? flushInterval = null,
        TimeSpan? postTimeout = null)
    {
        _post = post;
        _onPostFailed = onPostFailed;
        _flushChars = Math.Max(1, flushChars);
        _maxTotalChars = Math.Max(0, maxTotalChars);
        _flushInterval = flushInterval ?? DefaultFlushInterval;
        _postTimeout = postTimeout ?? DefaultPostTimeout;
    }

    /// <summary>Characters taken in so far (what was or will be posted), not counting the marker.</summary>
    internal int AcceptedChars { get { lock (_lock) return _accepted; } }

    internal bool Truncated { get { lock (_lock) return _truncated; } }

    /// <summary>Starts the pump. Call once.</summary>
    public void Start() => _pump ??= Task.Run(PumpAsync);

    /// <summary>Adds output. Never blocks on the network; safe from any thread.</summary>
    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        bool full;
        lock (_lock)
        {
            if (_truncated) return;
            var room = _maxTotalChars - _accepted;
            if (text.Length > room)
            {
                if (room > 0) _pending.Append(text, 0, room);
                _accepted += Math.Max(0, room);
                _pending.Append(TruncatedMarker);
                _truncated = true;
            }
            else
            {
                _pending.Append(text);
                _accepted += text.Length;
            }
            full = _pending.Length >= _flushChars || _truncated;
        }
        if (full) Wake();
    }

    /// <summary>Takes whatever is waiting, or null when nothing is.</summary>
    internal string? TakePending()
    {
        lock (_lock)
        {
            if (_pending.Length == 0) return null;
            var chunk = _pending.ToString();
            _pending.Clear();
            return chunk;
        }
    }

    /// <summary>Posts whatever is waiting. Swallows every failure; the chunk is then dropped.</summary>
    internal async Task FlushAsync()
    {
        var chunk = TakePending();
        if (chunk is null) return;
        using var timeout = new CancellationTokenSource(_postTimeout);
        try
        {
            await _post(chunk, timeout.Token).WaitAsync(_postTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { _onPostFailed?.Invoke(ex is TimeoutException or OperationCanceledException ? "timed out" : ex.Message); }
            catch { /* a logging callback must not take the step down */ }
        }
    }

    private void Wake()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    private async Task PumpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(_flushInterval, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            await FlushAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Stops the pump and posts what is left. Bounded by the post timeout; never throws.</summary>
    public async Task CompleteAsync()
    {
        if (!_stop.IsCancellationRequested) _stop.Cancel();
        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); } catch { /* the pump swallows its own failures */ }
        }
        await FlushAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync().ConfigureAwait(false);
        _stop.Dispose();
        _signal.Dispose();
    }
}
