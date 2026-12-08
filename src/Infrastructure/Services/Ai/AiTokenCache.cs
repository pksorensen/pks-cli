using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PKS.Infrastructure.Services.Ai;

/// <summary>
/// The token cache shared by <c>pks ai</c> and the Aspire hosting package (contracts C§7).
///
/// <para>
/// Kept as <see cref="JsonObject"/> rather than DTOs on purpose: the other writer (the AppHost) may
/// add members this version does not know, and C§7.3 says unknown members survive a rewrite.
/// </para>
/// </summary>
public sealed class AiTokenCache
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };
    private const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public AiTokenCache(string? home = null) => Home = home ?? DefaultHome();

    /// <summary><c>${PKS_AI_HOME:-~/.pks-cli/ai}</c></summary>
    public string Home { get; }

    public string ConfigPath => Path.Combine(Home, "config.json");
    public string PlatformsDir => Path.Combine(Home, "platforms");
    public string CodexDir => Path.Combine(Home, "codex");
    public string EnvShPath => Path.Combine(Home, "env.sh");

    public string PlatformPath(string canonicalPlatformId)
        => Path.Combine(PlatformsDir, AiPlatformUrl.CacheKey(canonicalPlatformId) + ".json");

    public static string DefaultHome()
    {
        var env = Environment.GetEnvironmentVariable("PKS_AI_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pks-cli", "ai");
    }

    // ── config.json ────────────────────────────────────────────────────────────────────────────

    public string? ReadCurrent()
    {
        var doc = ReadObject(ConfigPath);
        return doc?["current"]?.GetValue<string>();
    }

    public void SetCurrent(string canonicalPlatformId)
    {
        EnsureDir(Home);
        WithLock(ConfigPath, () =>
        {
            var doc = ReadObject(ConfigPath) ?? new JsonObject();
            doc["version"] = 1;
            doc["current"] = canonicalPlatformId;
            WriteAtomic(ConfigPath, doc);
        });
    }

    // ── platforms/<key>.json ───────────────────────────────────────────────────────────────────

    /// <summary>Readers that only read take no lock (C§7.2).</summary>
    public JsonObject? Read(string canonicalPlatformId) => ReadObject(PlatformPath(canonicalPlatformId));

    /// <summary>Read-modify-write under the advisory lock. The mutation sees a fresh read.</summary>
    public JsonObject Update(string canonicalPlatformId, Action<JsonObject> mutate)
    {
        EnsureDir(Home);
        EnsureDir(PlatformsDir);
        var path = PlatformPath(canonicalPlatformId);
        JsonObject result = null!;
        WithLock(path, () =>
        {
            var doc = ReadObject(path) ?? new JsonObject();
            doc["version"] = 1;
            doc["platformId"] = canonicalPlatformId;
            mutate(doc);
            WriteAtomic(path, doc);
            result = doc;
        });
        return result;
    }

    public bool Delete(string canonicalPlatformId)
    {
        var path = PlatformPath(canonicalPlatformId);
        if (!File.Exists(path)) return false;
        WithLock(path, () => File.Delete(path));
        return true;
    }

    // ── file primitives ────────────────────────────────────────────────────────────────────────

    public static JsonObject? ReadObject(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Writes <c>path.tmp</c> created 0600, then renames over <paramref name="path"/>.</summary>
    public static void WriteAtomic(string path, JsonNode doc)
        => WriteTextAtomic(path, doc.ToJsonString(Pretty) + "\n");

    public static void WriteTextAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        var options = new FileStreamOptions
        {
            Mode = System.IO.FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode600;

        using (var fs = new FileStream(tmp, options))
        using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
            w.Write(text);

        // UnixCreateMode only applies when the file is new; a stale tmp keeps its old mode.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, FileMode600);
        File.Move(tmp, path, overwrite: true);
    }

    public static void EnsureDir(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }

        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir, DirMode);
        else
        {
            try { File.SetUnixFileMode(dir, DirMode); }
            catch (UnauthorizedAccessException) { /* not ours to fix */ }
        }
    }

    /// <summary>
    /// C§7.2: open <c>path.lock</c> with <see cref="FileShare.None"/>, retrying every 50 ms for up to 5 s.
    /// </summary>
    public static void WithLock(string path, Action action)
    {
        var lockPath = path + ".lock";
        var deadline = DateTime.UtcNow.AddSeconds(5);
        FileStream? handle = null;
        while (handle is null)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = System.IO.FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode600;
                handle = new FileStream(lockPath, options);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }

        using (handle)
            action();
    }
}
