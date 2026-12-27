using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using PKS.Infrastructure.Services.Runner.Threads;

namespace PKS.CLI.Tests.Services.Runner.Threads;

/// <summary>
/// One machine for a test: a state folder, a policy file, a stand-in vibecast and a platform.
/// The stand-in follows the contract's commands. A worker runs until <see cref="Finish"/> tells it
/// which exit code to end with.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ThreadLaneFixture : IDisposable
{
    internal const string Vibecast = """
        #!/bin/sh
        here=$(dirname "$0")
        case "$1 $2" in
          "agents probe") [ -f "$here/probe-slow" ] && sleep 20; cat "$here/probe.json" ;;
          "thread list")
            [ -f "$here/list-broken" ] && exit 1
            printf '['; comma=
            for f in "$here"/worker.*; do
              [ -f "$f" ] || continue
              read -r pid boot thread generation <"$f"
              alive=false; kill -0 "$pid" 2>/dev/null && alive=true
              start=$(cut -d' ' -f22 "/proc/$pid/stat" 2>/dev/null || echo 0)
              printf '%s{"threadId":"%s","generation":%s,"pid":%s,"startTime":%s,"bootId":"%s","alive":%s}' "$comma" "$thread" "$generation" "$pid" "$start" "$boot" "$alive"
              comma=,
            done
            printf ']\n' ;;
          "thread run")
            thread=$(sed -n 's/.*"threadId": "\(.*\)".*/\1/p' "$4")
            generation=$(sed -n 's/.*"generation": \([0-9]*\).*/\1/p' "$4")
            read -r boot </proc/sys/kernel/random/boot_id
            cp "$4" "$here/spec.$thread.$generation"
            stat -c %a "$4" >"$here/mode.$thread.$generation"
            tr '\0' ' ' <"/proc/$$/cmdline" >"$here/cmdline.$thread.$generation"
            env >"$here/env.$thread.$generation"
            echo "$$ $boot $thread $generation" >"$here/worker.tmp$$" && mv "$here/worker.tmp$$" "$here/worker.$thread.$generation.$$"
            while [ ! -f "$here/finish.$thread.$generation" ]; do sleep 0.05; done
            exit "$(cat "$here/finish.$thread.$generation")" ;;
        esac
        """;

    public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "thread-lane", Guid.NewGuid().ToString("N")[..8]);
    public FakeThreadPlatform Platform { get; } = new();
    public List<string> Log { get; } = [];
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public string StateDir => Path.Combine(Root, "state");
    public string PolicyFile => Path.Combine(Root, "policy.json");
    public string Binary => Path.Combine(Root, "vibecast");
    public string Workspace => Path.Combine(Root, "secret-folder-name");

    public Func<string, Task<string?>> UserToken { get; set; } = _ => Task.FromResult<string?>("user-token");

    private ThreadLaneState? _state;

    public ThreadLaneFixture(int awakeLimit = 4)
    {
        Directory.CreateDirectory(Workspace);
        File.WriteAllText(Binary, Vibecast);
        File.SetUnixFileMode(Binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        WriteProbe(ready: true);
        WritePolicy(awakeLimit: awakeLimit);
    }

    public void WriteProbe(bool ready, string? reason = null) =>
        File.WriteAllText(Path.Combine(Root, "probe.json"),
            JsonSerializer.Serialize(new { agents = new[] { new { kind = "fake", version = "1.0", ready, reason } } }));

    public void WritePolicy(bool remote = true, int awakeLimit = 4, string[]? projects = null, string[]? agents = null, string[]? people = null) =>
        File.WriteAllText(PolicyFile, JsonSerializer.Serialize(new
        {
            remote,
            awakeLimit,
            server = Platform.Url,
            projects = projects ?? ["poul/one", "poul/two"],
            people = people ?? [FakeThreadPlatform.Creator],
            agents = agents ?? ["fake"],
            workspaces = new { main = new { folder = Workspace, label = "Main" } },
        }));

    public string HostId => _state!.Host.HostId;

    /// <summary>A lane as a freshly started runner would have it. Closes the previous one the way a
    /// crash would: nothing is told to stop.</summary>
    public ThreadLane Start()
    {
        _state?.Dispose();
        _state = ThreadLaneState.Open(StateDir);
        return new ThreadLane(_state, new ThreadLanePlatform(new HttpClient()), PolicyFile, null, Binary,
            audience => UserToken(audience), m => { lock (Log) Log.Add(m); }, () => Now);
    }

    public Task<List<ListedWorker>> ListAsync() => new ThreadWorkers(_state!).ListAsync(Binary, CancellationToken.None);

    public static string Thread(int number) => $"thr_{number:d20}";

    public void Finish(int thread, int exitCode, int generation = 1)
    {
        var path = Path.Combine(Root, $"finish.{Thread(thread)}.{generation}");
        File.WriteAllText(path + ".tmp", exitCode.ToString());
        File.Move(path + ".tmp", path);
    }

    /// <summary>Pids of every worker started for a wake, dead ones included.</summary>
    public List<int> Workers(int thread, int generation = 1) =>
        Directory.EnumerateFiles(Root, $"worker.{Thread(thread)}.{generation}.*").Select(f => int.Parse(f.Split('.')[^1])).ToList();

    public List<int> LivingWorkers(int thread, int generation = 1) =>
        Workers(thread, generation).Where(p => ThreadLaneMachine.StartTime(p) is not null).ToList();

    public string Read(string kind, int thread, int generation = 1) =>
        File.ReadAllText(Path.Combine(Root, $"{kind}.{Thread(thread)}.{generation}"));

    /// <summary>The pid of the shell around a worker.</summary>
    public int Shell(int thread, int attempt = 1, int generation = 1) =>
        int.Parse(File.ReadAllText(Path.Combine(StateDir, "lane", "runs", $"{Thread(thread)}.{generation}.{attempt}", "pid")).Split(' ')[0]);

    public static async Task Until(Func<bool> condition, string what, Func<Task>? meanwhile = null)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException($"never happened: {what}");
            if (meanwhile is not null) await meanwhile();
            await Task.Delay(50);
        }
    }

    public static void Kill(int pid)
    {
        using var process = Process.GetProcessById(pid);
        process.Kill();
    }

    public void Dispose()
    {
        _state?.Dispose();
        Platform.Dispose();
        // Found by the folder, which is this test's own: a worker that has only just been launched has
        // not written down its pid yet.
        while (Mine() is { Count: > 0 } pids)
        {
            foreach (var pid in pids)
                try { Kill(pid); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* ended meanwhile */ }
            System.Threading.Thread.Sleep(50);
        }
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* a shell that is just ending may still write its exit code */ }
    }

    private List<int> Mine() =>
        Directory.EnumerateDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out var pid) ? pid : 0)
            .Where(pid => pid > 0 && pid != Environment.ProcessId && CommandLine(pid).Contains(Root)).ToList();

    private static string CommandLine(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
