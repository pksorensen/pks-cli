namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// The keys that are out, each made for one holder and one repository. A holder is a job, known by its
/// token. Two jobs in the same repository have different keys, so the key of one can be given back to
/// GitHub when it ends without taking anything from the other.
/// </summary>
internal sealed class RepositoryKeys(IRepositoryTokens tokens, Action<string>? log = null, TimeProvider? clock = null)
{
    /// <summary>A key is not handed out when it has less than this left, so that what starts with it can finish.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Dictionary<string, Task<InstallationToken>>> _held = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _returning = [];

    /// <summary>The holder's key for the repository, made now if it has none that lasts.</summary>
    public async Task<InstallationToken> GetAsync(string holder, string owner, string repo, CancellationToken ct = default)
    {
        Task<InstallationToken> key;
        lock (_held)
        {
            // A thread's holder never says that it has ended. Its keys run out by themselves.
            foreach (var (other, old) in _held.ToList())
                if (other != holder && old.Values.All(IsSpent)) _held.Remove(other);

            if (!_held.TryGetValue(holder, out var mine)) _held[holder] = mine = new(StringComparer.OrdinalIgnoreCase);
            if (!mine.TryGetValue($"{owner}/{repo}", out key!) || IsSpent(key))
                // Not cancelled with whoever asked first: another request may be waiting for the same one.
                mine[$"{owner}/{repo}"] = key = Task.Run(() => tokens.MakeTokenAsync(owner, repo, CancellationToken.None));
        }
        return await key.WaitAsync(ct);
    }

    private bool IsSpent(Task<InstallationToken> key) =>
        key.IsCompleted && (!key.IsCompletedSuccessfully || key.Result.ExpiresAt - Margin <= _clock.GetUtcNow());

    /// <summary>
    /// The holder has ended. Its keys stop working at GitHub, also one that is being made right now.
    /// Does not wait and does not fail: a key that could not be given back runs out within the hour.
    /// </summary>
    public void GiveBack(string holder)
    {
        lock (_held)
        {
            if (!_held.Remove(holder, out var mine)) return;
            foreach (var (repository, key) in mine)
            {
                var returning = GiveBackAsync(repository, key);
                _returning.Add(returning);
                _ = returning.ContinueWith(done => { lock (_held) _returning.Remove(done); }, TaskScheduler.Default);
            }
        }
    }

    private async Task GiveBackAsync(string repository, Task<InstallationToken> making)
    {
        await Task.Yield();
        InstallationToken key;
        try { key = await making; }
        catch { return; }
        try
        {
            await tokens.GiveBackAsync(key);
            log?.Invoke($"Key for {repository} given back to GitHub");
        }
        catch (Exception ex)
        {
            log?.Invoke($"Key for {repository} could not be given back and runs out at {key.ExpiresAt:u}: {ex.Message}");
        }
    }

    /// <summary>Waits a moment for the keys that are on their way back.</summary>
    public async Task DrainAsync(TimeSpan patience)
    {
        Task[] returning;
        lock (_held) returning = [.. _returning];
        await Task.WhenAny(Task.WhenAll(returning), Task.Delay(patience));
    }
}
