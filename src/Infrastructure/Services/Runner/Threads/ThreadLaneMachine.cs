using System.Text.RegularExpressions;

namespace PKS.Infrastructure.Services.Runner.Threads;

/// <summary>A process, told apart from a later one with the same pid.</summary>
public sealed record ProcessIdentity(int Pid, long StartTime, string BootId);

/// <summary>What the lane needs to know about the Linux machine it runs on.</summary>
public static partial class ThreadLaneMachine
{
    public static string BootId() => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

    /// <summary>Start time in clock ticks since boot, or null when the process is gone or a zombie.</summary>
    public static long? StartTime(int pid)
    {
        try
        {
            return ParseStartTime(File.ReadAllText($"/proc/{pid}/stat"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The command name is in parentheses and may itself hold spaces and parentheses.</summary>
    internal static long? ParseStartTime(string stat)
    {
        var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 19 && fields[0] is not ("Z" or "X") && long.TryParse(fields[19], out var ticks) ? ticks : null;
    }

    public static bool IsAlive(ProcessIdentity process) =>
        process.BootId == BootId() && StartTime(process.Pid) == process.StartTime;

    /// <summary>
    /// Why the state folder cannot live here, or null. Threads must survive a restart of the
    /// machine, so memory is refused, and so is a container's own layer, which goes with the container.
    /// </summary>
    public static string? RefuseStateFolder(string path) =>
        RefuseStateFolder(ResolveLinks(path), File.ReadAllText("/proc/self/mountinfo"));

    internal static string? RefuseStateFolder(string realPath, string mountInfo)
    {
        string? bestMount = null, type = null;
        foreach (var line in mountInfo.Split('\n'))
        {
            var halves = line.Split(" - ", 2);
            var left = halves[0].Split(' ');
            if (halves.Length != 2 || left.Length < 5) continue;

            var mount = OctalEscape().Replace(left[4], m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());
            var inside = mount == "/" || realPath == mount || realPath.StartsWith(mount + "/", StringComparison.Ordinal);
            // On a tie the later line wins: it is mounted on top.
            if (inside && mount.Length >= (bestMount?.Length ?? 0))
                (bestMount, type) = (mount, halves[1].Split(' ')[0]);
        }

        return type switch
        {
            null => $"could not find out which disk {realPath} is on",
            "tmpfs" or "ramfs" or "devtmpfs" => $"{realPath} is in memory ({type} on {bestMount}) and would be lost at a restart",
            "overlay" => $"{realPath} is in the container's own layer and would be lost with the container; use a mounted folder",
            _ => null,
        };
    }

    /// <summary>The path with every symbolic link followed. Parts that do not exist yet are kept.</summary>
    internal static string ResolveLinks(string path, int depth = 0)
    {
        var resolved = "/";
        var parts = Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(resolved, parts[i]);
            if (new FileInfo(next).LinkTarget is { } target)
            {
                if (depth > 40) throw new InvalidOperationException($"too many symbolic links in {path}");
                return ResolveLinks(Path.Combine([resolved, target, .. parts[(i + 1)..]]), depth + 1);
            }
            resolved = next;
        }
        return resolved;
    }

    /// <summary>
    /// The systemd service this process belongs to, or null. A service's processes share a control
    /// group, and stopping the service stops all of them, however detached they are.
    /// </summary>
    public static string? SystemdService() =>
        SystemdService(TryRead("/proc/self/cgroup"), TryRead("/proc/1/comm"));

    internal static string? SystemdService(string cgroup, string initName) =>
        initName.Trim() != "systemd"
            ? null
            : cgroup.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd().Split('/')[^1])
                .FirstOrDefault(unit => unit.EndsWith(".service", StringComparison.Ordinal));

    private static string TryRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscape();
}
