using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using PKS.Infrastructure.Services.Security;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>Who this machine is on the platform. Made once and never changed: jobs are pinned to
/// the host id, and the platform keeps a runner's id only as long as its name is the same. The secret is what stops
/// another runner from reporting as this machine; only the platform ever gets it.</summary>
public sealed record ThreadLaneHost(string HostId, string RunnerName, string Secret);

public enum ThreadWakePhase
{
    /// <summary>The job is ours; the worker may not have been started yet.</summary>
    Claimed,
    Started,
    /// <summary>The worker is gone and the platform has not been told yet.</summary>
    Ended,
}

/// <summary>
/// One claimed wake. It is on disk because a new runner needs it to close the job: neither the
/// worker nor <c>vibecast thread list</c> knows the job or the project.
/// </summary>
public sealed class ThreadWakeRecord
{
    public string Owner { get; set; } = "";
    public string Project { get; set; } = "";
    public string JobId { get; set; } = "";
    public string RunId { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public int Generation { get; set; }
    public string AgentKind { get; set; } = "";
    public string? WorkspaceKey { get; set; }

    /// <summary>Whose thread it is, once the grant has said so.</summary>
    public string? CreatedBy { get; set; }
    public ThreadWakePhase Phase { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }

    /// <summary>Boot the worker was started in. After a reboot there is nothing left to re-attach to.</summary>
    public string? BootId { get; set; }
    public string? Binary { get; set; }
    public int Attempt { get; set; }
    public DateTimeOffset LaunchedAt { get; set; }

    /// <summary>Set when the worker outlived the shell around it, so its exit code will never be known.</summary>
    public ProcessIdentity? OrphanedWorker { get; set; }

    public int? ExitCode { get; set; }
    public string? Conclusion { get; set; }
    public string? Reason { get; set; }

    [JsonIgnore]
    public string Key => $"{ThreadId}.{Generation}";
}

/// <summary>
/// The lane's own files, under <c>lane/</c> in the state folder. The rest of the state folder
/// belongs to vibecast.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ThreadLaneState : IDisposable
{
    private const UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly FileStream _lock;

    public string Root { get; }
    public ThreadLaneHost Host { get; }
    public IAgenticsRunnerConfigurationService Registrations { get; }

    private string LaneDir => Path.Combine(Root, "lane");
    private string WakesDir => Path.Combine(LaneDir, "wakes");
    private string SpecsDir => Path.Combine(LaneDir, "specs");
    private string RunsDir => Path.Combine(LaneDir, "runs");
    private string PlacesDir => Path.Combine(LaneDir, "places");
    private string RegistrationsFile => Path.Combine(LaneDir, "registrations.json");

    private ThreadLaneState(string root, FileStream laneLock)
    {
        Root = root;
        _lock = laneLock;
        foreach (var dir in new[] { WakesDir, SpecsDir, RunsDir, PlacesDir })
            Directory.CreateDirectory(dir, PrivateDir);
        Host = LoadOrCreateHost();
        Registrations = new AgenticsRunnerConfigurationService(
            NullLogger<AgenticsRunnerConfigurationService>.Instance, RegistrationsFile);
    }

    /// <summary>Opens the state folder for this process alone.</summary>
    /// <exception cref="InvalidOperationException">Another lane has it.</exception>
    public static ThreadLaneState Open(string root)
    {
        Directory.CreateDirectory(root, PrivateDir);
        SecurityFiles.RestrictDir(root);
        var lane = Path.Combine(root, "lane");
        Directory.CreateDirectory(lane, PrivateDir);
        SecurityFiles.RestrictDir(lane);

        FileStream laneLock;
        try
        {
            // The kernel drops the lock when the process dies, however it dies.
            laneLock = new FileStream(Path.Combine(lane, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException($"another thread lane is already using {root}");
        }

        try
        {
            return new ThreadLaneState(root, laneLock);
        }
        catch
        {
            laneLock.Dispose();
            throw;
        }
    }

    private ThreadLaneHost LoadOrCreateHost()
    {
        var path = Path.Combine(LaneDir, "host.json");
        if (File.Exists(path))
        {
            var host = JsonSerializer.Deserialize<ThreadLaneHost>(File.ReadAllText(path), JsonOptions);
            if (!ThreadLaneNames.IsSlug(host?.HostId) || string.IsNullOrWhiteSpace(host!.RunnerName))
                throw new InvalidOperationException($"{path} is damaged; restore it, or move it away to register as a new machine");
            if (!string.IsNullOrEmpty(host.Secret)) return host;
            host = host with { Secret = NewSecret() };
            WriteAtomic(path, host);
            return host;
        }

        var id = RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz234567", 20);
        var created = new ThreadLaneHost($"host_{id}", $"{Environment.MachineName}-threads-{id[..6]}", NewSecret());
        WriteAtomic(path, created);
        return created;
    }

    private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public async Task SaveRegistrationAsync(Models.AgenticsRunnerRegistration registration)
    {
        await Registrations.AddRegistrationAsync(registration);
        SecurityFiles.Restrict(RegistrationsFile);
    }

    internal void Save(ThreadContainer place) => WriteAtomic(Path.Combine(PlacesDir, $"{place.ThreadId}.json"), place);

    /// <summary>The containers of the threads on this runner. One that cannot be read is found again by its label.</summary>
    internal List<ThreadContainer> LoadPlaces()
    {
        var places = new List<ThreadContainer>();
        foreach (var file in Directory.EnumerateFiles(PlacesDir, "*.json").Order().ToList())
        {
            try
            {
                if (JsonSerializer.Deserialize<ThreadContainer>(File.ReadAllText(file), JsonOptions) is { } place
                    && ThreadLaneNames.IsThreadId(place.ThreadId)) places.Add(place);
            }
            catch (JsonException) { }
        }
        return places;
    }

    public void Save(ThreadWakeRecord wake) => WriteAtomic(Path.Combine(WakesDir, $"{wake.Key}.json"), wake);

    /// <summary>Every wake that is not settled with the platform yet.</summary>
    public List<ThreadWakeRecord> LoadWakes(Action<string> log)
    {
        var wakes = new List<ThreadWakeRecord>();
        foreach (var file in Directory.EnumerateFiles(WakesDir, "*.json").Order().ToList())
        {
            try
            {
                var wake = JsonSerializer.Deserialize<ThreadWakeRecord>(File.ReadAllText(file), JsonOptions);
                if (wake is not null && ThreadLaneNames.IsThreadId(wake.ThreadId) && Path.GetFileName(file) == $"{wake.Key}.json")
                {
                    wakes.Add(wake);
                    continue;
                }
            }
            catch (JsonException) { }

            File.Move(file, file + ".damaged", overwrite: true);
            log($"{Path.GetFileName(file)} is damaged and was set aside; the platform closes that job by its lease");
        }
        return wakes;
    }

    /// <summary>Forgets a settled wake. The log stays when something went wrong.</summary>
    public void Forget(ThreadWakeRecord wake)
    {
        File.Delete(SpecPath(wake));
        if (wake.Conclusion == "success")
            foreach (var run in Directory.EnumerateDirectories(RunsDir, $"{wake.Key}.*").ToList())
                Directory.Delete(run, recursive: true);
        File.Delete(Path.Combine(WakesDir, $"{wake.Key}.json"));
    }

    public void DropOldRuns(IEnumerable<ThreadWakeRecord> wakes, DateTime olderThanUtc)
    {
        var inUse = wakes.Select(w => $"{w.Key}.").ToList();
        foreach (var run in new DirectoryInfo(RunsDir).EnumerateDirectories().ToList())
            if (run.LastWriteTimeUtc < olderThanUtc && !inUse.Any(k => run.Name.StartsWith(k, StringComparison.Ordinal)))
                run.Delete(recursive: true);
    }

    public string SpecPath(ThreadWakeRecord wake) => Path.Combine(SpecsDir, $"{wake.Key}.json");

    /// <summary>The specification holds the thread's token, so it is private from its first byte.</summary>
    public void WriteSpec(ThreadWakeRecord wake, ThreadWorkerSpec spec) => WriteAtomic(SpecPath(wake), spec);

    public string RunDir(ThreadWakeRecord wake) => Path.Combine(RunsDir, $"{wake.Key}.{wake.Attempt}");

    public string CreateRunDir(ThreadWakeRecord wake)
    {
        var dir = RunDir(wake);
        Directory.CreateDirectory(dir, PrivateDir);
        return dir;
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var file = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = PrivateFile,
        }))
        {
            file.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions)));
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public void Dispose() => _lock.Dispose();
}

/// <summary>What <c>vibecast thread run --spec</c> reads.</summary>
public sealed record ThreadWorkerSpec(
    string Server,
    string Token,
    string ThreadId,
    int Generation,
    string Folder,
    string AgentKind,
    string? AgentSessionId,
    string? Model,
    string? Effort,
    string PermissionPolicy,
    string StateDir,
    string? PolicyFile);
