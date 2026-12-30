using System.Text;
using System.Text.Json;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

/// The inbox's files beside the Tråde state (§12.3). Shares the directory with
/// <see cref="SessionsStore"/> but never its `.lock` or its credentials.
public sealed class InboxStore(string root)
{
    public const long MaxJournalBytes = 1024 * 1024;

    private readonly object _journalGate = new();

    public string Root { get; } = root;
    public string CredentialsPath => Path.Combine(Root, "inbox-credentials.json");
    public string PolicyPath => Path.Combine(Root, "inbox-policy.json");
    public string JournalPath => Path.Combine(Root, "inbox-journal.jsonl");
    public string LockPath => Path.Combine(Root, ".inbox.lock");
    public string HolderPath => Path.Combine(Root, "inbox-holder.json");

    public InboxPolicyStore Policy(IUnixFs? fs = null) => new(PolicyPath, fs);

    public string? LoadToken()
    {
        if (!File.Exists(CredentialsPath)) return null;
        try
        {
            var c = JsonSerializer.Deserialize<SessionsCredentials>(File.ReadAllText(CredentialsPath), SessionsJson.Options);
            return c is { Token.Length: > 0 } ? c.Token.Trim() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void SaveToken(string token) =>
        InboxFiles.WritePrivate(CredentialsPath, JsonSerializer.Serialize(new SessionsCredentials { Token = token.Trim() }, SessionsJson.Options));

    /// Exclusive for one listener. Null when another holds it.
    public FileStream? TryLock()
    {
        Directory.CreateDirectory(Root);
        try { return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    /// True while some listener holds the lock (probe: take and release it).
    public bool IsLocked()
    {
        using var l = TryLock();
        return l is null;
    }

    /// Names the program that took the lock, for `inbox status` only: the lock decides.
    public void WriteHolder(string program)
    {
        try { InboxFiles.WritePrivate(HolderPath, JsonSerializer.Serialize(new InboxHolder { Program = program, Pid = Environment.ProcessId }, SessionsJson.Options)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ClearHolder()
    {
        try { File.Delete(HolderPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// Who receives messages right now; null when nobody does. An unnamed holder has an empty program.
    public InboxHolder? Holder()
    {
        if (!IsLocked()) return null;
        try
        {
            return File.Exists(HolderPath)
                ? JsonSerializer.Deserialize<InboxHolder>(File.ReadAllText(HolderPath), SessionsJson.Options) ?? new InboxHolder()
                : new InboxHolder();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new InboxHolder(); }
    }

    // ── journal ──────────────────────────────────────────────────────────────

    /// Appends one snapshot and fsyncs it before returning: a `delivering` line is on
    /// disk before the first byte goes to a socket.
    public void Append(InboxJournalEntry e)
    {
        lock (_journalGate)
        {
            Directory.CreateDirectory(Root);
            e.At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (File.Exists(JournalPath) && new FileInfo(JournalPath).Length > MaxJournalBytes) RotateLocked();
            var fresh = !File.Exists(JournalPath);
            using var fs = new FileStream(JournalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (fresh && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(JournalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e, SessionsJson.Options) + "\n");
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
    }

    /// Latest snapshot per id, in file order.
    public Dictionary<string, InboxJournalEntry> Load()
    {
        lock (_journalGate) return LoadLocked();
    }

    private Dictionary<string, InboxJournalEntry> LoadLocked()
    {
        var map = new Dictionary<string, InboxJournalEntry>(StringComparer.Ordinal);
        if (!File.Exists(JournalPath)) return map;
        foreach (var line in File.ReadLines(JournalPath))
        {
            if (line.Length == 0) continue;
            try
            {
                if (JsonSerializer.Deserialize<InboxJournalEntry>(line, SessionsJson.Options) is { Id.Length: > 0 } e) map[e.Id] = e;
            }
            catch (JsonException) { }
        }

        return map;
    }

    /// Keeps only open entries (and every id seen in the last day, so a re-offered id
    /// is still recognised), in a fresh 0600 file.
    private void RotateLocked()
    {
        var keepAfter = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        var keep = LoadLocked().Values.Where(e => !e.Closed || e.At > keepAfter).ToList();
        var sb = new StringBuilder();
        foreach (var e in keep) sb.Append(JsonSerializer.Serialize(e, SessionsJson.Options)).Append('\n');
        InboxFiles.WritePrivate(JournalPath + ".rot", sb.ToString());
        File.Move(JournalPath + ".rot", JournalPath, overwrite: true);
    }
}

/// §3.4: `--inbox-token -` → `PKS_SESSIONS_INBOX_TOKEN` → `inbox-credentials.json`.
/// Never the Tråde sessions token, `PKS_SESSIONS_TOKEN`, `PKS_BRAIN_TOKEN` or a Keycloak login.
public sealed class InboxCredentialResolver(InboxStore store, Func<string, string?>? env = null, Func<string?>? stdin = null)
{
    public const string EnvVar = "PKS_SESSIONS_INBOX_TOKEN";

    private readonly Func<string, string?> _env = env ?? Environment.GetEnvironmentVariable;
    private readonly Func<string?> _stdin = stdin ?? Console.In.ReadLine;

    public SessionsCredential? Resolve(string? explicitToken)
    {
        if (explicitToken == "-")
            return (_stdin() ?? "").Trim() is { Length: > 0 } t ? new SessionsCredential(t, "--inbox-token") : null;
        if (_env(EnvVar) is { Length: > 0 } e) return new SessionsCredential(e.Trim(), EnvVar);
        if (store.LoadToken() is { Length: > 0 } s) return new SessionsCredential(s, store.CredentialsPath);
        return null;
    }
}
