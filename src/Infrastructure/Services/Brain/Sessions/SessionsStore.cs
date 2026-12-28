using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PKS.Infrastructure.Services.Brain.Wrapped;

namespace PKS.Infrastructure.Services.Brain.Sessions;

public sealed class SessionsConfig
{
    [JsonPropertyName("machine")] public string Machine { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("server")] public string Server { get; set; } = "";
    [JsonPropertyName("images")] public bool Images { get; set; }
    [JsonPropertyName("interval")] public string Interval { get; set; } = "5m";
}

public sealed class SessionsCredentials
{
    [JsonPropertyName("token")] public string Token { get; set; } = "";
}

/// One discovered session as last read. Lets an unchanged transcript be skipped
/// without opening it. Kept for sessions that did not qualify too, so they are
/// not re-parsed every tick.
public sealed class SessionsCursorRow
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("mtime")] public long Mtime { get; set; }
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
    [JsonPropertyName("prompts")] public int Prompts { get; set; }
    [JsonPropertyName("first")] public long First { get; set; }
    [JsonPropertyName("last")] public long Last { get; set; }
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = "";
    [JsonPropertyName("project")] public string Project { get; set; } = "";
}

/// Local bookkeeping for `status`. Never uploaded.
public sealed class SessionsStatusFile
{
    [JsonPropertyName("lastTick")] public long LastTick { get; set; }
    [JsonPropertyName("lastPush")] public long LastPush { get; set; }
    [JsonPropertyName("lastError")] public string? LastError { get; set; }
    [JsonPropertyName("sessions")] public int Sessions { get; set; }
    [JsonPropertyName("open")] public int Open { get; set; }
    [JsonPropertyName("modelCalls")] public int ModelCalls { get; set; }
    [JsonPropertyName("pendingSummaries")] public int PendingSummaries { get; set; }
}

/// `~/.pks-cli/brain/sessions/` (contract §9.3).
public sealed class SessionsStore(string root)
{
    public const long MaxLogBytes = 5 * 1024 * 1024;

    public string Root { get; } = root;

    public static string DefaultRoot(string brainGlobalRoot) => System.IO.Path.Combine(brainGlobalRoot, "sessions");

    public string ConfigPath => System.IO.Path.Combine(Root, "config.json");
    public string CredentialsPath => System.IO.Path.Combine(Root, "credentials.json");
    public string CursorPath => System.IO.Path.Combine(Root, "cursor.json");
    public string BundlePath => System.IO.Path.Combine(Root, "bundle.json");
    public string StatusPath => System.IO.Path.Combine(Root, "status.json");
    public string LogPath => System.IO.Path.Combine(Root, "sessions.log");
    public string LockPath => System.IO.Path.Combine(Root, ".lock");
    public WrappedWorkCache Work => new(System.IO.Path.Combine(Root, ".work"));

    /// <summary>
    /// A thumbnail for <paramref name="sessionId"/> placed in <c>seed/thumbs/</c> by hand — the
    /// pictures Wrapped already drew — or null. Ids are UUID-like; anything else is ignored, and a
    /// file over the upload limit is ignored rather than sent and refused.
    /// </summary>
    public string? SeedThumbPath(string sessionId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(sessionId, "^[A-Za-z0-9_-]{8,80}$")) return null;
        var path = System.IO.Path.Combine(Root, "seed", "thumbs", sessionId + ".webp");
        var info = new FileInfo(path);
        return info.Exists && info.Length > 0 && info.Length <= SessionsJson.MaxThumbBytes ? path : null;
    }

    public SessionsConfig? LoadConfig() => Read<SessionsConfig>(ConfigPath) is { Machine.Length: > 0 } c ? c : null;
    public void SaveConfig(SessionsConfig c) => Write(ConfigPath, c);

    public string? LoadToken() => Read<SessionsCredentials>(CredentialsPath) is { Token.Length: > 0 } c ? c.Token.Trim() : null;

    /// Written with mode 0600 from the first byte: the file is created empty
    /// with the mode set, then filled.
    public void SaveToken(string token)
    {
        Directory.CreateDirectory(Root);
        var tmp = CredentialsPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(tmp, "");
        }
        else
        {
            using (File.Create(tmp)) { }
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.WriteAllText(tmp, JsonSerializer.Serialize(new SessionsCredentials { Token = token.Trim() }, SessionsJson.Options),
            new UTF8Encoding(false));
        File.Move(tmp, CredentialsPath, overwrite: true);
    }

    public Dictionary<string, SessionsCursorRow> LoadCursor() =>
        Read<Dictionary<string, SessionsCursorRow>>(CursorPath) is { } d
            ? new Dictionary<string, SessionsCursorRow>(d, StringComparer.Ordinal)
            : new Dictionary<string, SessionsCursorRow>(StringComparer.Ordinal);

    public void SaveCursor(Dictionary<string, SessionsCursorRow> cursor) => Write(CursorPath, cursor);
    public void ClearCursor() { Delete(CursorPath); Delete(BundlePath); }

    public SessionsSlice? LoadBundle() => Read<SessionsSlice>(BundlePath);

    /// Only after the server answered 200 to this exact slice.
    public void SaveBundle(SessionsSlice slice) => Write(BundlePath, slice);

    /// Drops the diff base, so the next tick PUTs the slice again.
    public void ClearBundle() => Delete(BundlePath);

    public SessionsStatusFile LoadStatus() => Read<SessionsStatusFile>(StatusPath) ?? new SessionsStatusFile();
    public void SaveStatus(SessionsStatusFile s) => Write(StatusPath, s);

    /// Exclusive lock for one tick. Null when another tick holds it.
    public FileStream? TryLock()
    {
        Directory.CreateDirectory(Root);
        try
        {
            return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Root);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                File.Move(LogPath, LogPath + ".1", overwrite: true);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz} {line}\n");
        }
        catch (IOException) { }
    }

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), SessionsJson.Options); }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    private void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Root);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, SessionsJson.Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void Delete(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
